using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using IW4MAdmin.Store.Auth;
using IW4MAdmin.Store.Data;
using IW4MAdmin.Store.Services;
using Microsoft.Extensions.DependencyInjection;

namespace IW4MAdmin.Store.Tests;

/// <summary>Paid plugins whose owner hasn't connected Stripe: they can't be bought, but can be given away.</summary>
public class LicenseTests(PaidFixture store) : IClassFixture<PaidFixture>
{
    private LicenseService Licenses => store.Services.GetRequiredService<LicenseService>();

    private static ListingDetails Paid(string price = "3", string currency = "GBP", BillingPeriod billing = BillingPeriod.Month)
    {
        var details = StoreFixture.NewDetails();
        (details.Price, details.Currency, details.Billing) = (price, currency, billing);
        return details;
    }

    private async Task<(Actor Owner, int Plugin)> AddAsync(string file = "a.js")
    {
        var owner = await store.NewActorAsync(isAdmin: true);
        var id = await store.Listings.CreateAsync(owner, Paid());
        await store.UploadAsync(owner, id, "x"u8.ToArray(), file);
        await store.Listings.SubmitAsync(owner, id);
        return (owner, id);
    }

    private async Task<int> DeliveredAsync(Guid account)
    {
        var key = (await store.Accounts.CreateStoreKeyAsync(account, (await store.Accounts.GetAsync(account))!.StoreKeyHint))!;
        return (await store.Instance("i", key).StartAsync()).Count;
    }

    [Fact]
    public async Task A_free_licence_lasts_until_the_owner_takes_it_back()
    {
        var (owner, plugin) = await AddAsync();
        var friend = await store.SignInAsync(null);
        await Assert.ThrowsAsync<StoreException>(() => store.Catalog.SubscribeAsync(friend.Id, plugin));

        await Licenses.GrantAsync(owner, plugin, $" {friend.DiscordId} ");
        Assert.Equal(0, await DeliveredAsync(friend.Id)); // nobody else decides what runs on their servers
        await store.Catalog.SubscribeAsync(friend.Id, plugin);
        Assert.Equal(1, await DeliveredAsync(friend.Id));
        await Assert.ThrowsAsync<StoreException>(() => Licenses.GrantAsync(owner, plugin, friend.DiscordId));

        var license = Assert.Single(await Licenses.ListForPluginAsync(owner, plugin));
        await Licenses.RevokeAsync(owner, plugin, license.Id);
        Assert.Equal(0, await DeliveredAsync(friend.Id));
        await Licenses.GrantAsync(owner, plugin, friend.DiscordId);
        Assert.Equal(1, await DeliveredAsync(friend.Id));
    }

    [Fact]
    public async Task Only_the_owner_can_give_out_and_take_back_licences()
    {
        var (owner, plugin) = await AddAsync();
        var friend = await store.SignInAsync(null);
        await Licenses.GrantAsync(owner, plugin, friend.DiscordId);
        var license = Assert.Single(await Licenses.ListForPluginAsync(owner, plugin));

        foreach (var other in new[] { new Actor(friend.Id, false), await store.NewActorAsync(isAdmin: true) })
        {
            await Assert.ThrowsAsync<StoreException>(() => Licenses.GrantAsync(other, plugin, friend.DiscordId));
            await Assert.ThrowsAsync<StoreException>(() => Licenses.RevokeAsync(other, plugin, license.Id));
            Assert.Empty(await Licenses.ListForPluginAsync(other, plugin));
        }

        await Assert.ThrowsAsync<StoreException>(() => Licenses.GrantAsync(owner, plugin, "nobody"));
        await Assert.ThrowsAsync<StoreException>(() => Licenses.GrantAsync(owner, plugin, null));
        var free = await store.AddPluginAsync("a.js", "x"u8.ToArray());
        await Assert.ThrowsAsync<StoreException>(() => Licenses.GrantAsync(owner, free, friend.DiscordId));
    }

    [Fact]
    public async Task Owners_can_use_their_own_plugin()
    {
        var (owner, plugin) = await AddAsync();
        await store.Catalog.SubscribeAsync(owner.AccountId, plugin);
        Assert.Equal(1, await DeliveredAsync(owner.AccountId));
    }

