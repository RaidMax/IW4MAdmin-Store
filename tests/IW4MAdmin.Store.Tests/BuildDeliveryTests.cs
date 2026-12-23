using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;

namespace IW4MAdmin.Store.Tests;

public class BuildStoreFixture : StoreFixture
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "iw4madmin-store-tests", Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        Write("secret.dll", "outside");
        Write("builds/tool.dll", "default");
        Write("builds/2026.03.07.1/win-x64/tool.dll", "windows");
        Write("builds/2026.03.07.1/linux-x64/tool.dll", "linux");
        Write("builds/2026.3.7.2/win-x64/tool.dll", "exact");
        Write("builds/2026.03.07.2/win-x64/tool.dll", "padded");
        builder.UseSetting("Store:BuildIds", "tool, tool-v2").UseSetting("Store:BuildFile", "tool.dll")
            .UseSetting("Store:BuildsPath", Path.Combine(_root, "builds"));
    }

    private void Write(string path, string content)
    {
        path = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }
}

public class BuildDeliveryTests(BuildStoreFixture store) : IClassFixture<BuildStoreFixture>
{
    private Task<HttpResponseMessage> GetAsync(string id, string query) =>
        store.CreateClient().GetAsync($"/plugin_subscriptions?subscription_id={id}&instance_id=PC:me{query}");

    [Theory]
    [InlineData("tool", "&version=2026.03.07.1&platform=win-x64", "windows")]
    [InlineData("tool-v2", "&version=2026.03.07.1&platform=linux-x64", "linux")]
    [InlineData("tool", "&version=2026.3.7.1&platform=win-x64", "windows")] // .NET drops the zeros
    [InlineData("tool", "&version=2026.3.7.2&platform=win-x64", "exact")]
    [InlineData("tool", "", "default")]
    [InlineData("tool", "&version=2026.03.07.1", "default")]
    [InlineData("tool", "&version=&platform=win-x64", "default")]
    public async Task Sends_the_build_as_the_first_store_did(string id, string query, string expected)
    {
        var response = await GetAsync(id, query);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.ToString());
        Assert.DoesNotContain('\\', body);
        var decrypted = new LegacyClient(null!, "PC:me", id).Decrypt(JsonSerializer.Deserialize<string>(body)!);
        Assert.Equal("Server.B2022Main" + expected, Encoding.UTF8.GetString(decrypted));
    }

    [Theory]
    [InlineData("&version=..&platform=builds", HttpStatusCode.BadRequest)]
    [InlineData("&version=2026.03.07.1&platform=..", HttpStatusCode.BadRequest)]
    [InlineData("&version=2026.03.07.1&platform=../..", HttpStatusCode.BadRequest)]
    [InlineData("&version=2026.03.07.1&platform=..%5C..", HttpStatusCode.BadRequest)]
    [InlineData("&version=%2Fetc&platform=win-x64", HttpStatusCode.BadRequest)]
    [InlineData("&version=C%3A&platform=win-x64", HttpStatusCode.BadRequest)]
    [InlineData("&version=2026.03.07.1%0A&platform=win-x64", HttpStatusCode.BadRequest)]
    [InlineData("&version=2025.01.01.1&platform=win-x64", HttpStatusCode.NotFound)]
    [InlineData("&version=2026.03.07.1&platform=osx", HttpStatusCode.NotFound)]
    public async Task Refuses_other_paths(string query, HttpStatusCode expected)
    {
        var response = await GetAsync("tool", query);
        Assert.Equal(expected, response.StatusCode);
        Assert.StartsWith("""{"content":""", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("TOOL")]
    [InlineData("tool,")]
    [InlineData("other")]
    public async Task Other_ids_are_ordinary_subscriptions(string id) => Assert.Equal("[]",
        await (await GetAsync(id, "&version=2026.03.07.1&platform=win-x64")).Content.ReadAsStringAsync());
}
