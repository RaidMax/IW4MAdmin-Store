using IW4MAdmin.Store.Auth;
using IW4MAdmin.Store.Data;
using Microsoft.EntityFrameworkCore;

namespace IW4MAdmin.Store.Services;

public enum ApiKeyState { Unknown, Valid, Expired, Blocked }

/// <summary>What admins see of an account. It leaves out the email address, because they don't need it.</summary>
public record UserSummary(Guid Id, string DisplayName, string DiscordId, DateTime CreatedAt, DateTime LastSignInAt,
    int Servers, DateTime? LastServerSeenAt, List<UserSubscription> Subscriptions);

/// <param name="IsUsable">False for a paid plugin the account has no licence for, so its servers don't get it.</param>
public record UserSubscription(int PluginId, string Plugin, PluginStatus Status, DateTime SubscribedAt, bool IsUsable);

public class AccountService(IDbContextFactory<StoreDbContext> contextFactory, TimeProvider time)
{
    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    /// <param name="verifiedEmail">Null unless Discord confirms it verified the address.</param>
    public async Task<Account> SignInAsync(string discordId, string displayName, string? verifiedEmail,
        CancellationToken token)
    {
        await using var db = await contextFactory.CreateDbContextAsync(token);
        var now = time.GetUtcNow().UtcDateTime;
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.DiscordId == discordId, token);
        if (account is null)
        {
            account = new Account { DiscordId = discordId, DisplayName = displayName, CreatedAt = now };
            db.Accounts.Add(account);
        }

