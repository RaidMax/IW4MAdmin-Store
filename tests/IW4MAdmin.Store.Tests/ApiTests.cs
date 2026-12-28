using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using IW4MAdmin.Store.Auth;
using IW4MAdmin.Store.Data;
using IW4MAdmin.Store.Services;

namespace IW4MAdmin.Store.Tests;

public class ApiTests(ProductionFixture store) : IClassFixture<ProductionFixture>
{
    private const string Listings = "/api/v1/listings";
    private static readonly Actor Admin = new(default, true);

    private async Task<(HttpClient Client, Actor Actor)> SignInAsync(bool isAdmin = false)
    {
        var account = await store.SignInAsync(null, isAdmin ? "9" : null);
        var key = await store.Accounts.CreateApiKeyAsync(account.Id, account.ApiKeyHint, null);
        return (WithKey(key!), new Actor(account.Id, isAdmin));
    }

    private HttpClient WithKey(string key)
    {
        var client = store.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{response.StatusCode}: {body}");
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return JsonDocument.Parse(body).RootElement;
    }

    private static async Task AssertErrorAsync(string message, HttpResponseMessage response,
        HttpStatusCode expected = HttpStatusCode.BadRequest) =>
        Assert.Contains(message, (await ReadAsync(response, expected)).GetProperty("error").GetString());

    private static async Task<string> CreateAsync(HttpClient client)
    {
        var created = await client.PostAsJsonAsync(Listings,
            new { name = $"Api {Guid.NewGuid():N}", summary = "Summary", tags = new[] { "One Two", "three" } });
        var slug = (await ReadAsync(created, HttpStatusCode.Created)).GetProperty("slug").GetString()!;
        Assert.Equal($"{Listings}/{slug}", created.Headers.Location!.OriginalString);
        return slug;
    }

