using System.Text.Json;
using System.Threading.RateLimiting;
using IW4MAdmin.Store.Auth;
using IW4MAdmin.Store.Data;
using IW4MAdmin.Store.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace IW4MAdmin.Store.Api;

/// <summary>
/// Lets members manage their own listings and releases with an API key, under the same rules as the Publish pages.
/// Reviewing isn't possible here, and an admin's key only reaches their own listings, so a leaked one does less harm.
/// Every answer has a JSON body: an empty one would be replaced with the site's error page.
/// </summary>
public static class StoreApi
{
    public const int RequestsPerMinute = 60;
    private const string RateLimit = "api";
    private const string Root = "/api/v1";
    private const long MaxJsonBytes = 128 * 1024;

    public static void AddStoreApiLimit(this RateLimiterOptions limiter)
    {
        limiter.AddPolicy(RateLimit, http => RateLimitPartition.GetFixedWindowLimiter(http.User.GetAccountId(),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = RequestsPerMinute, Window = TimeSpan.FromMinutes(1) }));
        limiter.OnRejected = async (context, token) =>
        {
            if (context.HttpContext.Request.Path.StartsWithSegments("/api"))
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.HttpContext.Response.Headers.RetryAfter = "60";
                await context.HttpContext.Response.WriteAsJsonAsync(
                    new ApiError($"You can send {RequestsPerMinute} requests a minute. Try again in a minute."), token);
            }
        };
    }

    public static void MapStoreApi(this WebApplication app)
    {
        var api = app.MapGroup($"{Root}/listings").RequireAuthorization(StoreAuthentication.ApiPolicy)
            .RequireRateLimiting(RateLimit).AddEndpointFilter(ExplainProblemsAsync);
        var json = new RequestSizeLimitAttribute(MaxJsonBytes);

        api.MapGet("", async (HttpContext http, StoreAdmins admins, ListingService listings) =>
            Results.Ok((await listings.ListOwnAsync(GetActor(http, admins))).Select(l => new ApiListingSummary(l.Slug, l.Name,
                l.Status, l.Version, l.Subscribers, l.HasUpdateToReview))));

        api.MapPost("", async (HttpContext http, StoreAdmins admins, ListingService listings) =>
        {
            var actor = GetActor(http, admins);
            var details = (await ReadAsync<ListingInput>(http)).ApplyTo(new ListingDetails());
            await listings.CreateAsync(actor, details);
            return Results.Created($"{Root}/listings/{details.Slug}", await DescribeAsync(http, actor, details.Slug));
        }).WithMetadata(json);

        api.MapGet("/{slug}", (HttpContext http, string slug) => ChangeAsync(http, slug, (_, _, _) => Task.CompletedTask));

        api.MapPatch("/{slug}", (HttpContext http, string slug) => ChangeAsync(http, slug, async (listings, actor, plugin) =>
        {
            var details = (await ReadAsync<ListingInput>(http)).ApplyTo(ListingService.GetEditableDetails(actor, plugin));
            await listings.UpdateAsync(actor, plugin.Id, details);
        })).WithMetadata(json);

        api.MapDelete("/{slug}", async (HttpContext http, string slug, StoreAdmins admins, ListingService listings) =>
        {
            var actor = GetActor(http, admins);
            if (await listings.GetOwnAsync(actor, slug) is not { } plugin)
            {
                return NoListing;
            }

            if (plugin.Status is not (PluginStatus.Draft or PluginStatus.Rejected))
            {
                throw new StoreException("Only a listing that is a draft or was rejected can be deleted.");
            }

            await listings.DeleteAsync(actor, plugin.Id);
            return Results.Ok(new { deleted = slug });
        });

        api.MapPost("/{slug}/releases", (HttpContext http, string slug) => ChangeAsync(http, slug,
            async (listings, actor, plugin) =>
            {
                if (!http.Request.HasFormContentType)
                {
                    throw new StoreException("Send the file as multipart/form-data in a field called \"file\".");
                }

                var form = await http.Request.ReadFormAsync(http.RequestAborted);
                var file = form.Files.GetFile("file") ?? throw new StoreException("Add the file in a field called \"file\".");
                await using var content = file.OpenReadStream();
                await listings.AddReleaseAsync(actor, plugin.Id, file.FileName, content, form["version"], form["notes"],
                    http.RequestAborted);
            }, StatusCodes.Status201Created)).WithMetadata(new RequestSizeLimitAttribute(ContentStore.MaxRequestBytes));

        api.MapPut("/{slug}/current-release", (HttpContext http, string slug) => ChangeAsync(http, slug,
            async (listings, actor, plugin) =>
            {
                var id = (await ReadAsync<CurrentReleaseInput>(http)).Id;
                if (!plugin.Releases.Any(r => r.Id == id && (r.IsApproved || actor.IsAdmin)))
                {
                    throw new StoreException("Choose the id of one of this listing's approved releases.");
                }

                await listings.SetCurrentReleaseAsync(actor, plugin.Id, id);
            })).WithMetadata(json);

        api.MapDelete("/{slug}/pending-update", (HttpContext http, string slug) => ChangeAsync(http, slug,
            (listings, actor, plugin) => plugin.Update is null
                ? throw new StoreException("This listing has no pending update.")
                : listings.DiscardUpdateAsync(actor, plugin.Id)));

        MapStatus("submit", (listings, actor, id) => listings.SubmitAsync(actor, id), PluginStatus.Draft, PluginStatus.Rejected);
        MapStatus("withdraw", (listings, actor, id) => listings.WithdrawAsync(actor, id), PluginStatus.InReview);
        MapStatus("unlist", (listings, actor, id) => listings.SetListedAsync(actor, id, false), PluginStatus.Published);
        MapStatus("list", (listings, actor, id) => listings.SetListedAsync(actor, id, true), PluginStatus.Unlisted);

        app.Map("/api/{**path}", () => Error(StatusCodes.Status404NotFound, "There's nothing at this address for that method."));

        void MapStatus(string name, Func<ListingService, Actor, int, Task> change, params PluginStatus[] from) =>
            api.MapPost($"/{{slug}}/{name}", (HttpContext http, string slug) => ChangeAsync(http, slug,
                (listings, actor, plugin) => from.Contains(plugin.Status)
                    ? change(listings, actor, plugin.Id)
                    : throw new StoreException($"This listing can't do that while its status is \"{ApiListing.NameOf(plugin.Status)}\".")));
    }

    private static IResult NoListing => Error(StatusCodes.Status404NotFound, "You don't have a listing with that address.");

    private static IResult Error(int status, string message) => Results.Json(new ApiError(message), statusCode: status);

    private static Actor GetActor(HttpContext http, StoreAdmins admins) => admins.GetActor(http.User)!;

    /// <summary>Finds one of the caller's own listings, changes it and answers with what it looks like afterwards.</summary>
    private static async Task<IResult> ChangeAsync(HttpContext http, string slug,
        Func<ListingService, Actor, Plugin, Task> change, int status = StatusCodes.Status200OK)
    {
        var listings = http.RequestServices.GetRequiredService<ListingService>();
        var actor = GetActor(http, http.RequestServices.GetRequiredService<StoreAdmins>());
        if (await listings.GetOwnAsync(actor, slug) is not { } plugin)
        {
            return NoListing;
        }

        await change(listings, actor, plugin);
        // by id, because the change may have been to the slug
        return Results.Json(await DescribeAsync(http, (await listings.GetAsync(actor, plugin.Id))!), statusCode: status);
    }

    private static async Task<ApiListing> DescribeAsync(HttpContext http, Actor actor, string slug) =>
        await DescribeAsync(http, (await http.RequestServices.GetRequiredService<ListingService>().GetOwnAsync(actor, slug))!);

    private static async Task<ApiListing> DescribeAsync(HttpContext http, Plugin plugin) => ApiListing.From(plugin,
        await http.RequestServices.GetRequiredService<CatalogService>().CountSubscribersAsync(plugin.Id),
        $"{http.Request.Scheme}://{http.Request.Host}/?plugin={plugin.Slug}");

    private static async Task<T> ReadAsync<T>(HttpContext http) where T : class
    {
        if (!http.Request.HasJsonContentType())
        {
            throw new StoreException("Send JSON, with the header \"Content-Type: application/json\".");
        }

        try
        {
            return await http.Request.ReadFromJsonAsync<T>(http.RequestAborted)
                   ?? throw new StoreException("Send a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new StoreException($"The JSON isn't valid for this request{(ex.Path is null or "$" ? "" : $". Check {ex.Path}")}.");
        }
    }

    private static async ValueTask<object?> ExplainProblemsAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (StoreException ex)
        {
            return Error(StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (BadHttpRequestException ex)
        {
            return Error(ex.StatusCode, ex.StatusCode == StatusCodes.Status413PayloadTooLarge
                ? $"That's too large. Files can be up to {ContentStore.MaxMegabytes} MB and JSON up to {MaxJsonBytes / 1024} KB." : "The request couldn't be read.");
        }
        catch (InvalidDataException)
        {
            return Error(StatusCodes.Status400BadRequest, "The form couldn't be read.");
        }
    }
}
