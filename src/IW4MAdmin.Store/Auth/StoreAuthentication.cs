using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using IW4MAdmin.Store.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace IW4MAdmin.Store.Auth;

/// <summary>
/// Sign-in with Discord. Discord verifies email addresses itself, so the store can trust that someone owns the
/// address in their IW4MAdmin config without sending any mail.
/// </summary>
public static class StoreAuthentication
{
    public const string AdminPolicy = "admin";
    public const string ApiPolicy = "api";
    public const string DiscordIdClaim = "store:discord-id";
    public const string DiscordScheme = "discord";
    private const string ExternalScheme = "external";

    public static Guid? GetAccountId(this ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public static void AddStoreAuthentication(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(StoreOptions.Section).Get<StoreOptions>() ?? new StoreOptions();
        var secure = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;

        var authentication = builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(cookie =>
            {
                cookie.Cookie.Name = "iw4madmin-store";
                cookie.Cookie.SecurePolicy = secure;
                cookie.LoginPath = "/login";
                cookie.AccessDeniedPath = "/";
                cookie.ReturnUrlParameter = "returnUrl";
                cookie.ExpireTimeSpan = TimeSpan.FromDays(30);
            })
            .AddCookie(ExternalScheme, cookie =>
            {
                cookie.Cookie.Name = "iw4madmin-store-external";
                cookie.Cookie.SecurePolicy = secure;
                cookie.ExpireTimeSpan = TimeSpan.FromMinutes(5);
            });

        authentication.AddScheme<AuthenticationSchemeOptions, ApiKeyHandler>(ApiKeyHandler.Scheme, null);

        if (!string.IsNullOrWhiteSpace(options.DiscordClientId) && !string.IsNullOrWhiteSpace(options.DiscordClientSecret))
        {
            AddDiscord(authentication, options.DiscordClientId, options.DiscordClientSecret);
        }

        builder.Services.AddSingleton<StoreAdmins>();
        builder.Services.AddSingleton<IAuthorizationHandler, AdminHandler>();
        builder.Services.AddAuthorizationBuilder().AddPolicy(AdminPolicy, policy => policy
                .RequireAuthenticatedUser().AddRequirements(new AdminRequirement()))
            // only the key counts, never the site's cookie, so another site can't use the API through someone's browser
            .AddPolicy(ApiPolicy, policy => policy.AddAuthenticationSchemes(ApiKeyHandler.Scheme).RequireAuthenticatedUser());
    }

    public static void MapStoreAuthentication(this WebApplication app)
    {
        app.MapGet("/auth/signin", async (string? returnUrl, IAuthenticationSchemeProvider schemes) =>
            await schemes.GetSchemeAsync(DiscordScheme) is null
                ? Results.Redirect("/login")
                : Results.Challenge(new AuthenticationProperties
                {
                    RedirectUri = $"/auth/complete?returnUrl={Uri.EscapeDataString(SafeReturnUrl(returnUrl))}"
                }, [DiscordScheme]));

        app.MapGet("/auth/complete", async (HttpContext http, string? returnUrl, AccountService accounts) =>
        {
            var external = await http.AuthenticateAsync(ExternalScheme);
            await http.SignOutAsync(ExternalScheme);
            return external.Principal is { } principal
                ? await CompleteAsync(http, accounts, returnUrl, principal.FindFirstValue(DiscordIdClaim)!,
                    principal.FindFirstValue(ClaimTypes.Name)!, principal.FindFirstValue(ClaimTypes.Email))
                : Results.Redirect("/login?error=failed");
        });

        // the session cookie is SameSite=Lax, so another site can't sign someone out by posting here
        app.MapPost("/auth/signout", async (HttpContext http) =>
        {
            await http.SignOutAsync();
            return Results.Redirect("/");
        });

        if (app.Environment.IsDevelopment())
        {
            // stand-in for Discord; never mapped outside Development
            app.MapGet("/auth/dev", (HttpContext http, string email, string? returnUrl, AccountService accounts) =>
                CompleteAsync(http, accounts, returnUrl, $"dev:{email}", email.Split('@')[0], email));
        }
    }

    private static async Task<IResult> CompleteAsync(HttpContext http, AccountService accounts, string? returnUrl,
        string discordId, string displayName, string? verifiedEmail)
    {
        var account = await accounts.SignInAsync(discordId, displayName, verifiedEmail, http.RequestAborted);
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, account.Id.ToString()),
            new Claim(ClaimTypes.Name, account.DisplayName),
            new Claim(DiscordIdClaim, account.DiscordId)
        ], CookieAuthenticationDefaults.AuthenticationScheme);

        await http.SignInAsync(new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true });
        return Results.LocalRedirect(SafeReturnUrl(returnUrl));
    }

    /// <summary>Only ever send people back to a page on this site.</summary>
    public static string SafeReturnUrl(string? url) =>
        url is ['/', ..] && !url.StartsWith("//") && !url.Contains('\\') && !url.Any(char.IsControl) ? url : "/account";

    private static void AddDiscord(AuthenticationBuilder authentication, string clientId, string clientSecret) =>
        authentication.AddOAuth(DiscordScheme, oauth =>
        {
            oauth.ClientId = clientId;
            oauth.ClientSecret = clientSecret;
            oauth.SignInScheme = ExternalScheme;
            oauth.CallbackPath = "/signin-discord";
            oauth.UsePkce = true;
            oauth.AuthorizationEndpoint = "https://discord.com/oauth2/authorize";
            oauth.TokenEndpoint = "https://discord.com/api/oauth2/token";
            oauth.UserInformationEndpoint = "https://discord.com/api/users/@me";
            oauth.Scope.Add("identify");
            oauth.Scope.Add("email");

            oauth.Events.OnCreatingTicket = async context =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
                using var response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(
                    await response.Content.ReadAsStringAsync(context.HttpContext.RequestAborted));

                var user = json.RootElement;
                context.Identity!.AddClaim(new Claim(DiscordIdClaim, user.GetString("id")!));
                context.Identity.AddClaim(new Claim(ClaimTypes.Name,
                    user.GetString("global_name") ?? user.GetString("username")!));

                // an unverified address is just something the user typed in
                var isVerified = user.TryGetProperty("verified", out var verified) &&
                                 verified.ValueKind == JsonValueKind.True;
                if (isVerified && user.GetString("email") is { } email)
                {
                    context.Identity.AddClaim(new Claim(ClaimTypes.Email, email));
                }
            };

            oauth.Events.OnRemoteFailure = context =>
            {
                context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(typeof(StoreAuthentication))
                    .LogWarning(context.Failure, "Discord sign-in failed");
                context.Response.Redirect("/login?error=failed");
                context.HandleResponse();
                return Task.CompletedTask;
            };
        });

    private class AdminRequirement : IAuthorizationRequirement;

    private class AdminHandler(StoreAdmins admins) : AuthorizationHandler<AdminRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, AdminRequirement requirement)
        {
            if (admins.Contains(context.User))
            {
                context.Succeed(requirement);
            }

            return Task.CompletedTask;
        }
    }
}