    private static Task<HttpResponseMessage> UploadAsync(HttpClient client, string slug, string content, string? version = "1.0",
        string file = "a.js")
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(content)), "file", file } };
        if (version is not null)
        {
            form.Add(new StringContent(version), "version");
        }

        form.Add(new StringContent("Notes"), "notes");
        return client.PostAsync($"{Listings}/{slug}/releases", form);
    }

    private static Task<HttpResponseMessage> DoAsync(HttpClient client, string slug, string action) =>
        client.PostAsync($"{Listings}/{slug}/{action}", null);

    private static string? Status(JsonElement listing) => listing.GetProperty("status").GetString();

    [Fact]
    public async Task Price_can_be_set_kept_and_cleared()
    {
        var (client, _) = await SignInAsync();
        var slug = await CreateAsync(client);
        async Task<JsonElement> PatchAsync(object change) =>
            (await ReadAsync(await client.PatchAsJsonAsync($"{Listings}/{slug}", change))).GetProperty("price");

        var price = await PatchAsync(new { price = "4.5", currency = "EUR", billing = "month" });
        Assert.Equal(("4.50", "EUR", "month"), (price.GetProperty("amount").GetString(), price.GetProperty("currency").GetString(),
            price.GetProperty("billing").GetString()));
        Assert.Equal("4.50", (await PatchAsync(new { summary = "Other" })).GetProperty("amount").GetString());
        Assert.Equal(JsonValueKind.Null, (await PatchAsync(new { price = "" })).ValueKind);
        await AssertErrorAsync("Enter a price", await client.PatchAsJsonAsync($"{Listings}/{slug}", new { price = "a lot" }));
        await AssertErrorAsync("isn't valid", await client.PatchAsJsonAsync($"{Listings}/{slug}", new { billing = "weekly" }));
    }

    [Fact]
    public async Task Listing_goes_from_new_to_updated()
    {
        var (client, actor) = await SignInAsync();
        var slug = await CreateAsync(client);
        await AssertErrorAsync("Upload a release first", await DoAsync(client, slug, "submit"));
        var listing = await ReadAsync(await UploadAsync(client, slug, "one"), HttpStatusCode.Created);
        var first = listing.GetProperty("releases")[0];
        Assert.Equal(("1.0", "a.js", "Notes", true), (first.GetProperty("version").GetString(), first.GetProperty("fileName").GetString(),
            first.GetProperty("notes").GetString(), first.GetProperty("isCurrent").GetBoolean()));
        Assert.Equal("inReview", Status(await ReadAsync(await DoAsync(client, slug, "submit"))));
        await AssertErrorAsync("being reviewed", await UploadAsync(client, slug, "x"));
        Assert.Equal("draft", Status(await ReadAsync(await DoAsync(client, slug, "withdraw"))));
        await ReadAsync(await DoAsync(client, slug, "submit"));

        var plugin = (await store.Listings.GetOwnAsync(actor, slug))!;
        await store.Listings.ApproveAsync(Admin, plugin.Id, plugin.CurrentReleaseId!.Value);

        // from here on both files and text wait for an admin, and collect in one update
        listing = await ReadAsync(await UploadAsync(client, slug, "two", "2.0"), HttpStatusCode.Created);
        Assert.Equal(first.GetProperty("id").GetInt32(), listing.GetProperty("releases").EnumerateArray()
            .Single(r => r.GetProperty("isCurrent").GetBoolean()).GetProperty("id").GetInt32());
        await ReadAsync(await client.PatchAsJsonAsync($"{Listings}/{slug}", new { summary = "Better" }));
        listing = await ReadAsync(await client.PatchAsJsonAsync($"{Listings}/{slug}", new { description = "Longer", slug = "ignored" }));
        Assert.Equal((slug, "Summary"), (listing.GetProperty("slug").GetString(), listing.GetProperty("summary").GetString()));
        var update = listing.GetProperty("pendingUpdate");
        Assert.Equal(("Better", "Longer"), (update.GetProperty("text").GetProperty("summary").GetString(),
            update.GetProperty("text").GetProperty("description").GetString()));

        plugin = (await store.Listings.GetOwnAsync(actor, slug))!;
        await store.Listings.ApproveUpdateAsync(Admin, plugin.Id, plugin.Update!.Revision);
        listing = await ReadAsync(await client.GetAsync($"{Listings}/{slug}"));
        Assert.Equal(("published", "Better", $"https://localhost/?plugin={slug}"), (Status(listing),
            listing.GetProperty("summary").GetString(), listing.GetProperty("url").GetString()));
        Assert.Equal(["one-two", "three"], listing.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));

        listing = await ReadAsync(await client.PutAsJsonAsync($"{Listings}/{slug}/current-release", new { id = first.GetProperty("id").GetInt32() }));
        Assert.True(listing.GetProperty("releases")[1].GetProperty("isCurrent").GetBoolean());
        Assert.Equal("unlisted", Status(await ReadAsync(await DoAsync(client, slug, "unlist"))));
        Assert.Equal("published", Status(await ReadAsync(await DoAsync(client, slug, "list"))));

        await ReadAsync(await UploadAsync(client, slug, "three", "3.0"), HttpStatusCode.Created);
        listing = await ReadAsync(await client.DeleteAsync($"{Listings}/{slug}/pending-update"));
        Assert.Equal(JsonValueKind.Null, listing.GetProperty("pendingUpdate").ValueKind);
        await AssertErrorAsync("no pending update", await client.DeleteAsync($"{Listings}/{slug}/pending-update"));
        await AssertErrorAsync("draft or was rejected", await client.DeleteAsync($"{Listings}/{slug}"));

        var summary = Assert.Single((await ReadAsync(await client.GetAsync(Listings))).EnumerateArray());
        Assert.Equal((slug, "published"), (summary.GetProperty("slug").GetString(), Status(summary)));
    }

    [Fact]
    public async Task Draft_can_be_renamed_cleared_and_deleted()
    {
        var (client, _) = await SignInAsync();
        var slug = await CreateAsync(client);
        var renamed = $"p-{Guid.NewGuid():N}";
        await ReadAsync(await client.PatchAsJsonAsync($"{Listings}/{slug}", new { slug = renamed, helpUrl = "https://example.com" }));
        var listing = await ReadAsync(await client.PatchAsJsonAsync($"{Listings}/{renamed}", new { helpUrl = "", tags = Array.Empty<string>() }));
        Assert.Equal((JsonValueKind.Null, 0), (listing.GetProperty("helpUrl").ValueKind, listing.GetProperty("tags").GetArrayLength()));
        await AssertErrorAsync("don't have a listing", await client.GetAsync($"{Listings}/{slug}"), HttpStatusCode.NotFound);
        await ReadAsync(await client.DeleteAsync($"{Listings}/{renamed}"));
        await AssertErrorAsync("don't have a listing", await client.GetAsync($"{Listings}/{renamed}"), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Keys_only_reach_their_owners_listings_even_an_admins()
    {
        var (author, actor) = await SignInAsync();
        var slug = await CreateAsync(author);
        await ReadAsync(await UploadAsync(author, slug, "one"), HttpStatusCode.Created);

        foreach (var other in new[] { (await SignInAsync()).Client, (await SignInAsync(isAdmin: true)).Client })
        {
            foreach (var response in new[]
                     {
                         await other.GetAsync($"{Listings}/{slug}"), await other.DeleteAsync($"{Listings}/{slug}"),
                         await other.PatchAsJsonAsync($"{Listings}/{slug}", new { name = "Mine" }),
                         await UploadAsync(other, slug, "bad"), await DoAsync(other, slug, "submit"),
                         await other.PutAsJsonAsync($"{Listings}/{slug}/current-release", new { id = 1 })
                     })
            {
                await AssertErrorAsync("don't have a listing", response, HttpStatusCode.NotFound);
            }

            Assert.DoesNotContain(slug, await other.GetStringAsync(Listings));
        }

        Assert.Single((await store.Listings.GetOwnAsync(actor, slug))!.Releases);
    }

    [Fact]
    public async Task Admins_own_plugins_go_live_without_approval()
    {
        var (admin, _) = await SignInAsync(isAdmin: true);
        var slug = await CreateAsync(admin);
        await ReadAsync(await UploadAsync(admin, slug, "one"), HttpStatusCode.Created);
        Assert.Equal("published", Status(await ReadAsync(await DoAsync(admin, slug, "submit"))));
        var listing = await ReadAsync(await UploadAsync(admin, slug, "two", "2.0"), HttpStatusCode.Created);
        Assert.True(listing.GetProperty("releases")[0].GetProperty("isCurrent").GetBoolean());
    }

    [Fact]
    public async Task Only_a_current_api_key_is_accepted()
    {
        const string message = "Send your API key";
        var account = await store.SignInAsync("api@example.com", "424242");
        var storeKey = (await store.Accounts.CreateStoreKeyAsync(account.Id, null))!;
        var key = (await store.Accounts.CreateApiKeyAsync(account.Id, null, TimeSpan.FromDays(1)))!;
        Assert.False(StoreKey.LooksLikeKey(key));
        await ReadAsync(await WithKey(key).GetAsync(Listings));

        await AssertErrorAsync(message, await store.CreateClient().GetAsync(Listings), HttpStatusCode.Unauthorized);
        await AssertErrorAsync(message, await WithKey(storeKey).GetAsync(Listings), HttpStatusCode.Unauthorized);
        var browser = await store.SignInWithDiscordAsync("424242", "api@example.com", true);
        await AssertErrorAsync(message, await browser.GetAsync(Listings), HttpStatusCode.Unauthorized);
        Assert.Equal("/login", (await WithKey(key).GetAsync("/publish")).RequestMessage!.RequestUri!.AbsolutePath);

        Assert.Null(await store.Accounts.CreateApiKeyAsync(account.Id, null, null)); // a form sent twice
        var replaced = (await store.Accounts.CreateApiKeyAsync(account.Id, key[^4..], null))!;
        await AssertErrorAsync(message, await WithKey(key).GetAsync(Listings), HttpStatusCode.Unauthorized);
        await ReadAsync(await WithKey(replaced).GetAsync(Listings));
        await store.Accounts.DeleteApiKeyAsync(new Actor(account.Id, false), account.Id);
        await AssertErrorAsync(message, await WithKey(replaced).GetAsync(Listings), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Expired_keys_stop_working_until_replaced()
    {
        var account = await store.SignInAsync(null);
        var expired = (await store.Accounts.CreateApiKeyAsync(account.Id, null, TimeSpan.FromSeconds(-1)))!;
        await AssertErrorAsync("expired", await WithKey(expired).GetAsync(Listings), HttpStatusCode.Unauthorized);
        var key = (await store.Accounts.CreateApiKeyAsync(account.Id, expired[^4..], TimeSpan.FromDays(30)))!;
        await ReadAsync(await WithKey(key).GetAsync(Listings));
    }

    [Fact]
    public async Task Admins_see_revoke_and_block()
    {
        var discordId = $"77{Random.Shared.Next()}";
        var user = await store.SignInWithDiscordAsync(discordId, $"{discordId}@example.com", true);
        var admin = await store.SignInWithDiscordAsync("9", "form9@example.com", true);
        var account = await store.SignInAsync(null, discordId);
        async Task<HttpResponseMessage> PostAsync(string form, string name, string value) => await admin.PostAsync("/admin/api",
            FormTests.Fill(await admin.GetStringAsync("/admin/api"), form, (name, value)));
        async Task<string> RowAsync() => (await admin.GetStringAsync("/admin/api")).Split("<li").Single(r => r.Contains(discordId));

        var key = (await store.Accounts.CreateApiKeyAsync(account.Id, null, TimeSpan.FromDays(30)))!;
        Assert.Contains("never used", await RowAsync());
        await ReadAsync(await WithKey(key).GetAsync(Listings));
        Assert.Contains("last used", await RowAsync());
        Assert.DoesNotContain(key, await RowAsync());

        await PostAsync("api-access", "Block", $"{account.Id}");
        await AssertErrorAsync("blocked your account", await WithKey(key).GetAsync(Listings), HttpStatusCode.Forbidden);
        Assert.Null(await store.Accounts.CreateApiKeyAsync(account.Id, key[^4..], null));
        var page = await user.GetStringAsync("/publish/api");
        Assert.Contains("blocked your account", page);
        Assert.DoesNotContain("Replace API key", page);
        await PostAsync("api-access", "Unblock", $"{account.Id}");
        await ReadAsync(await WithKey(key).GetAsync(Listings));

        await PostAsync("api-access", "Revoke", $"{account.Id}");
        await AssertErrorAsync("Send your API key", await WithKey(key).GetAsync(Listings), HttpStatusCode.Unauthorized);
        await PostAsync("block-api", "DiscordId", discordId);
        Assert.Contains("Blocked", await RowAsync());
        Assert.Contains("Nobody with that", await (await PostAsync("block-api", "DiscordId", "1")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Only_admins_manage_other_peoples_keys()
    {
        var (_, victim) = await SignInAsync();
        var stranger = await store.NewActorAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.Accounts.DeleteApiKeyAsync(stranger, victim.AccountId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.Accounts.SetApiBlockedAsync(stranger, stranger.AccountId, false));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.Accounts.BlockFromApiAsync(stranger, "9"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.Accounts.ListApiAccessAsync(stranger));
    }

    [Fact]
    public async Task Mistakes_are_explained_as_json()
    {
        var (client, _) = await SignInAsync();
        var slug = await CreateAsync(client);
        Task<HttpResponseMessage> Patch(string body, string type = "application/json") =>
            client.PatchAsync($"{Listings}/{slug}", new StringContent(body, Encoding.UTF8, type));

        await AssertErrorAsync("isn't valid", await Patch("{"));
        await AssertErrorAsync("sumary", await Patch("{\"sumary\": \"typo\"}"));
        await AssertErrorAsync("Send a JSON object", await Patch("null"));
        await AssertErrorAsync("Content-Type", await Patch("name=x", "text/plain"));
        await AssertErrorAsync("can't be longer than 160", await client.PatchAsJsonAsync($"{Listings}/{slug}", new { summary = new string('s', 161) }));
        await AssertErrorAsync("required", await client.PostAsJsonAsync(Listings, new { name = "Only a name" }));
        await AssertErrorAsync("multipart/form-data", await client.PostAsJsonAsync($"{Listings}/{slug}/releases", new { }));
        await AssertErrorAsync("called \"file\"", await client.PostAsync($"{Listings}/{slug}/releases",
            new MultipartFormDataContent { { new StringContent("1"), "version" } }));
        await AssertErrorAsync("Enter a version", await UploadAsync(client, slug, "x", version: null));
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync(client, slug, "x", file: "a.exe")).StatusCode);
        await AssertErrorAsync("isn't valid", await client.PutAsJsonAsync($"{Listings}/{slug}/current-release", new { }));
        await AssertErrorAsync("approved releases", await client.PutAsJsonAsync($"{Listings}/{slug}/current-release", new { id = 999999 }));
        await AssertErrorAsync("status is \"draft\"", await DoAsync(client, slug, "unlist"));
        await AssertErrorAsync("nothing at this address", await client.GetAsync("/api/v1/nope"), HttpStatusCode.NotFound);
        await AssertErrorAsync("nothing at this address", await client.PutAsync(Listings, null), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Requests_are_limited_for_each_key()
    {
        var (client, _) = await SignInAsync();
        var responses = await Task.WhenAll(Enumerable.Range(0, 130).Select(_ => client.GetAsync(Listings)));
        await AssertErrorAsync("requests a minute", responses.First(r => !r.IsSuccessStatusCode), HttpStatusCode.TooManyRequests);
        await ReadAsync(await (await SignInAsync()).Client.GetAsync(Listings));
    }

    [Fact]
    public async Task Key_is_managed_on_its_page()
    {
        var browser = await store.SignInWithDiscordAsync("515151", "keys@example.com", true);
        var page = await browser.GetStringAsync("/publish/api");
        async Task<string> PostAsync(string form) => WebUtility.HtmlDecode(await (await browser.PostAsync("/publish/api",
            FormTests.Fill(await browser.GetStringAsync("/publish/api"), form))).Content.ReadAsStringAsync());

        Assert.DoesNotContain("Delete API key", page);
        var key = System.Text.RegularExpressions.Regex.Match(await PostAsync("api-key"), "IW4MAPI-[0-9A-Z-]+").Value;
        await ReadAsync(await WithKey(key).GetAsync(Listings));
        page = await browser.GetStringAsync("/publish/api");
        Assert.DoesNotContain(key, page);
        Assert.Contains("Delete API key", page);
        Assert.Contains("expires", page); // no choice was sent, so it got the default
        await PostAsync("delete-api-key");
        Assert.Equal(HttpStatusCode.Unauthorized, (await WithKey(key).GetAsync(Listings)).StatusCode);
    }
}
