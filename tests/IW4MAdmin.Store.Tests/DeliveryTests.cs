using System.IO.Compression;
using System.Net;
using System.Text;
using IW4MAdmin.Store.Data;
using IW4MAdmin.Store.Services;

namespace IW4MAdmin.Store.Tests;

public class DeliveryTests(StoreFixture store) : IClassFixture<StoreFixture>
{
    private static readonly byte[] Dll = File.ReadAllBytes(typeof(DeliveryTests).Assembly.Location);
    private static readonly byte[] Script = "const init = () => 'grüße';"u8.ToArray();

    private static string NewId() => Guid.NewGuid().ToString();
    private static string NewEmail() => $"{Guid.NewGuid():N}@example.com";

    public static byte[] Bundle(string manifest = """{"id":"Test","version":"2.5","entryAssembly":"lib/Test.dll"}""")
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open())) writer.Write(manifest);
            using (var lib = zip.CreateEntry("lib/Test.dll").Open()) lib.Write(Dll);
        }

        return buffer.ToArray();
    }

    [Fact]
    public async Task Existing_config_with_an_email_receives_every_content_type()
    {
        var email = NewEmail();
        var account = await store.SignInAsync(email);
        var bundle = Bundle();
        foreach (var (name, bytes) in new[] { ("a.dll", Dll), ("b.js", Script), ("c.zip", bundle) })
        {
            await store.Catalog.SubscribeAsync(account.Id, await store.AddPluginAsync(name, bytes));
        }

        var received = await store.Instance(NewId(), email).StartAsync();

        Assert.Equal([PluginType.Binary, PluginType.Script, PluginType.Bundle], received.Select(r => r.Type));
        Assert.Equal(Dll, received[0].Bytes);
        Assert.Equal(Script, received[1].Bytes);
        Assert.Equal(bundle, received[2].Bytes);
    }

    [Theory]
    [InlineData("Me.Admin+cod@Example.com")] // Master's redirect turns the + into a space
    [InlineData("MIXED.Case@Example.COM")]
    [InlineData(" padded@example.com ")]
    public async Task Email_is_matched_loosely_but_encrypted_exactly_as_configured(string configured)
    {
        var account = await store.SignInAsync(configured.Trim().ToLowerInvariant());
        await store.Catalog.SubscribeAsync(account.Id, await store.AddPluginAsync("a.js", Script));

        var received = Assert.Single(await store.Instance(NewId(), configured).StartAsync());

        Assert.Equal(Script, received.Bytes);
    }

    [Fact]
    public async Task Store_key_works_without_any_email_until_it_is_replaced()
    {
        var account = await store.SignInAsync(null);
        await store.Catalog.SubscribeAsync(account.Id, await store.AddPluginAsync("a.js", Script));
        var key = (await store.Accounts.CreateStoreKeyAsync(account.Id, null))!;
        var id = NewId();

        Assert.Equal(Script, Assert.Single(await store.Instance(id, key).StartAsync()).Bytes);
        var instance = Assert.Single((await store.Accounts.GetAsync(account.Id))!.Instances);
        Assert.Equal((id, true, 1), (instance.InstanceId, instance.UsedStoreKey, instance.LastPluginCount));

        Assert.Null(await store.Accounts.CreateStoreKeyAsync(account.Id, null)); // the same form sent twice
        Assert.Single(await store.Instance(id, key).StartAsync());
        await store.Accounts.CreateStoreKeyAsync(account.Id, key[^4..]);
        Assert.Empty(await store.Instance(id, key).StartAsync());
    }

    [Fact]
    public async Task Email_stops_working_when_the_owner_turns_it_off()
    {
        var email = NewEmail();
        var account = await store.SignInAsync(email);
        await store.Catalog.SubscribeAsync(account.Id, await store.AddPluginAsync("a.js", Script));
        await store.Accounts.SetEmailMatchingAsync(account.Id, false);

        Assert.Empty(await store.Instance(NewId(), email).StartAsync());
    }

    [Theory]
    [InlineData("nobody@example.com")]
    [InlineData("IW4M-00000000-00000000-00000000-00000000")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Unknown_or_missing_subscription_gets_an_empty_list(string? subscriptionId) =>
        Assert.Empty(await store.Instance(NewId(), subscriptionId).StartAsync());

    [Fact]
    public async Task Missing_parameters_are_a_bad_request()
    {
        var response = await store.CreateClient().GetAsync("/plugin_subscriptions?instance_id=x");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("are required", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Response_has_the_field_names_old_clients_expect()
    {
        var email = NewEmail();
        var account = await store.SignInAsync(email);
        await store.Catalog.SubscribeAsync(account.Id, await store.AddPluginAsync("a.zip", Bundle()));

        var json = await store.CreateClient().GetStringAsync($"/plugin_subscriptions?instance_id=x&subscription_id={email}");

        Assert.Matches("""^\[\{"content":"[A-Za-z0-9+/=]+","type":3,"name":"a\.zip"\}\]$""", json);
    }

    [Fact]
    public async Task Large_content_survives_being_streamed()
    {
        var email = NewEmail();
        var account = await store.SignInAsync(email);
        var large = new byte[20_000_003];
        new Random(1).NextBytes(large);
        await store.Catalog.SubscribeAsync(account.Id, await store.AddPluginAsync("a.js", large));

        var received = Assert.Single(await store.Instance(NewId(), email).StartAsync()).Bytes;
        Assert.True(large.AsSpan().SequenceEqual(received));
    }

    [Fact]
    public async Task Status_and_current_release_decide_what_is_sent()
    {
        var email = NewEmail();
        var account = await store.SignInAsync(email);
        var admin = await store.NewActorAsync(isAdmin: true);
        var pluginId = await store.AddPluginAsync("a.js", "one"u8.ToArray());
        await store.Catalog.SubscribeAsync(account.Id, pluginId);
        var first = (await store.Listings.GetAsync(admin, pluginId))!.CurrentReleaseId!.Value;
        async Task<string[]> Received() => (await store.Instance(NewId(), email).StartAsync())
            .Select(r => Encoding.UTF8.GetString(r.Bytes)).ToArray();

        await store.UploadAsync(admin, pluginId, "two"u8.ToArray());
        Assert.Equal(["two"], await Received());

        await store.Listings.SetCurrentReleaseAsync(admin, pluginId, first);
        Assert.Equal(["one"], await Received());

        await store.Listings.SetListedAsync(admin, pluginId, false);
        Assert.Equal(["one"], await Received());
        Assert.DoesNotContain(await store.Catalog.ListAsync(null), p => p.Id == pluginId);
        await Assert.ThrowsAsync<StoreException>(() => store.Catalog.SubscribeAsync(Guid.NewGuid(), pluginId));

        await store.Listings.SuspendAsync(admin, pluginId, "Abusive");
        Assert.Empty(await Received());

        await store.Listings.ReinstateAsync(admin, pluginId);
        Assert.Equal(["one"], await Received());
        await store.Catalog.UnsubscribeAsync(account.Id, pluginId);
        Assert.Empty(await Received());
    }

    [Fact]
    public void Uploads_an_instance_could_not_load_are_refused()
    {
        static InspectedRelease Inspect(string name, byte[] content) =>
            ReleaseInspector.Inspect(name, new MemoryStream(content));

        Assert.Equal("2.5", Inspect("a.zip", Bundle()).Version);
        Assert.Throws<StoreException>(() => Inspect("a.dll", Script));
        Assert.Throws<StoreException>(() => Inspect("a.zip", Script));
        Assert.Throws<StoreException>(() => Inspect("a.zip", Bundle("{}")));
        Assert.Throws<StoreException>(() => Inspect("a.zip", Bundle("""{"id":"Test","entryAssembly":"lib/Other.dll"}""")));
        Assert.Throws<StoreException>(() => Inspect("a.zip", Bundle($$"""{"id":"{{new string('x', 70_000)}}"}""")));
        Assert.Throws<StoreException>(() => Inspect("a.exe", Dll));
        Assert.Throws<StoreException>(() => Inspect("a.js", []));

        var script = Inspect("a.cs", "public class P : IPluginV2 { public string Version => \"2.1\"; }"u8.ToArray());
        Assert.Equal((PluginContentType.CSharpScript, "2.1"), (script.Type, script.Version));
        Assert.Null(Inspect("a.cs", "class Parser;"u8.ToArray()).Version);
        Assert.Throws<StoreException>(() => Inspect("a.cs", Dll));
    }
}
