using System.Buffers.Text;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace IW4MAdmin.Store.Services;

/// <summary>
/// Answers plugin_subscriptions requests for a few fixed subscription IDs with a build from a folder that another
/// pipeline uploads to: {version}/{platform}/{file}, or {file} when the request names no version or platform.
/// The programs asking are already deployed, so the answers have to stay what the first store sent.
/// </summary>
public partial class BuildDeliveryService(IOptions<StoreOptions> options, ILogger<BuildDeliveryService> logger)
{
    /// <summary>Comes before the file in the encrypted content. The programs expect it.</summary>
    private static readonly byte[] Marker = "Server.B2022Main"u8.ToArray();

    private readonly string[] _ids = options.Value.BuildIds.Split(',',
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public bool Handles(string subscriptionId) => _ids.Contains(subscriptionId);

    public async Task WriteAsync(HttpContext http, string subscriptionId, string instanceId)
    {
        string? version = http.Request.Query["version"].FirstOrDefault(), platform = http.Request.Query["platform"].FirstOrDefault();
        string[] folders = [""];
        if (!string.IsNullOrEmpty(version) && !string.IsNullOrEmpty(platform))
        {
            foreach (var (name, value) in new[] { ("version", version), ("platform", platform) })
            {
                if (!FolderName().IsMatch(value))
                {
                    await WriteErrorAsync(http, StatusCodes.Status400BadRequest, $"invalid {name} parameter");
                    return;
                }
            }

            folders = [Path.Combine(version, platform), Path.Combine(PadDate(version), platform)];
        }

        foreach (var folder in folders)
        {
            byte[] payload;
            try
            {
                await using var file = File.OpenRead(Path.Combine(options.Value.BuildsPath, folder, options.Value.BuildFile));
                using var encryptor = new ContentEncryptor(subscriptionId, instanceId);
                payload = await encryptor.EncryptAsync(file, http.RequestAborted, Marker);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Could not read the build in \"{Folder}\": {Reason}", folder, ex.Message);
                continue;
            }

            // a bare JSON string, unlike the array for plugins; written by hand because the serializer would escape every +
            var json = new byte[Base64.GetMaxEncodedToUtf8Length(payload.Length) + 2];
            Base64.EncodeToUtf8(payload, json.AsSpan(1), out _, out var written);
            json[0] = json[written + 1] = (byte)'"';
            http.Response.ContentType = "application/json";
            http.Response.ContentLength = written + 2;
            await http.Response.Body.WriteAsync(json.AsMemory(0, written + 2), http.RequestAborted);
            return;
        }

        await WriteErrorAsync(http, StatusCodes.Status404NotFound, "requested plugin not found");
    }

    private static Task WriteErrorAsync(HttpContext http, int status, string message)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(new { content = message });
    }

    /// <summary>The folders have two-digit months and days, but a .NET version doesn't: 2026.3.7.1 is in 2026.03.07.1.</summary>
    private static string PadDate(string version)
    {
        var parts = version.Split('.');
        for (var i = 1; i <= 2 && parts.Length > 2; i++)
        {
            parts[i] = parts[i].PadLeft(2, '0');
        }

        return string.Join('.', parts);
    }

    /// <summary>One folder name that can't lead out of the builds folder.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)*\z")]
    private static partial Regex FolderName();
}
