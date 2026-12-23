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

    /// <summary>
    /// Subscription IDs, separated by commas, that are sent a build from <see cref="BuildsPath"/> instead of an account's
    /// plugins. Knowing one is all it takes to download it, so don't write them down in the repository.
    /// </summary>
    public string BuildIds { get; set; } = "";
    public string BuildsPath { get; set; } = "/builds";
    public string BuildFile { get; set; } = "";
}
