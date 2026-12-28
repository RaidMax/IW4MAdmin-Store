using System.ComponentModel.DataAnnotations.Schema;

namespace IW4MAdmin.Store.Data;

/// <summary>A person (or community) that subscribes to plugins.</summary>
public class Account
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string DiscordId { get; set; }
    public required string DisplayName { get; set; }

    /// <summary>Normalized, and only ever set when Discord itself says it verified the address.</summary>
    public string? VerifiedEmail { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime LastSignInAt { get; set; }

    /// <summary>SHA-256 of the store key. The key itself is only ever shown once.</summary>
    public string? StoreKeyHash { get; set; }

    /// <summary>Last characters of the key, so the owner can tell which one a config holds.</summary>
    public string? StoreKeyHint { get; set; }

    /// <summary>
    /// SHA-256 of the key for the API. It's not the store key, because IW4MAdmin sends that one in addresses.
    /// </summary>
    public string? ApiKeyHash { get; set; }

    public string? ApiKeyHint { get; set; }
    public DateTime? ApiKeyCreatedAt { get; set; }

    /// <summary>Null when the owner chose a key that doesn't expire.</summary>
    public DateTime? ApiKeyExpiresAt { get; set; }

    /// <summary>To the minute. Null when the current key was never used.</summary>
    public DateTime? ApiKeyLastUsedAt { get; set; }

    /// <summary>Set by an admin. Their key stops working and they can't create another one.</summary>
    public bool IsApiBlocked { get; set; }

    /// <summary>
    /// Whether an instance may identify itself with this account's verified email. This is what keeps
    /// configs written in the ChargeBee days working, but an email isn't secret, so the owner can turn it off.
    /// </summary>
    public bool AllowEmailMatching { get; set; } = true;

    /// <summary>Their own account at Stripe, created when they start selling. Buyers pay into it directly.</summary>
    public string? StripeAccountId { get; set; }

    /// <summary>Whether Stripe lets them take payments, as of the last time it told us.</summary>
    public bool CanSell { get; set; }

    /// <summary>Settings of the page at Stripe where their buyers cancel or change their card.</summary>
    public string? StripePortalId { get; set; }

    public List<Subscription> Subscriptions { get; set; } = [];
    public List<Instance> Instances { get; set; } = [];
}

public enum PluginStatus
{
    /// <summary>Being prepared by its author.</summary>
    Draft,
    Published,

    /// <summary>Taken off the list by its author, but still delivered to people who already subscribed.</summary>
    Unlisted,

    /// <summary>Waiting for an admin. The author can't change it until it's decided or withdrawn.</summary>
    InReview,

    /// <summary>Sent back by an admin; the author can fix it and submit again.</summary>
    Rejected,

    /// <summary>Taken down by an admin. Not listed, not delivered and locked for its author.</summary>
    Suspended
}

public static class PluginStatuses
{
    /// <summary>The only states in which instances receive the plugin.</summary>
    public static readonly PluginStatus[] Delivered = [PluginStatus.Published, PluginStatus.Unlisted];

    /// <summary>The states in which the author may change the listing.</summary>
    public static readonly PluginStatus[] AuthorEditable =
        [PluginStatus.Draft, PluginStatus.Rejected, PluginStatus.Published, PluginStatus.Unlisted];
}

public class Plugin
{
    public int Id { get; set; }
    public Guid OwnerId { get; set; }
    public Account Owner { get; set; } = null!;
    public required string Slug { get; set; }
    public required string Name { get; set; }

    /// <summary>The owner's name when the listing was created. Only admins can change it, so nobody can pose as someone else.</summary>
    /// <summary>Only set to credit someone else. When empty, the owner's Discord name is shown.</summary>
    public required string Author { get; set; }

    public required string Summary { get; set; }
    public string Description { get; set; } = "";

    /// <summary>Lowercase words such as "stats", separated by commas without spaces. Empty when there are none.</summary>
    public string Tags { get; set; } = "";

    public string? HelpUrl { get; set; }
    public string? MinimumVersion { get; set; }

    /// <summary>In pence or cents. Null when the plugin is free.</summary>
    public int? PriceAmount { get; set; }

    public string? Currency { get; set; }
    public BillingPeriod Billing { get; set; }

    [NotMapped]
    public Price? Price => PriceAmount is { } amount ? new Price(amount, Currency!, Billing) : null;

    public PluginStatus Status { get; set; }

    /// <summary>What an admin told the author when rejecting or suspending the listing.</summary>
    public string? ReviewNote { get; set; }

    public DateTime CreatedAt { get; set; }

    public int? CurrentReleaseId { get; set; }
    public PluginRelease? CurrentRelease { get; set; }
    public List<PluginRelease> Releases { get; set; } = [];

