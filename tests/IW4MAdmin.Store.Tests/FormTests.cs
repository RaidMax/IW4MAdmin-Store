using System.Net;
using System.Text.RegularExpressions;
using IW4MAdmin.Store.Auth;
using IW4MAdmin.Store.Data;
using IW4MAdmin.Store.Services;

namespace IW4MAdmin.Store.Tests;

/// <summary>Fills in and posts the forms exactly as they are rendered, without JavaScript.</summary>
public partial class FormTests(ProductionFixture store) : IClassFixture<ProductionFixture>
{
    private static int _lastDiscordId = 7000;

    private async Task<(HttpClient Browser, Actor Actor)> SignInAsync(bool isAdmin = false)
    {
        var discordId = isAdmin ? "9" : Interlocked.Increment(ref _lastDiscordId).ToString();
        var email = $"form{discordId}@example.com";
        var browser = await store.SignInWithDiscordAsync(discordId, email, true);
        return (browser, new Actor((await store.SignInAsync(email, discordId)).Id, isAdmin));
    }

    /// <summary>Everything a browser would send for a form: its hidden inputs, then what the person entered or clicked.</summary>
    internal static MultipartFormDataContent Fill(string page, string form, params (string Name, string Value)[] fields)
    {
        var html = FormPattern().Matches(page).Select(m => m.Value).Single(f => f.Contains($"name=\"_handler\" value=\"{form}\""));
        var content = new MultipartFormDataContent();
        foreach (var input in InputPattern().Matches(html).Select(m => m.Value).Where(i => i.Contains("type=\"hidden\"")))
        {
            content.Add(new StringContent(WebUtility.HtmlDecode(Attribute(input, "value"))), Attribute(input, "name"));
        }

        foreach (var (name, value) in fields)
        {
            content.Add(new StringContent(value), name);
        }

        return content;
    }

    private static string Attribute(string tag, string name) => Regex.Match(tag, $" {name}=\"([^\"]*)\"").Groups[1].Value;

