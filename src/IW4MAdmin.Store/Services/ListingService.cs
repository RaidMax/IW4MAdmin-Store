using System.Linq.Expressions;
using System.Text.Json;
using System.Text.RegularExpressions;
using IW4MAdmin.Store.Auth;
using IW4MAdmin.Store.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace IW4MAdmin.Store.Services;

public record ListingSummary(int Id, string Slug, string Name, Guid OwnerId, string Publisher, string Author, string? Version, PluginStatus Status, int Subscribers,
    bool HasUpdateToReview)
{
    public bool NeedsReview => Status == PluginStatus.InReview || HasUpdateToReview;
}

/// <summary>The parts of a listing its author writes. Form binding sets what a request leaves out to null.</summary>
public class ListingDetails
{
    public string Name { get; set => field = value ?? ""; } = "";
    public string Slug { get; set => field = value ?? ""; } = "";
    public string Summary { get; set => field = value ?? ""; } = "";
    public string Description { get; set => field = value ?? ""; } = "";

    /// <summary>Separated by commas, in whatever way they were typed.</summary>
    public string Tags { get; set => field = value ?? ""; } = "";

    public string? HelpUrl { get; set; }
    public string? MinimumVersion { get; set; }

    /// <summary>Such as "4.99". Empty when the plugin is free.</summary>
    public string Price { get; set => field = value ?? ""; } = "";

    public string Currency { get; set => field = value ?? ""; } = Data.Price.Currencies[0];
    public BillingPeriod Billing { get; set; }

    /// <summary>Ignored unless an admin is saving.</summary>
    public string Author { get; set => field = value ?? ""; } = "";
}

