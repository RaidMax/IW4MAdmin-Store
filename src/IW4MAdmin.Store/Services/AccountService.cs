using IW4MAdmin.Store.Data;
using Microsoft.EntityFrameworkCore;

namespace IW4MAdmin.Store.Services;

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

    public async Task SetEmailMatchingAsync(Guid accountId, bool allowed)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        await db.Accounts.Where(a => a.Id == accountId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AllowEmailMatching, allowed));
    }
}