    /// <summary>Changes to an approved listing that an admin hasn't accepted yet. The live listing is untouched.</summary>
    public ListingUpdate? Update { get; set; }

    public List<Subscription> Subscriptions { get; set; } = [];
    public List<License> Licenses { get; set; } = [];
}

public class ListingUpdate
{
    public int PluginId { get; set; }
    public Plugin Plugin { get; set; } = null!;

    /// <summary>Changes with every edit, so an admin can only approve exactly what they looked at.</summary>
    public Guid Revision { get; set; }

    public int? ReleaseId { get; set; }
    public PluginRelease? Release { get; set; }

    /// <summary>The proposed text as JSON, or null when only the file changes.</summary>
    public string? Details { get; set; }

    public bool IsRejected { get; set; }
    public string? ReviewNote { get; set; }
    public DateTime SubmittedAt { get; set; }
}

public class PluginRelease
{
    public int Id { get; set; }
    public int PluginId { get; set; }
    public Plugin Plugin { get; set; } = null!;
    public required string Version { get; set; }
    public string Notes { get; set; } = "";
    public required string FileName { get; set; }

    /// <summary>Name of the file in the content directory.</summary>
    public required string StoredName { get; set; }

    public PluginContentType ContentType { get; set; }

    /// <summary>Whether an admin accepted this file. Authors can only go back to releases that were.</summary>
    public bool IsApproved { get; set; }

    public long Size { get; set; }
    public required string Sha256 { get; set; }
    public DateTime UploadedAt { get; set; }
}

/// <summary>
/// Wire values of the <c>type</c> field. They mirror the ordinals of IW4MAdmin's PluginType enum, which is
/// compiled into every deployed instance, so they can never be renumbered.
/// </summary>
public enum PluginContentType
{
    Binary = 0,
    Script = 1,

    /// <summary>
    /// Only sent to instances that say they can load it (see PluginDeliveryService). Older ones ignore it, so these
    /// are also offered as a download for the Plugins folder.
    /// </summary>
    CSharpScript = 2,
    Bundle = 3
}

/// <summary>
/// That an account wants a plugin on its servers. It says nothing about paying: for a paid plugin the account also needs
/// a <see cref="License"/>.
/// </summary>
public class Subscription
{
    public Guid AccountId { get; set; }
    public Account Account { get; set; } = null!;
    public int PluginId { get; set; }
    public Plugin Plugin { get; set; } = null!;
    public DateTime SubscribedAt { get; set; }
}

public enum LicenseKind
{
    /// <summary>Given by the plugin's owner. Lasts until they take it back.</summary>
    Granted,

    /// <summary>Paid for once.</summary>
    Purchased,

    /// <summary>Paid for every month or year.</summary>
    Subscribed
}

public enum LicenseState
{
    /// <summary>The buyer was sent to Stripe and hasn't paid yet.</summary>
    Pending,
    Active,

    /// <summary>Taken back, refunded, cancelled or never paid for.</summary>
    Ended
}

/// <summary>Someone's right to use a paid plugin. An account can have several for one plugin; one active one is enough.</summary>
public class License
{
    public int Id { get; set; }
    public int PluginId { get; set; }
    public Plugin Plugin { get; set; } = null!;
    public Guid AccountId { get; set; }
    public Account Account { get; set; } = null!;
    public LicenseKind Kind { get; set; }
    public LicenseState State { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>The seller's account, where all of the objects below are.</summary>
    public string? StripeAccountId { get; set; }

    public string? CheckoutSessionId { get; set; }
    public string? PaymentIntentId { get; set; }
    public string? StripeSubscriptionId { get; set; }
    public string? CustomerId { get; set; }

    /// <summary>When the next payment is due, or when it ends if <see cref="IsCancelled"/>.</summary>
    public DateTime? PeriodEndsAt { get; set; }

    public bool IsCancelled { get; set; }

    /// <summary>The last payment failed. Stripe tries again for a while before it ends the subscription.</summary>
    public bool IsPastDue { get; set; }

    /// <summary>Whether payments are paused because an admin suspended the plugin.</summary>
    public bool IsPaused { get; set; }
}

/// <summary>An IW4MAdmin installation that has fetched plugins for an account.</summary>
public class Instance
{
    public int Id { get; set; }
    public Guid AccountId { get; set; }
    public Account Account { get; set; } = null!;
    public required string InstanceId { get; set; }
    public bool UsedStoreKey { get; set; }
    public int LastPluginCount { get; set; }

    /// <summary>Whether it's new enough to load .cs plugins from the store.</summary>
    public bool LoadsScripts { get; set; }

    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }
}