/// <summary>
/// Creating, reviewing and moderating listings. A listing goes Draft, InReview, then Published or Rejected. Once it's
/// approved, its author's changes are collected in a <see cref="ListingUpdate"/> that an admin has to accept.
/// Status changes name the state they expect in the update itself, so two people acting at once can't both succeed.
/// </summary>
public partial class ListingService(
    IDbContextFactory<StoreDbContext> contextFactory,
    ContentStore contentStore,
    PaymentService payments,
    TimeProvider time)
{
    /// <summary>Drafts, reviews, rejections and suspensions an author can have at once. Limits spam and disk use.</summary>
    public const int MaxUnapprovedListings = 3;

    public const int MaxTags = 5;
    public const int MaxTagLength = 24;
    public const int MaxSummaryLength = 160;

    private const int ReleasesKept = 10;
    private const string ChangedMessage = "This listing changed since you opened it. Reload the page and check it again.";

    // checking a bundle reads an assembly into memory, so don't let many run at once
    private readonly SemaphoreSlim _inspections = new(2);

    public Task<List<ListingSummary>> ListOwnAsync(Actor actor) => ListAsync(p => p.OwnerId == actor.AccountId);

    public Task<List<ListingSummary>> ListAllAsync(Actor actor)
    {
        actor.RequireAdmin();
        return ListAsync(_ => true);
    }

    private async Task<List<ListingSummary>> ListAsync(Expression<Func<Plugin, bool>> filter)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Plugins.Where(filter).OrderBy(p => p.Name)
            .Select(p => new ListingSummary(p.Id, p.Slug, p.Name, p.OwnerId, p.Owner.DisplayName,
                p.Author == "" ? p.Owner.DisplayName : p.Author, p.CurrentRelease == null ? null : p.CurrentRelease.Version, p.Status, p.Subscriptions.Count,
                PluginStatuses.Delivered.Contains(p.Status) && p.Update != null && !p.Update.IsRejected))
            .ToListAsync();
    }

    /// <summary>Null when it doesn't exist or isn't this person's to see.</summary>
    public Task<Plugin?> GetAsync(Actor actor, int id) =>
        FindAsync(p => p.Id == id && (actor.IsAdmin || p.OwnerId == actor.AccountId));

    /// <summary>A listing of this person's own, even for an admin.</summary>
    public Task<Plugin?> GetOwnAsync(Actor actor, string slug) =>
        FindAsync(p => p.Slug == slug && p.OwnerId == actor.AccountId);

    private async Task<Plugin?> FindAsync(Expression<Func<Plugin, bool>> filter)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Plugins.AsNoTracking().Include(p => p.Owner).Include(p => p.Update)
            .Include(p => p.Releases.OrderByDescending(r => r.Id))
            .FirstOrDefaultAsync(filter);
    }

    /// <summary>What someone changing the listing starts from: their proposed text if there is any, or else the saved one.</summary>
    public static ListingDetails GetEditableDetails(Actor actor, Plugin plugin) =>
        (NeedsApproval(actor, plugin) && plugin.Update is { } update ? ReadDetails(update) : null) ?? new ListingDetails
        {
            Name = plugin.Name, Slug = plugin.Slug, Author = plugin.Author, Summary = plugin.Summary,
            Description = plugin.Description, Tags = plugin.Tags, HelpUrl = plugin.HelpUrl,
            MinimumVersion = plugin.MinimumVersion, Price = plugin.Price?.Number ?? "",
            Currency = plugin.Currency ?? Price.Currencies[0], Billing = plugin.Billing
        };

    public async Task<PluginRelease?> GetReleaseAsync(Actor actor, int releaseId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Releases.AsNoTracking().FirstOrDefaultAsync(r =>
            r.Id == releaseId && (actor.IsAdmin || r.Plugin.OwnerId == actor.AccountId));
    }

    public async Task<int> CreateAsync(Actor actor, ListingDetails details)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        await ValidateAsync(db, details, id: 0);
        RequirePayments(details, isPaid: false);

        if (!actor.IsAdmin && await db.Plugins.CountAsync(p => p.OwnerId == actor.AccountId &&
                !PluginStatuses.Delivered.Contains(p.Status)) >= MaxUnapprovedListings)
        {
            throw new StoreException(
                $"You already have {MaxUnapprovedListings} listings that aren't approved. Finish or delete one first.");
        }

        var plugin = new Plugin
        {
            OwnerId = actor.AccountId, Author = "", Slug = "", Name = "", Summary = "",
            CreatedAt = time.GetUtcNow().UtcDateTime
        };
        Apply(actor, plugin, details);
        db.Plugins.Add(plugin);
        await db.SaveChangesAsync();
        return plugin.Id;
    }

    public async Task UpdateAsync(Actor actor, int id, ListingDetails details)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var plugin = await FindEditableAsync(db, actor, id);
        RequirePayments(details, isPaid: plugin.PriceAmount is not null);
        if (plugin.Status is PluginStatus.Published or PluginStatus.Unlisted or PluginStatus.Suspended &&
            plugin.PriceAmount is null != Price.Parse(details) is null)
        {
            throw new StoreException("A published plugin can't switch between free and paid, because of the people who already have it. Add it as a new plugin.");
        }

        if (NeedsApproval(actor, plugin))
        {
            details.Slug = plugin.Slug; // links to an approved listing shouldn't break
            await ValidateAsync(db, details, id);
            ProposeChange(plugin).Details = JsonSerializer.Serialize(details);
        }
        else
        {
            await ValidateAsync(db, details, id);
            Apply(actor, plugin, details);
        }

        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    /// <summary>
    /// Stores an upload. It becomes the release instances receive, unless an author is updating an approved listing:
    /// then it waits for an admin and instances keep getting the current one.
    /// </summary>
    public async Task<PluginRelease> AddReleaseAsync(Actor actor, int id, string fileName, Stream content,
        string? version, string? notes, CancellationToken token)
    {
        await using (var check = await contextFactory.CreateDbContextAsync(token))
        {
            await FindEditableAsync(check, actor, id);
        }

        ReleaseInspector.RequireSupportedType(fileName);
        var file = await contentStore.SaveAsync(content, token);
        PluginRelease release;
        List<string> removed;
        try
        {
            InspectedRelease inspected;
            await _inspections.WaitAsync(token);
            try
            {
                await using var stored = contentStore.OpenRead(file.StoredName);
                inspected = ReleaseInspector.Inspect(fileName, stored);
            }
            finally
            {
                _inspections.Release();
            }

            release = new PluginRelease
            {
                PluginId = id, Notes = Limit(notes, 4000, "The release notes") ?? "",
                Version = Limit(version, 40, "The version") ?? Limit(inspected.Version, 40, "The version")
                    ?? throw new StoreException("Enter a version. This file type doesn't carry one."),
                FileName = Path.GetFileName(fileName), StoredName = file.StoredName, ContentType = inspected.Type,
                Size = file.Size, Sha256 = file.Sha256, UploadedAt = time.GetUtcNow().UtcDateTime
            };

            await using var db = await contextFactory.CreateDbContextAsync(token);
            await using var transaction = await db.Database.BeginTransactionAsync(token);

            // look again: it may have been submitted, approved or suspended while a large file was uploading
            var plugin = await FindEditableAsync(db, actor, id);
            var isLive = PluginStatuses.Delivered.Contains(plugin.Status);
            if (isLive && await db.Releases.AnyAsync(r => r.Id == plugin.CurrentReleaseId &&
                    (r.ContentType == PluginContentType.CSharpScript) !=
                    (release.ContentType == PluginContentType.CSharpScript), token))
            {
                throw new StoreException(
                    "A published plugin can't switch between .cs and the other file types, because servers on older IW4MAdmin versions would lose it. Add it as a new plugin.");
            }

            release.IsApproved = isLive && actor.IsAdmin;
            db.Releases.Add(release);
            await db.SaveChangesAsync(token);
            if (NeedsApproval(actor, plugin))
            {
                ProposeChange(plugin).ReleaseId = release.Id;
            }
            else
            {
                plugin.CurrentReleaseId = release.Id;
            }

            await db.SaveChangesAsync(token);
            removed = await RemoveOldReleasesAsync(db, plugin, token);
            await transaction.CommitAsync(token);
        }
        catch
        {
            contentStore.Delete(file.StoredName);
            throw;
        }

        // outside the try: once committed, a problem here must not delete the new file
        removed.ForEach(contentStore.Delete);
        return release;
    }

    /// <summary>Makes an earlier release the one instances receive.</summary>
    public async Task SetCurrentReleaseAsync(Actor actor, int id, int releaseId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        await FindEditableAsync(db, actor, id);
        await ChangeAsync(db, p => p.Id == id &&
                                   p.Releases.Any(r => r.Id == releaseId && (r.IsApproved || actor.IsAdmin)) &&
                                   (actor.IsAdmin || PluginStatuses.AuthorEditable.Contains(p.Status)),
            s => s.SetProperty(p => p.CurrentReleaseId, releaseId));
    }

    /// <summary>Asks for approval. An admin's own listing doesn't need any and is published straight away.</summary>
    public async Task SubmitAsync(Actor actor, int id)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        var plugin = await FindEditableAsync(db, actor, id);
        if (plugin.CurrentReleaseId is null)
        {
            throw new StoreException("Upload a release first.");
        }

        var next = actor.IsAdmin && plugin.OwnerId == actor.AccountId ? PluginStatus.Published : PluginStatus.InReview;
        await using var transaction = await db.Database.BeginTransactionAsync();
        await ChangeAsync(db, p => p.Id == id && p.CurrentReleaseId != null &&
                                   (p.Status == PluginStatus.Draft || p.Status == PluginStatus.Rejected),
            s => s.SetProperty(p => p.Status, next).SetProperty(p => p.ReviewNote, (string?)null));
        if (next == PluginStatus.Published)
        {
            await MarkCurrentApprovedAsync(db, id);
        }

        await transaction.CommitAsync();
    }

    /// <summary>Takes a listing back out of review so its author can change it.</summary>
    public Task WithdrawAsync(Actor actor, int id) => ChangeStatusAsync(
        p => p.Id == id && (actor.IsAdmin || p.OwnerId == actor.AccountId) && p.Status == PluginStatus.InReview,
        PluginStatus.Draft);

    public Task SetListedAsync(Actor actor, int id, bool listed) => ChangeStatusAsync(
        p => p.Id == id && (actor.IsAdmin || p.OwnerId == actor.AccountId) &&
             p.Status == (listed ? PluginStatus.Unlisted : PluginStatus.Published),
        listed ? PluginStatus.Published : PluginStatus.Unlisted);

    /// <param name="releaseId">The release the admin looked at. Approving fails if the author has replaced it.</param>
    public async Task ApproveAsync(Actor actor, int id, int releaseId)
    {
        actor.RequireAdmin();
        await using var db = await contextFactory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await ChangeAsync(db, p => p.Id == id && p.Status == PluginStatus.InReview && p.CurrentReleaseId == releaseId,
            s => s.SetProperty(p => p.Status, PluginStatus.Published).SetProperty(p => p.ReviewNote, (string?)null));
        await MarkCurrentApprovedAsync(db, id);
        await transaction.CommitAsync();
    }

    /// <param name="revision">The revision the admin looked at. Approving fails if the author changed it since.</param>
    public async Task ApproveUpdateAsync(Actor actor, int id, Guid revision)
    {
        actor.RequireAdmin();
        await using var db = await contextFactory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var plugin = await FindForUpdateReviewAsync(db, id, revision);
        var update = plugin.Update!;

        if (ReadDetails(update) is { } details)
        {
            details.Slug = plugin.Slug;
            details.Author = plugin.Author;
            Apply(actor, plugin, details);
        }

        if (update.Release is { } release)
        {
            release.IsApproved = true;
            plugin.CurrentReleaseId = release.Id;
        }

        db.Updates.Remove(update);
        plugin.Update = null;
        await db.SaveChangesAsync();
        var removed = await RemoveOldReleasesAsync(db, plugin, default);
        await transaction.CommitAsync();
        removed.ForEach(contentStore.Delete);
    }

    /// <summary>Sends an update back. The approved version stays live.</summary>
    public async Task RejectUpdateAsync(Actor actor, int id, Guid revision, string? reason)
    {
        actor.RequireAdmin();
        var note = RequireReason(reason);
        await using var db = await contextFactory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var update = (await FindForUpdateReviewAsync(db, id, revision)).Update!;
        update.IsRejected = true;
        update.ReviewNote = note;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    /// <summary>Drops an update that hasn't been approved, including its file.</summary>
    public async Task DiscardUpdateAsync(Actor actor, int id)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var plugin = await FindEditableAsync(db, actor, id);
        if (plugin.Update is null)
        {
            throw new StoreException(ChangedMessage);
        }

        db.Updates.Remove(plugin.Update);
        plugin.Update = null;
        await db.SaveChangesAsync();
        var removed = await RemoveOldReleasesAsync(db, plugin, default);
        await transaction.CommitAsync();
        removed.ForEach(contentStore.Delete);
    }

    public static ListingDetails? ReadDetails(ListingUpdate update) =>
        update.Details is null ? null : JsonSerializer.Deserialize<ListingDetails>(update.Details);

    public Task RejectAsync(Actor actor, int id, string? reason)
    {
        actor.RequireAdmin();
        return ChangeStatusAsync(p => p.Id == id && p.Status == PluginStatus.InReview, PluginStatus.Rejected,
            RequireReason(reason));
    }

    /// <summary>Removes a listing from the store and stops sending it to instances.</summary>
    public Task SuspendAsync(Actor actor, int id, string? reason)
    {
        actor.RequireAdmin();
        return ChangeStatusAsync(p => p.Id == id && PluginStatuses.Delivered.Contains(p.Status),
            PluginStatus.Suspended, RequireReason(reason));
    }

    public Task ReinstateAsync(Actor actor, int id)
    {
        actor.RequireAdmin();
        return ChangeStatusAsync(p => p.Id == id && p.Status == PluginStatus.Suspended, PluginStatus.Published);
    }

    /// <summary>Authors can delete what was never approved; admins can also delete what they suspended.</summary>
    public async Task DeleteAsync(Actor actor, int id)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (await db.Licenses.AnyAsync(l => l.PluginId == id && l.Kind == LicenseKind.Subscribed && l.State != LicenseState.Ended))
        {
            throw new StoreException("People still have a paid subscription to this plugin. Its owner has to cancel those in Stripe first.");
        }

        var files = await db.Releases.Where(r => r.PluginId == id).Select(r => r.StoredName).ToListAsync();
        var deleted = await db.Plugins.Where(p => p.Id == id &&
                ((p.OwnerId == actor.AccountId || actor.IsAdmin) &&
                 (p.Status == PluginStatus.Draft || p.Status == PluginStatus.Rejected) ||
                 actor.IsAdmin && p.Status == PluginStatus.Suspended))
            .ExecuteDeleteAsync();
        if (deleted == 0)
        {
            throw new StoreException(ChangedMessage);
        }

        await transaction.CommitAsync();
        files.ForEach(contentStore.Delete);
    }

    private static bool NeedsApproval(Actor actor, Plugin plugin) =>
        !actor.IsAdmin && PluginStatuses.Delivered.Contains(plugin.Status);

    /// <summary>The listing's pending update, put (back) in front of the admins as a new revision.</summary>
    private ListingUpdate ProposeChange(Plugin plugin)
    {
        var update = plugin.Update ??= new ListingUpdate { PluginId = plugin.Id };
        update.Revision = Guid.NewGuid();
        update.IsRejected = false;
        update.ReviewNote = null;
        update.SubmittedAt = time.GetUtcNow().UtcDateTime;
        return update;
    }

    private static async Task<Plugin> FindForUpdateReviewAsync(StoreDbContext db, int id, Guid revision) =>
        await db.Plugins.Include(p => p.Update).ThenInclude(u => u!.Release).FirstOrDefaultAsync(p =>
            p.Id == id && PluginStatuses.Delivered.Contains(p.Status) &&
            p.Update!.Revision == revision && !p.Update.IsRejected)
        ?? throw new StoreException(ChangedMessage);

    private static Task MarkCurrentApprovedAsync(StoreDbContext db, int id) => db.Releases
        .Where(r => r.PluginId == id && r.Plugin.CurrentReleaseId == r.Id)
        .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsApproved, true));

    /// <summary>
    /// Keeps the current and proposed releases, plus enough approved ones to go back to. Everything else goes, so an
    /// author can't fill the disk with files nobody has accepted.
    /// </summary>
    private static async Task<List<string>> RemoveOldReleasesAsync(StoreDbContext db, Plugin plugin,
        CancellationToken token)
    {
        var releases = await db.Releases.Where(r => r.PluginId == plugin.Id).OrderByDescending(r => r.Id)
            .ToListAsync(token);
        var keep = releases.Where(r => r.IsApproved).Take(ReleasesKept).Select(r => (int?)r.Id)
            .Append(plugin.CurrentReleaseId).Append(plugin.Update?.ReleaseId).ToHashSet();
        var old = releases.Where(r => !keep.Contains(r.Id)).ToList();
        db.Releases.RemoveRange(old);
        await db.SaveChangesAsync(token);
        return old.Select(r => r.StoredName).ToList();
    }

    private static async Task<Plugin> FindEditableAsync(StoreDbContext db, Actor actor, int id)
    {
        var plugin = await db.Plugins.Include(p => p.Update).FirstOrDefaultAsync(p =>
                         p.Id == id && (actor.IsAdmin || p.OwnerId == actor.AccountId))
                     ?? throw new StoreException("That listing doesn't exist.");
        if (!actor.IsAdmin && !PluginStatuses.AuthorEditable.Contains(plugin.Status))
        {
            throw new StoreException(plugin.Status == PluginStatus.InReview
                ? "This listing is being reviewed. Withdraw it to make changes."
                : "An admin suspended this listing, so it can't be changed.");
        }

        return plugin;
    }

    private async Task ChangeStatusAsync(Expression<Func<Plugin, bool>> expected, PluginStatus status,
        string? note = null)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        await ChangeAsync(db, expected,
            s => s.SetProperty(p => p.Status, status).SetProperty(p => p.ReviewNote, note));
    }

    private static async Task ChangeAsync(StoreDbContext db, Expression<Func<Plugin, bool>> expected,
        Action<UpdateSettersBuilder<Plugin>> change)
    {
        if (await db.Plugins.Where(expected).ExecuteUpdateAsync(change) == 0)
        {
            throw new StoreException(ChangedMessage);
        }
    }

    private static void Apply(Actor actor, Plugin plugin, ListingDetails details)
    {
        plugin.Slug = details.Slug;
        plugin.Name = details.Name.Trim();
        plugin.Summary = details.Summary.Trim();
        plugin.Description = details.Description.Trim();
        plugin.Tags = details.Tags;
        plugin.HelpUrl = string.IsNullOrWhiteSpace(details.HelpUrl) ? null : details.HelpUrl.Trim();
        plugin.MinimumVersion = string.IsNullOrWhiteSpace(details.MinimumVersion) ? null : details.MinimumVersion.Trim();
        var price = Price.Parse(details);
        plugin.PriceAmount = price?.Amount;
        plugin.Currency = price?.Currency;
        plugin.Billing = price?.Billing ?? default;
        if (actor.IsAdmin)
        {
            plugin.Author = details.Author.Trim();
        }
    }

    /// <summary>Paid plugins don't exist in a store without Stripe. One from before it was switched off can still be edited.</summary>
    private void RequirePayments(ListingDetails details, bool isPaid)
    {
        if (!payments.IsEnabled && !isPaid && Price.Parse(details) is not null)
        {
            throw new StoreException("Plugins in this store are free, so leave out the price.");
        }
    }

    private static async Task ValidateAsync(StoreDbContext db, ListingDetails details, int id)
    {
        if (Limit(details.Name, 60, "The name") is null || Limit(details.Summary, MaxSummaryLength, "The summary") is null)
        {
            throw new StoreException("Name and summary are required.");
        }

        Limit(details.Author, 60, "The author");
        Limit(details.Description, 8000, "The description");
        Limit(details.MinimumVersion, 40, "The IW4MAdmin version");
        Limit(details.HelpUrl, 500, "The help link");

        details.Slug = ToSlug(string.IsNullOrWhiteSpace(details.Slug) ? details.Name : details.Slug);
        if (details.Slug.Length is 0 or > 60)
        {
            throw new StoreException("Enter a web address with letters (a to z) or digits, up to 60 characters.");
        }

        var tags = details.Tags.Split(',').Select(ToSlug).Where(t => t.Length > 0).Distinct().ToList();
        if (tags.Count > MaxTags || tags.Any(t => t.Length > MaxTagLength))
        {
            throw new StoreException($"Use up to {MaxTags} tags of {MaxTagLength} characters each, separated by commas.");
        }

        details.Tags = string.Join(',', tags);
        details.Price = Price.Parse(details)?.Number ?? "";

        if (!string.IsNullOrWhiteSpace(details.HelpUrl) &&
            !(Uri.TryCreate(details.HelpUrl.Trim(), UriKind.Absolute, out var url) && url.Scheme is ("https" or "http")))
        {
            throw new StoreException("The help link must be a full http:// or https:// address.");
        }

        if (await db.Plugins.AnyAsync(p => p.Slug == details.Slug && p.Id != id))
        {
            throw new StoreException("Another plugin already uses that web address.");
        }
    }

    private static string RequireReason(string? reason) =>
        Limit(reason, 1000, "The reason") ?? throw new StoreException("Give a reason. The author will see it.");

    private static string? Limit(string? value, int length, string name) =>
        string.IsNullOrWhiteSpace(value) ? null
        : value.Trim().Length <= length ? value.Trim()
        : throw new StoreException($"{name} can't be longer than {length} characters.");

    /// <summary>Turns whatever was typed into a web address: "Zoë's Cool_Plugin!" becomes "zoes-cool-plugin".</summary>
    private static string ToSlug(string text) => NotInSlug().Replace(PluginSearch.Simplify(text), "-").Trim('-');

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotInSlug();
}
