using System.Buffers;
using System.Buffers.Text;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using IW4MAdmin.Store.Data;
using Microsoft.EntityFrameworkCore;

namespace IW4MAdmin.Store.Services;

/// <summary>Answers the plugin_subscriptions request every IW4MAdmin instance makes when it starts.</summary>
public class PluginDeliveryService(
    IDbContextFactory<StoreDbContext> contextFactory,
    ContentStore contentStore,
    TimeProvider time,
    ILogger<PluginDeliveryService> logger)
{
    /// <summary>
    /// Request header in which newer instances list what else they can load. Older ones don't send it. It's a header
    /// because Master's redirect drops query parameters it doesn't know, while headers go straight to the store.
    /// </summary>
    public const string CapabilitiesHeader = "X-Plugin-Capabilities";
    private const string ScriptCapability = "CSharpScript";

    private const int MaxIdentifierLength = 320;
    private const int MaxInstancesPerAccount = 50;
    private const int Base64Block = 48 * 1024; // a multiple of 3, so blocks can be joined without padding

    /// <summary>
    /// Writes the JSON array the instance expects. It is written piece by piece rather than serialized: plugins can
    /// be 100 MB, and the instance gives up if the response hasn't started within 15 seconds.
    /// </summary>
    public async Task WriteContentAsync(string subscriptionId, string instanceId, string? capabilities, PipeWriter output,
        CancellationToken token)
    {
        output.Write("["u8);
        var loadsScripts = capabilities?.Split(',', StringSplitOptions.TrimEntries).Contains(ScriptCapability) is true;
        await WriteSubscribedAsync(subscriptionId, instanceId, loadsScripts, output, token);
        output.Write("]"u8);
        await output.FlushAsync(token);
    }

    private async Task WriteSubscribedAsync(string subscriptionId, string instanceId, bool loadsScripts,
        PipeWriter output, CancellationToken token)
    {
        // "None" is what Master's redirect sends when an instance has no SubscriptionId at all
        if (string.IsNullOrWhiteSpace(subscriptionId) || subscriptionId == "None" ||
            string.IsNullOrWhiteSpace(instanceId) ||
            subscriptionId.Length > MaxIdentifierLength || instanceId.Length > MaxIdentifierLength)
        {
            return;
        }

        subscriptionId = RestoreEmail(subscriptionId);

        await using var db = await contextFactory.CreateDbContextAsync(token);
        var usedStoreKey = StoreKey.LooksLikeKey(subscriptionId);
        var accountId = usedStoreKey
            ? await FindByStoreKeyAsync(db, subscriptionId, token)
            : await FindByEmailAsync(db, subscriptionId, token);

        if (accountId is null)
        {
            return;
        }

        // an email isn't secret, so it's not enough for something people pay for
        var releases = await db.Plugins.Where(LicenseService.CanUse(accountId))
            .Where(p => p.Subscriptions.Any(s => s.AccountId == accountId) && (usedStoreKey || p.PriceAmount == null) &&
                        PluginStatuses.Delivered.Contains(p.Status) && p.CurrentRelease != null &&
                        (loadsScripts || p.CurrentRelease.ContentType != PluginContentType.CSharpScript))
            .OrderBy(p => p.Id)
            .Select(p => p.CurrentRelease!)
            .AsNoTracking()
            .ToListAsync(token);

        var sent = 0;
        using (var encryptor = new ContentEncryptor(subscriptionId, instanceId))
        {
            foreach (var release in releases)
            {
                byte[] payload;
                try
                {
                    await using var file = contentStore.OpenRead(release.StoredName);
                    payload = await encryptor.EncryptAsync(file, token);
                }
                catch (IOException ex)
                {
                    // one unreadable file shouldn't cost the instance its other plugins
                    logger.LogError(ex, "Could not read content for release {ReleaseId}", release.Id);
                    continue;
                }

                output.Write(sent++ == 0 ? "{\"content\":\""u8 : ",{\"content\":\""u8);
                for (var offset = 0; offset < payload.Length; offset += Base64Block)
                {
                    var block = payload.AsMemory(offset, Math.Min(Base64Block, payload.Length - offset));
                    var destination = output.GetSpan(Base64.GetMaxEncodedToUtf8Length(block.Length));
                    Base64.EncodeToUtf8(block.Span, destination, out _, out var written);
                    output.Advance(written);
                    await output.FlushAsync(token);
                }

                output.Write(Encoding.UTF8.GetBytes(
                    $"\",\"type\":{(int)release.ContentType},\"name\":{JsonSerializer.Serialize(release.FileName)}}}"));
            }
        }

        try
        {
            await RecordInstanceAsync(db, accountId.Value, instanceId, usedStoreKey, loadsScripts, sent, token);
        }
        catch (DbUpdateException ex)
        {
            // purely informational for the owner; never fail a delivery over it
            logger.LogWarning(ex, "Could not record instance for account {AccountId}", accountId);
        }
    }

    /// <summary>
    /// Master's redirect copies the decoded value into the new URL, so the "+" of "me+cod@example.com" arrives as
    /// a space. Addresses can't contain spaces, so put it back: the instance encrypts with the original value.
    /// </summary>
    private static string RestoreEmail(string value)
    {
        if (!value.Contains('@'))
        {
            return value;
        }

        var start = value.Length - value.TrimStart().Length;
        var end = value.TrimEnd().Length;
        return value[..start] + value[start..end].Replace(' ', '+') + value[end..];
    }

    private static async Task<Guid?> FindByStoreKeyAsync(StoreDbContext db, string key, CancellationToken token)
    {
        var hash = StoreKey.Hash(key);
        return await db.Accounts.Where(a => a.StoreKeyHash == hash)
            .Select(a => (Guid?)a.Id).FirstOrDefaultAsync(token);
    }

    private static async Task<Guid?> FindByEmailAsync(StoreDbContext db, string email, CancellationToken token)
    {
        var normalized = AccountService.NormalizeEmail(email);

        // an address can change hands between Discord accounts; whoever proved it most recently owns it
        var match = await db.Accounts.Where(a => a.VerifiedEmail == normalized)
            .OrderByDescending(a => a.LastSignInAt)
            .Select(a => new { a.Id, a.AllowEmailMatching })
            .FirstOrDefaultAsync(token);

        return match is { AllowEmailMatching: true } ? match.Id : null;
    }

    private async Task RecordInstanceAsync(StoreDbContext db, Guid accountId, string instanceId, bool usedStoreKey,
        bool loadsScripts, int pluginCount, CancellationToken token)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var instances = await db.Instances.Where(i => i.AccountId == accountId)
            .OrderBy(i => i.LastSeenAt).ToListAsync(token);
        var instance = instances.FirstOrDefault(i => i.InstanceId == instanceId);

        if (instance is null)
        {
            if (instances.Count >= MaxInstancesPerAccount)
            {
                db.Instances.Remove(instances[0]);
            }

            instance = new Instance { AccountId = accountId, InstanceId = instanceId, FirstSeenAt = now };
            db.Instances.Add(instance);
        }

        instance.LastSeenAt = now;
        instance.UsedStoreKey = usedStoreKey;
        instance.LoadsScripts = loadsScripts;
        instance.LastPluginCount = pluginCount;
        await db.SaveChangesAsync(token);
    }
}
