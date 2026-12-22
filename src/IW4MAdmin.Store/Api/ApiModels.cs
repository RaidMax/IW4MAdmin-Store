using System.Text.Json;
using System.Text.Json.Serialization;
using IW4MAdmin.Store.Data;
using IW4MAdmin.Store.Services;

namespace IW4MAdmin.Store.Api;

public record ApiError(string Error);

/// <summary>The text of a listing. What's left out stays as it is; an empty string clears it.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public record ListingInput(string? Name = null, string? Slug = null, string? Summary = null, string? Description = null,
    string[]? Tags = null, string? HelpUrl = null, string? MinimumVersion = null)
{
    public ListingDetails ApplyTo(ListingDetails details)
    {
        details.Name = Name ?? details.Name;
        details.Slug = Slug ?? details.Slug;
        details.Summary = Summary ?? details.Summary;
        details.Description = Description ?? details.Description;
        details.Tags = Tags is null ? details.Tags : string.Join(',', Tags);
        details.HelpUrl = HelpUrl ?? details.HelpUrl;
        details.MinimumVersion = MinimumVersion ?? details.MinimumVersion;
        return details;
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public record CurrentReleaseInput([property: JsonRequired] int Id);

public class StatusConverter() : JsonStringEnumConverter<PluginStatus>(JsonNamingPolicy.CamelCase);

public record ApiListingSummary(string Slug, string Name, [property: JsonConverter(typeof(StatusConverter))] PluginStatus Status,
    string? Version, int Subscribers, bool HasUpdateInReview);

public record ApiRelease(int Id, string Version, string FileName, long Size, string Sha256, string Notes, DateTime UploadedAt,
    bool IsApproved, bool IsCurrent)
{
    public static ApiRelease From(PluginRelease release, Plugin plugin) => new(release.Id, release.Version, release.FileName,
        release.Size, release.Sha256, release.Notes, release.UploadedAt, release.IsApproved, release.Id == plugin.CurrentReleaseId);
}

/// <summary>Changes to an approved listing that an admin hasn't accepted. Parts that wouldn't change are null.</summary>
public record ApiPendingUpdate(bool IsRejected, string? ReviewNote, DateTime SubmittedAt, int? ReleaseId, ApiText? Text);

public record ApiText(string Name, string Summary, string Description, string[] Tags, string? HelpUrl, string? MinimumVersion);

public record ApiListing(string Slug, string Name, string Summary, string Description, string[] Tags, string? HelpUrl,
    string? MinimumVersion, [property: JsonConverter(typeof(StatusConverter))] PluginStatus Status, string? ReviewNote,
    string? Url, int Subscribers, ApiPendingUpdate? PendingUpdate, IEnumerable<ApiRelease> Releases)
{
    public static string NameOf(PluginStatus status) => JsonNamingPolicy.CamelCase.ConvertName(status.ToString());

    public static ApiListing From(Plugin plugin, int subscribers, string url) => new(plugin.Slug, plugin.Name, plugin.Summary,
        plugin.Description, Split(plugin.Tags), plugin.HelpUrl, plugin.MinimumVersion, plugin.Status, plugin.ReviewNote,
        plugin.Status == PluginStatus.Published ? url : null, subscribers,
        plugin.Update is { } update
            ? new ApiPendingUpdate(update.IsRejected, update.ReviewNote, update.SubmittedAt, update.ReleaseId,
                ListingService.ReadDetails(update) is { } text
                    ? new ApiText(text.Name, text.Summary, text.Description, Split(text.Tags), text.HelpUrl, text.MinimumVersion)
                    : null)
            : null,
        plugin.Releases.Select(r => ApiRelease.From(r, plugin)));

    private static string[] Split(string tags) => tags.Split(',', StringSplitOptions.RemoveEmptyEntries);
}
