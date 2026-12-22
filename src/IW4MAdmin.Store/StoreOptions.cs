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
}
