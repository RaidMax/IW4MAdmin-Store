using IW4MAdmin.Store.Data;
using Microsoft.EntityFrameworkCore;

namespace IW4MAdmin.Store.Services;

public record CatalogEntry(int Id, string Slug, string Name, string Author, string Publisher, string Summary,
    string Description, string Tags, string Version, int Subscribers, bool IsSubscribed,
    Price? Price = null, bool IsLicensed = false, bool IsOnSale = false);

/// <summary>What visitors see, and what they subscribe to.</summary>
public class CatalogService(IDbContextFactory<StoreDbContext> contextFactory, PaymentService payments, TimeProvider time)
{
    /// <summary>
    /// The author is free text, so when it isn't the Discord name of the account behind the listing, that's shown too.
    /// </summary>
    public static string Byline(string author, string publisher) =>
        author.Trim().Length == 0 ? publisher
            : string.Equals(author.Trim(), publisher.Trim(), StringComparison.OrdinalIgnoreCase) ? author
            : $"{author} (Published by {publisher})";

    public async Task<List<CatalogEntry>> ListAsync(Guid? accountId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        var licensed = (await db.Plugins.Where(LicenseService.CanUse(accountId)).Select(p => p.Id).ToListAsync()).ToHashSet();
        return (await db.Plugins
            .Where(p => p.Status == PluginStatus.Published && p.CurrentRelease != null)
            .OrderBy(p => p.Name)
            .Select(p => new
            {
                Plugin = p, Publisher = p.Owner.DisplayName, p.Owner.CanSell, p.CurrentRelease!.Version,
                Subscribers = p.Subscriptions.Count, IsSubscribed = p.Subscriptions.Any(s => s.AccountId == accountId)
            }).AsNoTracking().ToListAsync())
            .Select(e => new CatalogEntry(e.Plugin.Id, e.Plugin.Slug, e.Plugin.Name, e.Plugin.Author, e.Publisher,
                e.Plugin.Summary, e.Plugin.Description, e.Plugin.Tags, e.Version, e.Subscribers, e.IsSubscribed,
                e.Plugin.Price, licensed.Contains(e.Plugin.Id), e.CanSell && payments.IsEnabled))
            .ToList();
    }

    /// <summary>A plugin visible to this account: published, or unlisted and already subscribed to or licensed.</summary>
    public async Task<Plugin?> GetAsync(string slug, Guid? accountId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Plugins.AsNoTracking().AsSplitQuery().Include(p => p.CurrentRelease).Include(p => p.Owner)
            .Include(p => p.Subscriptions.Where(s => s.AccountId == accountId))
            .Include(p => p.Licenses.Where(l => l.AccountId == accountId && l.State == LicenseState.Active))
            .FirstOrDefaultAsync(p => p.Slug == slug && p.CurrentReleaseId != null &&
                                      (p.Status == PluginStatus.Published ||
                                       (p.Status == PluginStatus.Unlisted &&
                                        (p.Subscriptions.Any(s => s.AccountId == accountId) ||
                                         p.Licenses.Any(l => l.AccountId == accountId && l.State == LicenseState.Active)))));
    }

    /// <summary>The file of a .cs plugin, for instances too old to fetch it. Null for other plugins.</summary>
    public async Task<PluginRelease?> GetDownloadAsync(string slug, Guid? accountId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Plugins.AsNoTracking().Where(LicenseService.CanUse(accountId))
            .Where(p => p.Slug == slug && p.Status == PluginStatus.Published &&
                        p.CurrentRelease!.ContentType == PluginContentType.CSharpScript)
            .Select(p => p.CurrentRelease).FirstOrDefaultAsync();
    }

    public async Task<int> CountSubscribersAsync(int pluginId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Subscriptions.CountAsync(s => s.PluginId == pluginId);
    }

    public async Task SubscribeAsync(Guid accountId, int pluginId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        if (!await db.Plugins.AnyAsync(p => p.Id == pluginId && (p.Status == PluginStatus.Published ||
                p.Status == PluginStatus.Unlisted &&
                p.Licenses.Any(l => l.AccountId == accountId && l.State == LicenseState.Active))))
        {
            throw new StoreException("This plugin is no longer available.");
        }

        if (!await db.Plugins.Where(LicenseService.CanUse(accountId)).AnyAsync(p => p.Id == pluginId))
        {
            throw new StoreException("This is a paid plugin, and you don't have a licence for it.");
        }

        if (await db.Subscriptions.AnyAsync(s => s.AccountId == accountId && s.PluginId == pluginId))
        {
            return;
        }

        db.Subscriptions.Add(new Subscription
        {
            AccountId = accountId, PluginId = pluginId, SubscribedAt = time.GetUtcNow().UtcDateTime
        });
        await db.SaveChangesAsync();
    }

    public async Task UnsubscribeAsync(Guid accountId, int pluginId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        await db.Subscriptions.Where(s => s.AccountId == accountId && s.PluginId == pluginId).ExecuteDeleteAsync();
    }
}
