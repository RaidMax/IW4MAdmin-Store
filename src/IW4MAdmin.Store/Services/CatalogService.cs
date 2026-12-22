using IW4MAdmin.Store.Data;
using Microsoft.EntityFrameworkCore;

namespace IW4MAdmin.Store.Services;

public record CatalogEntry(int Id, string Slug, string Name, string Author, string Publisher, string Summary,
    string Description, string Tags, string Version, int Subscribers, bool IsSubscribed)
{
    public string[] TagList => Tags.Split(',', StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>What visitors see, and what they subscribe to.</summary>
public class CatalogService(IDbContextFactory<StoreDbContext> contextFactory, TimeProvider time)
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
        return await db.Plugins
            .Where(p => p.Status == PluginStatus.Published && p.CurrentRelease != null)
            .OrderBy(p => p.Name)
            .Select(p => new CatalogEntry(p.Id, p.Slug, p.Name, p.Author, p.Owner.DisplayName, p.Summary,
                p.Description, p.Tags, p.CurrentRelease!.Version,
                p.Subscriptions.Count, p.Subscriptions.Any(s => s.AccountId == accountId)))
            .ToListAsync();
    }

    /// <summary>A plugin visible to this account: published, or unlisted and already subscribed to.</summary>
    public async Task<Plugin?> GetAsync(string slug, Guid? accountId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Plugins.AsNoTracking().Include(p => p.CurrentRelease).Include(p => p.Owner)
            .Include(p => p.Subscriptions.Where(s => s.AccountId == accountId))
            .FirstOrDefaultAsync(p => p.Slug == slug && p.CurrentReleaseId != null &&
                                      (p.Status == PluginStatus.Published ||
                                       (p.Status == PluginStatus.Unlisted &&
                                        p.Subscriptions.Any(s => s.AccountId == accountId))));
    }

    /// <summary>The file of a .cs plugin, for instances too old to fetch it. Null for other plugins.</summary>
    public async Task<PluginRelease?> GetDownloadAsync(string slug)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Plugins.AsNoTracking()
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
        if (!await db.Plugins.AnyAsync(p => p.Id == pluginId && p.Status == PluginStatus.Published))
        {
            throw new StoreException("This plugin is no longer available.");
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