    private static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string url, string form,
        params (string Name, string Value)[] fields) =>
        await browser.PostAsync(url, Fill(await browser.GetStringAsync(url), form, fields));

    private static void AssertRedirect(string expected, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expected, response.Headers.Location!.IsAbsoluteUri
            ? response.Headers.Location.PathAndQuery : response.Headers.Location.OriginalString);
    }

    private static async Task AssertShowsAsync(string text, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(text, WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    private async Task<Plugin> ListingAsync(int id) => (await store.Listings.GetAsync(new Actor(default, true), id))!;

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient browser, int id, string text, string version)
    {
        var form = Fill(await browser.GetStringAsync($"/publish/{id}"), "upload", ("Version", version), ("Notes", "New things"));
        form.Add(new StringContent(text), "File", "a.js");
        return await browser.PostAsync($"/publish/{id}", form);
    }

    private static async Task<int> CreateAsync(HttpClient browser)
    {
        var response = await PostAsync(browser, "/publish/new", "details", ("Details.Name", "From a form"),
            ("Details.Slug", $"p-{Guid.NewGuid():N}"), ("Details.Summary", "Summary"), ("Details.Description", ""),
            ("Details.HelpUrl", ""), ("Details.MinimumVersion", ""));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return int.Parse(response.Headers.Location!.OriginalString.Split('/')[^1]);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/?plugin={slug}")]
    [InlineData("/account?plugin={slug}")]
    [InlineData("/account")]
    public async Task Subscribe_and_unsubscribe(string page)
    {
        var id = await store.AddPluginAsync("a.js", "x"u8.ToArray());
        page = page.Replace("{slug}", (await ListingAsync(id)).Slug);
        var (browser, actor) = await SignInAsync();
        async Task<int> CountAsync() => (await store.Accounts.GetAsync(actor.AccountId))!.Subscriptions.Count;

        AssertRedirect(page, await PostAsync(browser, page, "subscriptions", ("Subscribe", $"{id}")));
        AssertRedirect(page, await PostAsync(browser, page, "subscriptions", ("Subscribe", $"{id}")));
        Assert.Equal(1, await CountAsync());
        Assert.Contains($"name=\"Unsubscribe\" value=\"{id}\"", await browser.GetStringAsync(page));
        AssertRedirect(page, await PostAsync(browser, page, "subscriptions", ("Unsubscribe", $"{id}")));
        Assert.Equal(0, await CountAsync());
    }

    [Fact]
    public async Task Subscriptions_show_when_they_started_and_when_the_plugin_was_updated()
    {
        var id = await store.AddPluginAsync("a.js", "x"u8.ToArray());
        var (browser, actor) = await SignInAsync();
        await store.Catalog.SubscribeAsync(actor.AccountId, id);
        var subscribed = (await store.Accounts.GetAsync(actor.AccountId))!.Subscriptions.Single().SubscribedAt;
        var updated = (await ListingAsync(id)).Releases.Single().UploadedAt;

        await AssertShowsAsync($"Subscribed {subscribed:d MMM yyyy}, last updated {updated:d MMM yyyy}", await browser.GetAsync("/account"));
        await store.Listings.SuspendAsync(new Actor(default, true), id, "x");
        Assert.DoesNotContain("last updated", await browser.GetStringAsync("/account"));
    }

    [Fact]
    public async Task Subscribing_to_something_just_taken_down_explains_itself()
    {
        var id = await store.AddPluginAsync("a.js", "x"u8.ToArray());
        var (browser, _) = await SignInAsync();
        var page = await browser.GetStringAsync("/");
        await store.Listings.SuspendAsync(new Actor(default, true), id, "x");

        await AssertShowsAsync("no longer available",
            await browser.PostAsync("/", Fill(page, "subscriptions", ("Subscribe", $"{id}"))));
    }

    [Fact]
    public async Task Forms_need_the_antiforgery_token()
    {
        var id = await store.AddPluginAsync("a.js", "x"u8.ToArray());
        var (browser, actor) = await SignInAsync();
        var response = await browser.PostAsync("/", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["_handler"] = "subscriptions", ["Subscribe"] = $"{id}" }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("didn't go through", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
        Assert.Empty((await store.Accounts.GetAsync(actor.AccountId))!.Subscriptions);
    }

    [Fact]
    public async Task Store_key_is_shown_once_and_sending_the_form_again_does_not_replace_it()
    {
        var (browser, actor) = await SignInAsync();
        async Task<string?> HashAsync() => (await store.Accounts.GetAsync(actor.AccountId))!.StoreKeyHash;
        var page = await browser.GetStringAsync("/account");

        var html = await (await browser.PostAsync("/account", Fill(page, "store-key"))).Content.ReadAsStringAsync();
        var key = Regex.Match(html, "IW4M-[^<]+").Value;
        Assert.Equal(StoreKey.Hash(key), await HashAsync());
        Assert.DoesNotContain(key, await browser.GetStringAsync("/account"));

        await AssertShowsAsync("wasn't replaced again", await browser.PostAsync("/account", Fill(page, "store-key")));
        Assert.Equal(StoreKey.Hash(key), await HashAsync());

        await AssertShowsAsync("IW4M-", await PostAsync(browser, "/account", "store-key"));
        Assert.NotEqual(StoreKey.Hash(key), await HashAsync());
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public async Task Email_connections_can_be_changed(string value, bool expected)
    {
        var (browser, actor) = await SignInAsync();
        AssertRedirect("/account", await PostAsync(browser, "/account", "email-matching", ("AllowEmail", value)));
        Assert.Equal(expected, (await store.Accounts.GetAsync(actor.AccountId))!.AllowEmailMatching);
    }

    [Fact]
    public async Task Listing_goes_from_new_to_updated_through_the_forms()
    {
        var (author, _) = await SignInAsync();
        var (admin, _) = await SignInAsync(isAdmin: true);
        var id = await CreateAsync(author);
        var url = $"/publish/{id}";
        Task<HttpResponseMessage> Act(HttpClient who, string action, params (string, string)[] more) =>
            PostAsync(who, url, "action", [("Do", action), .. more]);

        AssertRedirect($"{url}?done=uploaded", await UploadAsync(author, id, "one", "1.0"));
        Assert.Equal(("1.0", "New things", "a.js"), (await ListingAsync(id)).Releases.Select(r => (r.Version, r.Notes, r.FileName)).Single());
        await AssertShowsAsync("Release uploaded.", await author.GetAsync($"{url}?done=uploaded"));

        AssertRedirect(url, await Act(author, "submit"));
        AssertRedirect(url, await Act(author, "withdraw"));
        AssertRedirect(url, await Act(author, "submit"));
        await AssertShowsAsync("Give a reason", await Act(admin, "reject", ("Reason", " ")));
        AssertRedirect(url, await Act(admin, "reject", ("Reason", "Rename it")));
        await AssertShowsAsync("Rename it", await author.GetAsync(url));
        AssertRedirect(url, await Act(author, "submit"));
        AssertRedirect(url, await Act(admin, "approve"));
        AssertRedirect(url, await Act(author, "unlist"));
        AssertRedirect(url, await Act(author, "list"));

        AssertRedirect($"{url}?done=submitted", await UploadAsync(author, id, "two", "2.0"));
        AssertRedirect(url, await Act(admin, "reject-update", ("UpdateReason", "Not yet")));
        AssertRedirect(url, await Act(author, "discard-update"));

        // an approved listing's address is disabled, so it isn't posted
        AssertRedirect($"{url}?done=submitted", await PostAsync(author, url, "details",
            ("Details.Name", "Renamed"), ("Details.Summary", "Summary"), ("Details.Description", "Text")));
        AssertRedirect($"{url}?done=submitted", await UploadAsync(author, id, "three", "3.0"));
        AssertRedirect(url, await Act(admin, "approve-update"));
        var listing = await ListingAsync(id);
        Assert.Equal(("Renamed", "Text", "3.0"), (listing.Name, listing.Description, listing.Releases[0].Version));

        AssertRedirect(url, await PostAsync(author, url, "action", ("GoBackTo", $"{listing.Releases[1].Id}")));
        Assert.Equal(listing.Releases[1].Id, (await ListingAsync(id)).CurrentReleaseId);

        AssertRedirect(url, await Act(admin, "suspend", ("Reason", "Broken")));
        AssertRedirect(url, await Act(admin, "reinstate"));
        AssertRedirect(url, await Act(admin, "suspend", ("Reason", "Broken")));
        AssertRedirect("/admin", await Act(admin, "delete"));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task Approval_only_covers_what_the_admins_page_showed()
    {
        var (author, _) = await SignInAsync();
        var (admin, _) = await SignInAsync(isAdmin: true);
        var id = await CreateAsync(author);
        var url = $"/publish/{id}";
        await UploadAsync(author, id, "one", "1.0");
        await PostAsync(author, url, "action", ("Do", "submit"));
        var seen = await admin.GetStringAsync(url);

        await PostAsync(author, url, "action", ("Do", "withdraw"));
        await UploadAsync(author, id, "swapped", "1.0");
        await PostAsync(author, url, "action", ("Do", "submit"));
        await AssertShowsAsync("changed since you opened it", await admin.PostAsync(url, Fill(seen, "action", ("Do", "approve"))));
        Assert.Equal(PluginStatus.InReview, (await ListingAsync(id)).Status);

        await PostAsync(admin, url, "action", ("Do", "approve"));
        await UploadAsync(author, id, "two", "2.0");
        seen = await admin.GetStringAsync(url);
        await UploadAsync(author, id, "swapped again", "2.0");
        await AssertShowsAsync("changed since you opened it", await admin.PostAsync(url, Fill(seen, "action", ("Do", "approve-update"))));
        Assert.NotNull((await ListingAsync(id)).Update);
    }

    [Fact]
    public async Task Authors_cannot_post_admin_actions_or_to_other_peoples_listings()
    {
        var (author, _) = await SignInAsync();
        var (stranger, _) = await SignInAsync();
        var id = await CreateAsync(author);
        var url = $"/publish/{id}";
        await UploadAsync(author, id, "one", "1.0");
        await PostAsync(author, url, "action", ("Do", "submit"));

        foreach (var action in new[] { "approve", "reject", "suspend", "reinstate", "approve-update", "reject-update" })
        {
            await AssertShowsAsync("isn't something you can do", await PostAsync(author, url, "action", ("Do", action), ("Reason", "x")));
        }

        // a form of the stranger's own, sent to someone else's listing
        var own = await stranger.GetStringAsync($"/publish/{await CreateAsync(stranger)}");
        foreach (var action in new[] { "withdraw", "delete" })
        {
            var response = await stranger.PostAsync(url, Fill(own, "action", ("Do", action)));
            Assert.NotEqual(HttpStatusCode.Redirect, response.StatusCode);
            Assert.DoesNotContain("From a form", await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(PluginStatus.InReview, (await ListingAsync(id)).Status);
    }

    [Fact]
    public async Task Failed_forms_keep_what_was_typed_and_late_ones_get_an_answer()
    {
        var (author, _) = await SignInAsync();
        var failed = await PostAsync(author, "/publish/new", "details", ("Details.Name", "Kept <name>"),
            ("Details.Slug", "!!!"), ("Details.Summary", "Kept summary"), ("Details.Description", "Kept description"));
        await AssertShowsAsync("Enter a web address", failed);
        await AssertShowsAsync("value=\"Kept <name>\"", failed);
        await AssertShowsAsync(">Kept description</textarea>", failed);

        await AssertShowsAsync("are required", await PostAsync(author, "/publish/new", "details"));

        var id = await CreateAsync(author);
        await AssertShowsAsync("Choose a file", await PostAsync(author, $"/publish/{id}", "upload", ("Version", "1")));
        await UploadAsync(author, id, "one", "1.0");
        var page = await author.GetStringAsync($"/publish/{id}");
        await PostAsync(author, $"/publish/{id}", "action", ("Do", "submit"));

        // the listing is in review by now, so these forms' fields are gone from the page
        var late = Fill(page, "upload", ("Version", "2"));
        late.Add(new StringContent("two"), "File", "a.js");
        await AssertShowsAsync("being reviewed", await author.PostAsync($"/publish/{id}", late));
        await AssertShowsAsync("being reviewed", await author.PostAsync($"/publish/{id}", Fill(page, "details",
            ("Details.Name", "x"), ("Details.Slug", "x"), ("Details.Summary", "x"))));
        await AssertShowsAsync("changed since", await author.PostAsync($"/publish/{id}", Fill(page, "action", ("Do", "delete"))));
    }

    [Theory]
    [InlineData("Xerxes", "Xerxes (Published by Someone)")]
    [InlineData("someone", "someone")] // the same name, whatever the case
    [InlineData(" ", "Someone")] // nobody else is credited
    public async Task Publisher_is_named_when_it_is_not_the_author(string author, string expected)
    {
        var id = await store.AddPluginAsync("a.js", "x"u8.ToArray());
        var slug = (await ListingAsync(id)).Slug;
        await store.Listings.UpdateAsync(new Actor(default, true), id,
            new ListingDetails { Name = "Test", Slug = slug, Summary = $"About {slug}", Author = author });
        var browser = store.CreateClient();

        Assert.Contains($">{expected}</dd>", await browser.GetStringAsync($"/?plugin={slug}"));
        var row = (await browser.GetStringAsync("/")).Split("<li").Single(r => r.Contains($"About {slug}"));
        Assert.Contains($"By {expected}</p>", row);
    }

    [Fact]
    public async Task Tags_are_tidied_up_reviewed_and_can_be_browsed()
    {
        var (author, _) = await SignInAsync();
        var (admin, _) = await SignInAsync(isAdmin: true);
        var id = await CreateAsync(author);
        var url = $"/publish/{id}";
        var slug = (await ListingAsync(id)).Slug;
        (string, string)[] Details(string tags) => [("Details.Name", "Tagged"), ("Details.Slug", slug),
            ("Details.Summary", "Summary"), ("Details.Tags", tags)];

        await AssertShowsAsync("up to 5 tags", await PostAsync(author, url, "details", Details("a,b,c,d,e,f")));
        await AssertShowsAsync("up to 5 tags", await PostAsync(author, url, "details", Details(new string('a', 25))));
        AssertRedirect($"{url}?done=saved", await PostAsync(author, url, "details", Details("Form Only, form-only,, Été ")));
        Assert.Equal("form-only,ete", (await ListingAsync(id)).Tags);
        await UploadAsync(author, id, "one", "1.0");
        await PostAsync(author, url, "action", ("Do", "submit"));
        await PostAsync(admin, url, "action", ("Do", "approve"));

        var other = (await ListingAsync(await store.AddPluginAsync("a.js", "x"u8.ToArray()))).Slug;
        var tagged = await author.GetStringAsync("/?q=form-only");
        Assert.Contains($"plugin={slug}\"", tagged);
        Assert.DoesNotContain($"plugin={other}\"", tagged);
        Assert.Contains("href=\"/?q=form-only\"", await author.GetStringAsync($"/?plugin={slug}"));
        await AssertShowsAsync("Nothing matches “zzzzzz”", await author.GetAsync("/?q=zzzzzz"));

        await PostAsync(author, url, "details", Details("changed"));
        Assert.Equal("form-only,ete", (await ListingAsync(id)).Tags);
        await AssertShowsAsync("form-only, ete</del>", await admin.GetAsync(url));
        await PostAsync(admin, url, "action", ("Do", "approve-update"));
        Assert.Equal("changed", (await ListingAsync(id)).Tags);
    }

    [Fact]
    public async Task Summary_and_each_tag_have_a_length_limit()
    {
        var (author, _) = await SignInAsync();
        var url = $"/publish/{await CreateAsync(author)}";
        Task<HttpResponseMessage> SaveAsync(int summary, int tag) => PostAsync(author, url, "details", ("Details.Name", "Limits"),
            ("Details.Slug", $"p-{Guid.NewGuid():N}"), ("Details.Summary", new string('s', summary)),
            ("Details.Tags", string.Join(',', "abcde".Select(c => new string(c, tag)))));

        AssertRedirect($"{url}?done=saved", await SaveAsync(160, 24));
        await AssertShowsAsync("The summary", await SaveAsync(161, 24));
        await AssertShowsAsync("24 characters each", await SaveAsync(160, 25));
    }

    [Fact]
    public async Task Details_open_over_the_page_and_the_old_page_is_gone()
    {
        var slug = (await ListingAsync(await store.AddPluginAsync("a.js", "x"u8.ToArray()))).Slug;
        var browser = store.CreateClient();

        Assert.DoesNotContain("<dialog", await browser.GetStringAsync("/"));
        await AssertShowsAsync("<dialog class=\"dialog", await browser.GetAsync($"/?plugin={slug}"));
        await AssertShowsAsync("This plugin isn't available", await browser.GetAsync("/?plugin=missing"));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/plugins/{slug}")).StatusCode);
    }

    [Fact]
    public async Task Store_managers_see_plugins_under_the_account_that_uploaded_them()
    {
        var (admin, actor) = await SignInAsync(isAdmin: true);
        var marker = $"m{Guid.NewGuid():N}";
        foreach (var author in new[] { "", "Credited" })
        {
            var id = await store.Listings.CreateAsync(actor, StoreFixture.NewDetails());
            await store.Listings.UpdateAsync(actor, id, new ListingDetails
                { Name = marker, Slug = (await ListingAsync(id)).Slug, Summary = "x", Author = author });
        }

        var group = (await admin.GetStringAsync("/admin")).Split("<section").Single(s => s.Contains(marker));
        Assert.Equal(2, Regex.Count(group, marker));
        Assert.Single(Regex.Matches(group, "By Credited, "));
        Assert.Single(Regex.Matches(group, "<h3"));
    }

    [Fact]
    public async Task Subscribing_from_a_search_returns_to_it()
    {
        var id = await store.AddPluginAsync("a.js", "x"u8.ToArray());
        var (browser, _) = await SignInAsync();
        AssertRedirect("/?q=test", await PostAsync(browser, "/?q=test", "subscriptions", ("Subscribe", $"{id}")));
    }

    [Fact]
    public async Task Order_differs_between_visitors_but_stays_put_for_each()
    {
        for (var i = 0; i < 8; i++)
        {
            await store.AddPluginAsync("a.js", "x"u8.ToArray());
        }

        static async Task<string> OrderAsync(HttpClient browser) => string.Join(' ',
            Regex.Matches(await browser.GetStringAsync("/"), "href=\"/\\?plugin=([^\"]+)\"").Select(m => m.Groups[1].Value));
        var orders = new HashSet<string>();
        for (var i = 0; i < 5; i++)
        {
            var visitor = store.CreateClient();
            var order = await OrderAsync(visitor);
            Assert.Equal(order, await OrderAsync(visitor));
            orders.Add(order);
        }

        Assert.True(orders.Count > 1);
    }

    [Fact]
    public async Task Pages_do_not_open_a_live_connection()
    {
        var (admin, _) = await SignInAsync(isAdmin: true);
        foreach (var page in new[] { "/", "/setup", "/account", "/publish", "/publish/new", "/publish/api", "/admin", "/admin/users" })
        {
            Assert.DoesNotContain("\"type\":\"server\"", await admin.GetStringAsync(page));
        }

        Assert.False((await admin.PostAsync("/_blazor/negotiate", null)).IsSuccessStatusCode);
    }

    [GeneratedRegex("<form.*?</form>", RegexOptions.Singleline)]
    private static partial Regex FormPattern();

    [GeneratedRegex("<input[^>]*>")]
    private static partial Regex InputPattern();
}
