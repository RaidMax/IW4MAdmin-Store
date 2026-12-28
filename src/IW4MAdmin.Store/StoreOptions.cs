namespace IW4MAdmin.Store;

public class StoreOptions
{
    public const string Section = "Store";

    /// <summary>Holds the database, uploaded plugins and cookie encryption keys. Back this up.</summary>
    public string DataPath { get; set; } = "App_Data";

    /// <summary>Discord user IDs, separated by commas, of the people who approve and moderate listings.</summary>
    public string Admins { get; set; } = "";

    public string? DiscordClientId { get; set; }
    public string? DiscordClientSecret { get; set; }

    /// <summary>Key of the store's Stripe account, which needs Connect. Without it nothing can be bought.</summary>
    public string? StripeSecretKey { get; set; }

    /// <summary>Signing secret of the webhook that sends the events of connected accounts to /stripe/webhook.</summary>
    public string? StripeWebhookSecret { get; set; }

    /// <summary>The store's share of every sale, from 0 to 100 with up to two decimals. Changes only apply to new sales.</summary>
    public decimal StoreFeePercent { get; set; }
}
