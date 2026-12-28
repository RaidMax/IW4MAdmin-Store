using IW4MAdmin.Store;
using IW4MAdmin.Store.Api;
using IW4MAdmin.Store.Auth;
using IW4MAdmin.Store.Components;
using IW4MAdmin.Store.Data;
using IW4MAdmin.Store.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Stripe;
using AccountService = IW4MAdmin.Store.Services.AccountService;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<StoreOptions>(builder.Configuration.GetSection(StoreOptions.Section));
var dataPath = Path.GetFullPath(
    builder.Configuration[$"{StoreOptions.Section}:{nameof(StoreOptions.DataPath)}"] ?? new StoreOptions().DataPath);
Directory.CreateDirectory(dataPath);

// Uploads are buffered here while they arrive. ASP.NET Core expects the directory to exist.
if (Environment.GetEnvironmentVariable("ASPNETCORE_TEMP") is { Length: > 0 } uploadBuffer)
{
    Directory.CreateDirectory(uploadBuffer);
}

builder.Services.AddDbContextFactory<StoreDbContext>(options =>
    options.UseSqlite($"Data Source={Path.Combine(dataPath, "store.db")}"));
builder.Services.AddDataProtection()
    .SetApplicationName("IW4MAdmin.Store")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataPath, "keys")));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ContentStore>();
builder.Services.AddSingleton<AccountService>();
builder.Services.AddSingleton<CatalogService>();
builder.Services.AddSingleton<LicenseService>();
builder.Services.AddSingleton<PaymentService>();
builder.Services.AddSingleton<IStripeClient>(services =>
    new StripeClient(services.GetRequiredService<IOptions<StoreOptions>>().Value.StripeSecretKey is { Length: > 0 } key ? key : null));
builder.Services.AddHostedService<SuspendedPluginBilling>();
builder.Services.AddSingleton<ListingService>();
builder.Services.AddSingleton<PluginDeliveryService>();
builder.Services.AddSingleton<BuildDeliveryService>();

builder.AddStoreAuthentication();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddRazorComponents();

// One plugin per request is held in memory while it's sent. Queue bursts (every instance restarting after an update) rather
// than limit per address: behind a misconfigured proxy that would lock everybody out at once.
builder.Services.AddRateLimiter(limiter =>
{
    limiter.AddConcurrencyLimiter("delivery", options =>
    {
        options.PermitLimit = 12;
        options.QueueLimit = 500;
    });
    limiter.AddStoreApiLimit();
});

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<StoreDbContext>>();
    await using var db = await factory.CreateDbContextAsync();
    await db.Database.MigrateAsync();
}

if (!app.Services.GetRequiredService<StoreAdmins>().Any)
{
    app.Logger.LogWarning("Store:Admins is empty, so nobody can approve new listings");
}

var payments = app.Services.GetRequiredService<PaymentService>();
if (payments.IsEnabled && !payments.CanReadEvents)
{
    app.Logger.LogWarning("Store:StripeWebhookSecret is empty, so refunds and ended subscriptions go unnoticed");
}

if (app.Environment.IsProduction() && payments.IsTestMode)
{
    app.Logger.LogWarning("Store:StripeSecretKey is a test key, so plugins can be bought without real money");
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.Use((http, next) =>
{
    // the page for a failed form post is only shown; as a POST it would fail the same antiforgery check again
    if (http.Features.Get<IStatusCodeReExecuteFeature>() is not null)
    {
        http.Request.Method = HttpMethods.Get;
    }

    return next(http);
});
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseAntiforgery();
app.Use((http, next) =>
{
    // Blazor answers these with an empty page, so stop here and let the status code page explain it
    if (http.Features.Get<IAntiforgeryValidationFeature>() is not { IsValid: false } validation)
    {
        return next(http);
    }

    http.Features.Set<IAntiforgeryValidationFeature>(null); // or the status code page is refused too
    http.Response.StatusCode = (validation.Error?.GetBaseException() as BadHttpRequestException)?.StatusCode
        ?? StatusCodes.Status400BadRequest;
    return Task.CompletedTask;
});

app.MapStaticAssets();
app.MapStoreAuthentication();
app.MapStoreApi();
app.MapStorePayments();
app.MapGet("/health", () => "ok");

// The contract with every deployed IW4MAdmin instance, reached through a redirect from Master.
app.MapGet("/plugin_subscriptions", async (HttpContext http, PluginDeliveryService delivery, BuildDeliveryService builds) =>
{
    var subscriptionId = http.Request.Query["subscription_id"].FirstOrDefault();
    var instanceId = http.Request.Query["instance_id"].FirstOrDefault();
    http.Response.Headers.CacheControl = "no-store";

    if (subscriptionId is null || instanceId is null)
    {
        http.Response.StatusCode = StatusCodes.Status400BadRequest;
        await http.Response.WriteAsJsonAsync(new { content = "subscription_id and instance_id are required" });
        return;
    }

    if (builds.Handles(subscriptionId))
    {
        await builds.WriteAsync(http, subscriptionId, instanceId);
        return;
    }

    http.Response.ContentType = "application/json; charset=utf-8";
    await delivery.WriteContentAsync(subscriptionId, instanceId,
        http.Request.Headers[PluginDeliveryService.CapabilitiesHeader], http.Response.BodyWriter, http.RequestAborted);
}).RequireRateLimiting("delivery");

app.MapGet("/plugins/{slug}/download", async (string slug, HttpContext http, CatalogService catalog, ContentStore content) =>
    await catalog.GetDownloadAsync(slug, http.User.GetAccountId()) is { } release
        ? Results.File(content.OpenRead(release.StoredName), "application/octet-stream", release.FileName)
        : Results.NotFound());

// Lets admins look inside a plugin before approving it, and authors get their own files back.
app.MapGet("/publish/releases/{id:int}/file", async (int id, HttpContext http, StoreAdmins admins,
    ListingService listings, ContentStore content) =>
    admins.GetActor(http.User) is { } actor && await listings.GetReleaseAsync(actor, id) is { } release
        ? Results.File(content.OpenRead(release.StoredName), "application/octet-stream", release.FileName)
        : Results.NotFound()).RequireAuthorization();

app.MapRazorComponents<App>();

app.Run();

public partial class Program;
