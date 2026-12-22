using System.Security.Claims;
using System.Text.Encodings.Web;
using IW4MAdmin.Store.Api;
using IW4MAdmin.Store.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace IW4MAdmin.Store.Auth;

/// <summary>Signs a request in with the API key in its <c>Authorization: Bearer</c> header.</summary>
public class ApiKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    AccountService accounts) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public new const string Scheme = "api-key";
    private const string Bearer = "Bearer ";
    private ApiKeyState _state;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        (var account, _state) = await accounts.UseApiKeyAsync(header[Bearer.Length..], Context.RequestAborted);
        if (account is null || _state != ApiKeyState.Valid)
        {
            return AuthenticateResult.Fail($"The API key is {_state}");
        }

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, account.Id.ToString()),
            new Claim(StoreAuthentication.DiscordIdClaim, account.DiscordId)
        ], Scheme);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (_state == ApiKeyState.Blocked)
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Response.WriteAsJsonAsync(new ApiError("An admin blocked your account from using the API."));
        }

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Response.WriteAsJsonAsync(new ApiError(_state == ApiKeyState.Expired
            ? "Your API key expired. Create a new one in the store."
            : "Send your API key in the header \"Authorization: Bearer <key>\"."));
    }
}