    [Fact]
    public async Task A_paid_script_cannot_be_downloaded_without_a_licence()
    {
        var (owner, plugin) = await AddAsync("a.cs");
        var slug = (await store.Listings.GetAsync(owner, plugin))!.Slug;
        var browser = await store.SignInWithDiscordAsync("7800", "friend7800@example.com", true);
        Assert.Equal(HttpStatusCode.NotFound, (await store.CreateClient().GetAsync($"/plugins/{slug}/download")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/plugins/{slug}/download")).StatusCode);

        await Licenses.GrantAsync(owner, plugin, "7800");
        Assert.Equal("x", await browser.GetStringAsync($"/plugins/{slug}/download"));
        Assert.Equal(HttpStatusCode.NotFound, (await store.CreateClient().GetAsync($"/plugins/{slug}/download")).StatusCode);
    }

    [Fact]
    public async Task Giving_a_licence_through_the_pages()
    {
        var browser = await store.SignInWithDiscordAsync("9", "owner9@example.com", true);
        var owner = new Actor((await store.SignInAsync(null, "9")).Id, true);
        var plugin = await store.Listings.CreateAsync(owner, Paid());
        await store.UploadAsync(owner, plugin, "x"u8.ToArray());
        await store.Listings.SubmitAsync(owner, plugin);
        await store.SignInWithDiscordAsync("7801", "friend7801@example.com", true);

        var page = $"/publish/{plugin}";
        var response = await browser.PostAsync(page, FormTests.Fill(await browser.GetStringAsync(page), "licenses", ("GrantTo", "7801")));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var html = await browser.GetStringAsync(page);
        Assert.Contains("Discord ID 7801", html);
        Assert.Contains("Nobody can buy this yet", html);

        var friend = await store.SignInWithDiscordAsync("7801", "friend7801@example.com", true);
        html = await friend.GetStringAsync("/account");
        Assert.Contains("Free licence from the owner", html);
        response = await friend.PostAsync("/account", FormTests.Fill(html, "subscriptions", ("Subscribe", $"{plugin}")));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("Remove from servers", await friend.GetStringAsync("/account"));
        Assert.Contains("only sent to servers that connect with a store key", await friend.GetStringAsync("/account"));

        var license = Assert.Single(await Licenses.ListForPluginAsync(owner, plugin));
        await browser.PostAsync(page, FormTests.Fill(await browser.GetStringAsync(page), "licenses", ("Revoke", $"{license.Id}")));
        Assert.Contains("have a licence any more", await friend.GetStringAsync("/account"));
    }

    [Fact]
    public async Task Nothing_is_for_sale_until_the_owner_connects_stripe()
    {
        var (_, plugin) = await AddAsync();
        var browser = await store.SignInWithDiscordAsync("7802", "b7802@example.com", true);
        var page = await browser.GetStringAsync("/");
        Assert.Contains("Not on sale", page);
        var response = await browser.PostAsync("/", FormTests.Fill(page, "subscriptions", ("Buy", $"{plugin}")));
        Assert.Contains("can't be bought right now", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task Price_can_be_set_kept_and_cleared()
    {
        const string listings = "/api/v1/listings";
        var account = await store.SignInAsync(null);
        var client = store.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await store.Accounts.CreateApiKeyAsync(account.Id, null, null));
        var slug = $"p-{Guid.NewGuid():N}";
        (await client.PostAsJsonAsync(listings, new { name = "Api", slug, summary = "Summary" })).EnsureSuccessStatusCode();
        async Task<JsonElement> PatchAsync(object change) =>
            (await (await client.PatchAsJsonAsync($"{listings}/{slug}", change)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("price");

        var price = await PatchAsync(new { price = "4.5", currency = "EUR", billing = "month" });
        Assert.Equal(("4.50", "EUR", "month"), (price.GetProperty("amount").GetString(), price.GetProperty("currency").GetString(),
            price.GetProperty("billing").GetString()));
        Assert.Equal("4.50", (await PatchAsync(new { summary = "Other" })).GetProperty("amount").GetString());
        Assert.Equal(JsonValueKind.Null, (await PatchAsync(new { price = "" })).ValueKind);
        Assert.Contains("Enter a price", await (await client.PatchAsJsonAsync($"{listings}/{slug}", new { price = "a lot" })).Content.ReadAsStringAsync());
        Assert.Contains("isn't valid", await (await client.PatchAsJsonAsync($"{listings}/{slug}", new { billing = "weekly" })).Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("0.99")]
    [InlineData("500.01")]
    [InlineData("1.999")]
    [InlineData("-5")]
    [InlineData("1,50")]
    [InlineData("free")]
    public async Task Odd_prices_are_refused(string price)
    {
        var actor = await store.NewActorAsync();
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.CreateAsync(actor, Paid(price)));
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.CreateAsync(actor, Paid("5", "XYZ")));
    }

    [Fact]
    public async Task A_new_price_needs_approval_and_a_published_plugin_stays_free_or_paid()
    {
        var admin = await store.NewActorAsync(isAdmin: true);
        var author = await store.NewActorAsync();
        var id = await store.Listings.CreateAsync(author, Paid());
        await store.UploadAsync(author, id, "x"u8.ToArray());
        await store.Listings.SubmitAsync(author, id);
        await store.Listings.ApproveAsync(admin, id, (await store.Listings.GetAsync(admin, id))!.CurrentReleaseId!.Value);

        await store.Listings.UpdateAsync(author, id, Paid("6.5"));
        var plugin = (await store.Listings.GetAsync(admin, id))!;
        Assert.Equal("£3.00 a month", plugin.Price!.ToString());
        await store.Listings.ApproveUpdateAsync(admin, id, plugin.Update!.Revision);
        Assert.Equal("£6.50 a month", (await store.Listings.GetAsync(admin, id))!.Price!.ToString());

        await Assert.ThrowsAsync<StoreException>(() => store.Listings.UpdateAsync(author, id, Paid("")));
        var free = await store.AddPluginAsync("a.js", "x"u8.ToArray());
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.UpdateAsync(admin, free, Paid()));
    }
}
