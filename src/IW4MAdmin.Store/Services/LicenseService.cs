using System.Linq.Expressions;
using IW4MAdmin.Store.Auth;
using IW4MAdmin.Store.Data;
using Microsoft.EntityFrameworkCore;

namespace IW4MAdmin.Store.Services;

/// <summary>Who may use a paid plugin, and the free licences its owner gives out. Paid ones come from PaymentService.</summary>
public class LicenseService(IDbContextFactory<StoreDbContext> contextFactory, TimeProvider time)
{
    /// <summary>Free plugins, someone's own, and those they have a licence for.</summary>
    public static Expression<Func<Plugin, bool>> CanUse(Guid? accountId) => p =>
        p.PriceAmount == null || p.OwnerId == accountId ||
        p.Licenses.Any(l => l.AccountId == accountId && l.State == LicenseState.Active);

    /// <summary>Everyone who can use a plugin, for its owner.</summary>
    public async Task<List<License>> ListForPluginAsync(Actor actor, int pluginId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Licenses.AsNoTracking().Include(l => l.Account)
            .Where(l => l.PluginId == pluginId && l.Plugin.OwnerId == actor.AccountId && l.State == LicenseState.Active)
            .OrderBy(l => l.Kind).ThenBy(l => l.Account.DisplayName).ToListAsync();
    }

    public async Task<List<License>> ListForAccountAsync(Guid accountId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Licenses.AsNoTracking().Include(l => l.Plugin).ThenInclude(p => p.CurrentRelease)
            .Include(l => l.Plugin).ThenInclude(p => p.Owner)
            .Where(l => l.AccountId == accountId && l.State == LicenseState.Active)
            .OrderBy(l => l.Id).ToListAsync();
    }

    /// <summary>
    /// Gives someone a free licence that lasts until it's taken back. Only the owner can, not an admin: it's their income.
    /// The plugin isn't added to the person's servers, because that would let anyone run code on them.
    /// </summary>
    public async Task GrantAsync(Actor actor, int pluginId, string? discordId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (!await db.Plugins.AnyAsync(p => p.Id == pluginId && p.OwnerId == actor.AccountId && p.PriceAmount != null))
        {
            throw new StoreException("You can only give out licences for your own paid plugins.");
        }

        var id = discordId?.Trim();
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.DiscordId == id)
                      ?? throw new StoreException("Nobody with that Discord ID has signed in to the store. Ask them to sign in once, then try again.");
        if (account.Id == actor.AccountId)
        {
            throw new StoreException("You don't need a licence for your own plugin.");
        }

        if (await db.Licenses.AnyAsync(l => l.PluginId == pluginId && l.AccountId == account.Id &&
                                            l.Kind == LicenseKind.Granted && l.State == LicenseState.Active))
        {
            throw new StoreException($"{account.DisplayName} already has a free licence.");
        }

        db.Licenses.Add(new License
        {
            PluginId = pluginId, AccountId = account.Id, Kind = LicenseKind.Granted, State = LicenseState.Active,
            CreatedAt = time.GetUtcNow().UtcDateTime
        });
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    /// <summary>Takes a free licence back. Paid ones end when they're cancelled or refunded in Stripe.</summary>
    public async Task RevokeAsync(Actor actor, int pluginId, int licenseId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        if (await db.Licenses.Where(l => l.Id == licenseId && l.PluginId == pluginId && l.Plugin.OwnerId == actor.AccountId &&
                                         l.Kind == LicenseKind.Granted && l.State == LicenseState.Active)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.State, LicenseState.Ended)) == 0)
        {
            throw new StoreException("That licence was already taken back.");
        }
    }
}
