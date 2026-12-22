using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using IW4MAdmin.Store.Data;

namespace IW4MAdmin.Store.Services;

public record InspectedRelease(PluginContentType Type, string? Version);

/// <summary>
/// Checks an upload is something an instance can load. Older instances load all remote DLLs in a single try block,
/// so one bad file would take down every store plugin a subscriber has. This is not a malware check.
/// </summary>
public static partial class ReleaseInspector
{
    private const int MaxManifestBytes = 64 * 1024;
    private const int MaxScriptBytes = 5 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private record Manifest(string? Id, string? Version, string? EntryAssembly);

    public static PluginContentType RequireSupportedType(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".dll" => PluginContentType.Binary,
            ".js" => PluginContentType.Script,
            ".zip" => PluginContentType.Bundle,
            ".cs" => PluginContentType.CSharpScript,
            _ => throw new StoreException("Upload a .dll, .js, .cs or .zip bundle. IW4MAdmin can't load other file types.")
        };

    public static InspectedRelease Inspect(string fileName, Stream content)
    {
        var type = RequireSupportedType(fileName);
        if (content.Length == 0)
        {
            throw new StoreException("That file is empty.");
        }

        return new InspectedRelease(type, type switch
        {
            PluginContentType.Binary => ReadAssemblyVersion(content, fileName),
            PluginContentType.Bundle => ReadBundleVersion(content),
            PluginContentType.CSharpScript => ReadScriptVersion(content),
            _ => null
        });
    }

    /// <summary>
    /// Finds <c>public string Version => "2.1";</c>. Parsers and components don't have one, so their author types it in.
    /// </summary>
    private static string? ReadScriptVersion(Stream content)
    {
        var source = new StreamReader(Copy(content, MaxScriptBytes, "The script")).ReadToEnd();
        if (source.Contains('\0'))
        {
            throw new StoreException("That .cs file isn't a text file.");
        }

        var match = ScriptVersion().Match(source);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string ReadAssemblyVersion(Stream content, string name)
    {
        try
        {
            using var reader = new PEReader(content);
            return reader.GetMetadataReader().GetAssemblyDefinition().Version.ToString();
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException)
        {
            throw new StoreException($"{Path.GetFileName(name)} is not a .NET assembly.");
        }
    }

    private static string? ReadBundleVersion(Stream content)
    {
        try
        {
            using var archive = new ZipArchive(content, ZipArchiveMode.Read);
            var entry = archive.GetEntry("manifest.json")
                        ?? throw new StoreException("The bundle has no manifest.json at its root.");
            using var manifestJson = Extract(entry, MaxManifestBytes);
            var manifest = JsonSerializer.Deserialize<Manifest>(manifestJson, JsonOptions);

            if (string.IsNullOrWhiteSpace(manifest?.Id) || string.IsNullOrWhiteSpace(manifest.EntryAssembly))
            {
                throw new StoreException("The bundle's manifest.json needs an id and an entryAssembly.");
            }

            var entryPath = manifest.EntryAssembly.Replace('\\', '/').TrimStart('/');
            var assembly = archive.Entries.FirstOrDefault(e =>
                               string.Equals(e.FullName.Replace('\\', '/'), entryPath, StringComparison.OrdinalIgnoreCase))
                           ?? throw new StoreException($"The bundle doesn't contain its entry assembly, {entryPath}.");

            ReadAssemblyVersion(Extract(assembly, ContentStore.MaxBytes), entryPath);
            return manifest.Version;
        }
        catch (InvalidDataException)
        {
            throw new StoreException("That .zip file is damaged or isn't a zip archive.");
        }
        catch (JsonException)
        {
            throw new StoreException("The bundle's manifest.json isn't valid JSON.");
        }
    }

    /// <summary>Unpacks one entry, counting the real bytes: the size a zip claims can't be trusted.</summary>
    private static MemoryStream Extract(ZipArchiveEntry entry, long maxBytes)
    {
        using var source = entry.Open();
        return Copy(source, maxBytes, entry.FullName);
    }

    private static MemoryStream Copy(Stream source, long maxBytes, string name)
    {
        var result = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            if (result.Length + read > maxBytes)
            {
                throw new StoreException($"{name} is too large.");
            }

            result.Write(buffer, 0, read);
        }

        result.Position = 0;
        return result;
    }

    [GeneratedRegex("""\bstring\s+Version\s*(?:=>|\{\s*get;\s*\}\s*=)\s*"([^"]{1,40})";""")]
    private static partial Regex ScriptVersion();
}
