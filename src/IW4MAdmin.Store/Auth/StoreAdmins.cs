using System.Security.Claims;
using Microsoft.Extensions.Options;

namespace IW4MAdmin.Store.Auth;

/// <summary>Who is making a change. Services check this themselves instead of trusting the page that called them.</summary>
public record Actor(Guid AccountId, bool IsAdmin)
{
    public void RequireAdmin()
    {
        if (!IsAdmin)
        {
            throw new UnauthorizedAccessException();
        }
    }
}

/// <summary>The admins named in configuration.</summary>
public class StoreAdmins(IOptions<StoreOptions> options)
{
    private readonly HashSet<string> _discordIds = options.Value.Admins
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public bool Any => _discordIds.Count > 0;

    public bool Contains(ClaimsPrincipal user) =>
        user.FindFirstValue(StoreAuthentication.DiscordIdClaim) is { } id && _discordIds.Contains(id);

    public Actor? GetActor(ClaimsPrincipal user) =>
        user.GetAccountId() is { } accountId ? new Actor(accountId, Contains(user)) : null;
}