        account.DisplayName = displayName;
        account.VerifiedEmail = string.IsNullOrWhiteSpace(verifiedEmail) ? null : NormalizeEmail(verifiedEmail);
        account.LastSignInAt = now;
        await db.SaveChangesAsync(token);
        return account;
    }

    public async Task<Account?> GetAsync(Guid accountId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Accounts.AsNoTracking().AsSplitQuery()
            .Include(a => a.Instances.OrderByDescending(i => i.LastSeenAt))
            .Include(a => a.Subscriptions).ThenInclude(s => s.Plugin).ThenInclude(p => p.CurrentRelease)
            .Include(a => a.Subscriptions).ThenInclude(s => s.Plugin).ThenInclude(p => p.Owner)
            .FirstOrDefaultAsync(a => a.Id == accountId);
    }

    /// <summary>Replaces the account's store key. The returned value can't be retrieved again.</summary>
    /// <param name="replacing">
    /// Hint of the key the owner saw, or null if there was none. When it's no longer the current one this returns null
    /// and changes nothing, so sending the same form twice can't replace a key that was just handed out.
    /// </param>
    public async Task<string?> CreateStoreKeyAsync(Guid accountId, string? replacing)
    {
        var key = StoreKey.Generate();
        var hash = StoreKey.Hash(key);
        await using var db = await contextFactory.CreateDbContextAsync();
        var changed = await db.Accounts.Where(a => a.Id == accountId && a.StoreKeyHint == replacing)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.StoreKeyHash, hash)
                .SetProperty(a => a.StoreKeyHint, key[^4..]));
        return changed == 0 ? null : key;
    }

    /// <summary>
    /// Creates the account's only API key, replacing any it had, under the same rules as <see cref="CreateStoreKeyAsync"/>.
    /// </summary>
    /// <param name="lifetime">Null for a key that doesn't expire.</param>
    public async Task<string?> CreateApiKeyAsync(Guid accountId, string? replacing, TimeSpan? lifetime)
    {
        var key = StoreKey.Generate(StoreKey.ApiPrefix);
        var hash = StoreKey.Hash(key);
        var now = time.GetUtcNow().UtcDateTime;
        await using var db = await contextFactory.CreateDbContextAsync();
        var changed = await db.Accounts.Where(a => a.Id == accountId && a.ApiKeyHint == replacing && !a.IsApiBlocked)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.ApiKeyHash, hash)
                .SetProperty(a => a.ApiKeyHint, key[^4..])
                .SetProperty(a => a.ApiKeyCreatedAt, now)
                .SetProperty(a => a.ApiKeyExpiresAt, now + lifetime)
                .SetProperty(a => a.ApiKeyLastUsedAt, (DateTime?)null));
        return changed == 0 ? null : key;
    }

    /// <summary>Owners can delete their own key, admins anyone's.</summary>
    public async Task DeleteApiKeyAsync(Actor actor, Guid accountId)
    {
        if (actor.AccountId != accountId)
        {
            actor.RequireAdmin();
        }

        await using var db = await contextFactory.CreateDbContextAsync();
        await db.Accounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.ApiKeyHash, (string?)null)
            .SetProperty(a => a.ApiKeyHint, (string?)null)
            .SetProperty(a => a.ApiKeyCreatedAt, (DateTime?)null)
            .SetProperty(a => a.ApiKeyExpiresAt, (DateTime?)null)
            .SetProperty(a => a.ApiKeyLastUsedAt, (DateTime?)null));
    }

    /// <summary>The account a key belongs to, and why it can't be used right now if that's the case.</summary>
    public async Task<(Account? Account, ApiKeyState State)> UseApiKeyAsync(string key, CancellationToken token)
    {
        var hash = StoreKey.Hash(key);
        var now = time.GetUtcNow().UtcDateTime;
        await using var db = await contextFactory.CreateDbContextAsync(token);
        if (await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.ApiKeyHash == hash, token) is not { } account)
        {
            return (null, ApiKeyState.Unknown);
        }

        if (account.IsApiBlocked || account.ApiKeyExpiresAt <= now)
        {
            return (account, account.IsApiBlocked ? ApiKeyState.Blocked : ApiKeyState.Expired);
        }

        // once a minute is close enough, and saves a write on every request
        var minuteAgo = now.AddMinutes(-1);
        if (account.ApiKeyLastUsedAt is null || account.ApiKeyLastUsedAt < minuteAgo)
        {
            await db.Accounts.Where(a => a.Id == account.Id && a.ApiKeyHash == hash)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.ApiKeyLastUsedAt, now), token);
        }

        return (account, ApiKeyState.Valid);
    }

    /// <summary>Everyone who has signed in, the newest first.</summary>
    public async Task<List<UserSummary>> ListUsersAsync(Actor actor)
    {
        actor.RequireAdmin();
        await using var db = await contextFactory.CreateDbContextAsync();
        // the same rule as LicenseService.CanUse
        var subscriptions = (await db.Subscriptions.OrderBy(s => s.Plugin.Name).ThenBy(s => s.PluginId)
                .Select(s => new
                {
                    s.AccountId,
                    Subscription = new UserSubscription(s.PluginId, s.Plugin.Name, s.Plugin.Status, s.SubscribedAt,
                        s.Plugin.PriceAmount == null || s.Plugin.OwnerId == s.AccountId ||
                        s.Plugin.Licenses.Any(l => l.AccountId == s.AccountId && l.State == LicenseState.Active))
                }).ToListAsync())
            .ToLookup(s => s.AccountId, s => s.Subscription);
        var accounts = await db.Accounts.AsNoTracking().OrderByDescending(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => new { Account = a, Servers = a.Instances.Count, LastSeenAt = a.Instances.Max(i => (DateTime?)i.LastSeenAt) })
            .ToListAsync();
        return accounts.Select(a => new UserSummary(a.Account.Id, a.Account.DisplayName, a.Account.DiscordId,
            a.Account.CreatedAt, a.Account.LastSignInAt, a.Servers, a.LastSeenAt, subscriptions[a.Account.Id].ToList())).ToList();
    }

    /// <summary>Everyone with an API key or blocked from having one, the most recently used first.</summary>
    public async Task<List<Account>> ListApiAccessAsync(Actor actor)
    {
        actor.RequireAdmin();
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Accounts.AsNoTracking().Where(a => a.ApiKeyHash != null || a.IsApiBlocked)
            .OrderByDescending(a => a.ApiKeyLastUsedAt).ThenBy(a => a.DisplayName).ToListAsync();
    }

    public async Task SetApiBlockedAsync(Actor actor, Guid accountId, bool blocked)
    {
        actor.RequireAdmin();
        await using var db = await contextFactory.CreateDbContextAsync();
        await db.Accounts.Where(a => a.Id == accountId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsApiBlocked, blocked));
    }

    /// <summary>For someone who has no key yet, so isn't in the list.</summary>
    public async Task BlockFromApiAsync(Actor actor, string? discordId)
    {
        actor.RequireAdmin();
        var id = discordId?.Trim();
        await using var db = await contextFactory.CreateDbContextAsync();
        if (await db.Accounts.Where(a => a.DiscordId == id)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsApiBlocked, true)) == 0)
        {
            throw new StoreException("Nobody with that Discord ID has signed in to the store.");
        }
    }

    public async Task SetEmailMatchingAsync(Guid accountId, bool allowed)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        await db.Accounts.Where(a => a.Id == accountId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AllowEmailMatching, allowed));
    }
}
