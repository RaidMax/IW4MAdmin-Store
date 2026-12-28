using System.Net;
using IW4MAdmin.Store.Auth;
using IW4MAdmin.Store.Data;
using IW4MAdmin.Store.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IW4MAdmin.Store.Tests;

public class PaymentTests(PaidFixture store) : IClassFixture<PaidFixture>
{
    private const string Url = "https://localhost";

    private PaymentService Payments => store.Services.GetRequiredService<PaymentService>();
    private LicenseService Licenses => store.Services.GetRequiredService<LicenseService>();

    private async Task<Actor> NewSellerAsync(bool isActive = true)
    {
        var seller = await store.NewActorAsync(isAdmin: true);
        Assert.Equal("https://connect.stripe.example/setup", await Payments.StartSellingAsync(seller.AccountId, "GB", Url));
        var id = (await store.Accounts.GetAsync(seller.AccountId))!.StripeAccountId!;
        if (isActive)
        {
            store.Stripe.ActiveSellers.Add(id);
            (await store.SendEventAsync("account.updated", $$"""{"id":"{{id}}","object":"account"}""", id)).EnsureSuccessStatusCode();
        }

        return seller;
    }

    private async Task<int> AddPluginAsync(Actor owner, string price = "4.99", BillingPeriod billing = BillingPeriod.Once, string file = "a.js")
    {
        var details = StoreFixture.NewDetails();
        (details.Price, details.Currency, details.Billing) = (price, "GBP", billing);
        var id = await store.Listings.CreateAsync(owner, details);
        await store.UploadAsync(owner, id, "x"u8.ToArray(), file);
        await store.Listings.SubmitAsync(owner, id);
        return id;
    }

    private async Task<FakeStripe.Checkout> CheckOutAsync(Guid buyer, int plugin)
    {
        var url = await Payments.StartCheckoutAsync(buyer, plugin, Url);
        return store.Stripe.Checkouts.Single(c => url.EndsWith("/" + c.Id));
    }

    private async Task<(Account Buyer, int Plugin, FakeStripe.Checkout Checkout)> BuyAsync(BillingPeriod billing = BillingPeriod.Once)
    {
        var plugin = await AddPluginAsync(await NewSellerAsync(), billing: billing);
        var buyer = await store.SignInAsync($"{Guid.NewGuid():N}@example.com");
        var checkout = await CheckOutAsync(buyer.Id, plugin);
        await store.PayAsync(checkout);
        return (buyer, plugin, checkout);
    }

    /// <summary>How many plugins a server with the account's store key gets.</summary>
    private async Task<int> DeliveredAsync(Guid account)
    {
        var hint = (await store.Accounts.GetAsync(account))!.StoreKeyHint;
        var key = (await store.Accounts.CreateStoreKeyAsync(account, hint))!;
        return (await store.Instance("i", key).StartAsync()).Count;
    }

    private Task<StoreException> RefusedAsync(Func<Task> action) => Assert.ThrowsAsync<StoreException>(action);

    [Fact]
    public async Task Sellers_answer_for_their_own_sales_and_can_only_sell_once_stripe_agrees()
    {
        var seller = await NewSellerAsync(isActive: false);
        var request = store.Stripe.CreatedSellers[^1];
        Assert.Contains("\"losses_collector\":\"stripe\"", request);
        Assert.Contains("\"fees_collector\":\"stripe\"", request);
        Assert.Contains("\"dashboard\":\"full\"", request);
        Assert.Contains("\"country\":\"gb\"", request);

        var plugin = await AddPluginAsync(seller);
        var buyer = await store.SignInAsync(null);
        Assert.Contains("can't be bought", (await RefusedAsync(() => Payments.StartCheckoutAsync(buyer.Id, plugin, Url))).Message);

        var account = (await store.Accounts.GetAsync(seller.AccountId))!.StripeAccountId!;
        store.Stripe.ActiveSellers.Add(account);
        await Payments.RefreshSellerAsync(account);
        Assert.NotNull(await CheckOutAsync(buyer.Id, plugin));

        var count = store.Stripe.CreatedSellers.Count;
        await Payments.StartSellingAsync(seller.AccountId, null, Url); // going on where they left off
        Assert.Equal(count, store.Stripe.CreatedSellers.Count);

        (await store.SendEventAsync("account.application.deauthorized", """{"id":"ca_1","object":"application"}""", account)).EnsureSuccessStatusCode();
        await RefusedAsync(() => Payments.StartCheckoutAsync(buyer.Id, plugin, Url));
    }

    [Fact]
    public async Task Selling_needs_a_country_stripe_supports()
    {
        var seller = await store.NewActorAsync();
        await RefusedAsync(() => Payments.StartSellingAsync(seller.AccountId, "XX", Url));
        await RefusedAsync(() => Payments.StartSellingAsync(seller.AccountId, null, Url));
    }

    [Fact]
    public async Task A_one_time_purchase_pays_the_seller_and_reaches_the_buyers_server()
    {
        var seller = await NewSellerAsync();
        var plugin = await AddPluginAsync(seller);
        var buyer = await store.SignInAsync(null);
        var checkout = await CheckOutAsync(buyer.Id, plugin);

        Assert.Equal((await store.Accounts.GetAsync(seller.AccountId))!.StripeAccountId, checkout.Account);
        Assert.Equal(("payment", "gbp", "499", "37"), (checkout.Request["mode"], checkout.Request["line_items[0][price_data][currency]"],
            checkout.Request["line_items[0][price_data][unit_amount]"], checkout.Request["payment_intent_data[application_fee_amount]"]));
        Assert.Equal(0, await DeliveredAsync(buyer.Id));

        await store.PayAsync(checkout);
        await store.PayAsync(checkout); // Stripe can send an event more than once
        Assert.Equal(1, await DeliveredAsync(buyer.Id));
        Assert.Equal(LicenseKind.Purchased, Assert.Single(await Licenses.ListForAccountAsync(buyer.Id)).Kind);
        Assert.Contains("already have a licence", (await RefusedAsync(() => Payments.StartCheckoutAsync(buyer.Id, plugin, Url))).Message);
    }

    [Fact]
    public async Task Paid_plugins_are_not_sent_to_servers_that_only_know_an_email()
    {
        var (buyer, _, _) = await BuyAsync();
        Assert.Empty(await store.Instance("i", buyer.VerifiedEmail).StartAsync());
        Assert.Equal(1, await DeliveredAsync(buyer.Id));
    }

    [Theory]
    [InlineData("refund", 0)]
    [InlineData("needs_response", 0)]
    [InlineData("lost", 0)]
    [InlineData("won", 1)]
    [InlineData("warning_needs_response", 1)]
    public async Task Refunds_and_disputes_end_a_purchase(string what, int delivered)
    {
        var (buyer, _, checkout) = await BuyAsync();
        checkout.IsRefunded = what == "refund";
        checkout.Dispute = what == "refund" ? null : what;
        var type = what == "refund" ? "charge.refunded" : "charge.dispute.updated";
        var item = $$"""{"id":"x_1","object":"{{(what == "refund" ? "charge" : "dispute")}}","payment_intent":"{{checkout.Payment}}"}""";
        (await store.SendEventAsync(type, item, checkout.Account)).EnsureSuccessStatusCode();
        Assert.Equal(delivered, await DeliveredAsync(buyer.Id));

        checkout.Dispute = "won";
        checkout.IsRefunded = false;
        (await store.SendEventAsync("charge.dispute.closed", item.Replace("\"charge\"", "\"dispute\""), checkout.Account)).EnsureSuccessStatusCode();
        Assert.Equal(1, await DeliveredAsync(buyer.Id));
    }

    [Theory]
    [InlineData("active", 1)]
    [InlineData("past_due", 1)]
    [InlineData("canceled", 0)]
    [InlineData("unpaid", 0)]
    public async Task A_subscription_lasts_as_long_as_stripe_says(string status, int delivered)
    {
        var (buyer, _, checkout) = await BuyAsync(BillingPeriod.Month);
        Assert.Equal(("subscription", "month", "7.5"), (checkout.Request["mode"], checkout.Request["line_items[0][price_data][recurring][interval]"],
            checkout.Request["subscription_data[application_fee_percent]"]));
        Assert.Equal(1, await DeliveredAsync(buyer.Id));

        checkout.SubscriptionStatus = status;
        await store.SendSubscriptionEventAsync(checkout);
        Assert.Equal(delivered, await DeliveredAsync(buyer.Id));
    }

    [Fact]
    public async Task A_cancelled_subscription_runs_until_its_end_and_can_be_bought_again()
    {
        var (buyer, plugin, checkout) = await BuyAsync(BillingPeriod.Year);
        checkout.IsCancelled = true;
        await store.SendSubscriptionEventAsync(checkout);
        var license = Assert.Single(await Licenses.ListForAccountAsync(buyer.Id));
        Assert.True(license.IsCancelled);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1830000000).UtcDateTime, license.PeriodEndsAt);

        checkout.SubscriptionStatus = "canceled";
        await store.SendSubscriptionEventAsync(checkout, "customer.subscription.deleted");
        Assert.Equal(0, await DeliveredAsync(buyer.Id));
        await store.PayAsync(await CheckOutAsync(buyer.Id, plugin));
        Assert.Equal(1, await DeliveredAsync(buyer.Id));
    }

    [Fact]
    public async Task Going_back_and_trying_again_cannot_charge_twice()
    {
        var plugin = await AddPluginAsync(await NewSellerAsync());
        var buyer = await store.SignInAsync(null);
        var first = await CheckOutAsync(buyer.Id, plugin);
        var second = await CheckOutAsync(buyer.Id, plugin);
        Assert.Equal("expired", first.Status);
        Assert.Equal("open", second.Status);

        // paid, but the event hasn't arrived
        (second.Status, second.PaymentStatus) = ("complete", "paid");
        await RefusedAsync(() => Payments.StartCheckoutAsync(buyer.Id, plugin, Url));
        Assert.Equal(1, await DeliveredAsync(buyer.Id));
    }

    [Fact]
    public async Task Clicking_twice_opens_the_same_checkout()
    {
        var plugin = await AddPluginAsync(await NewSellerAsync());
        var buyer = await store.SignInAsync(null);
        var before = store.Stripe.Checkouts.Count;
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            try { await Payments.StartCheckoutAsync(buyer.Id, plugin, Url); } catch (StoreException) { }
        }));
        Assert.Single(store.Stripe.Checkouts.Skip(before), c => c.Status == "open");
    }

    [Fact]
    public async Task Slow_payments_only_count_once_they_arrive()
    {
        var plugin = await AddPluginAsync(await NewSellerAsync());
        var buyer = await store.SignInAsync(null);
        var checkout = await CheckOutAsync(buyer.Id, plugin);
        checkout.Status = "complete";
        await store.SendSessionEventAsync(checkout, "checkout.session.completed");
        Assert.Equal(0, await DeliveredAsync(buyer.Id));
        Assert.Contains("still being processed", (await RefusedAsync(() => Payments.StartCheckoutAsync(buyer.Id, plugin, Url))).Message);

        await store.SendSessionEventAsync(checkout, "checkout.session.async_payment_failed");
        var retry = await CheckOutAsync(buyer.Id, plugin);
        retry.Status = "complete";
        retry.PaymentStatus = "paid";
        await store.SendSessionEventAsync(retry, "checkout.session.async_payment_succeeded");
        Assert.Equal(1, await DeliveredAsync(buyer.Id));
    }

    [Fact]
    public async Task Events_that_stripe_did_not_sign_are_refused()
    {
        var plugin = await AddPluginAsync(await NewSellerAsync());
        var buyer = await store.SignInAsync(null);
        var checkout = await CheckOutAsync(buyer.Id, plugin);
        (checkout.Status, checkout.PaymentStatus) = ("complete", "paid");
        var session = $$"""{"id":"{{checkout.Id}}","object":"checkout.session"}""";

        Assert.Equal(HttpStatusCode.BadRequest, (await store.SendEventAsync("checkout.session.completed", session, checkout.Account, "whsec_guess")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await store.CreateClient().PostAsync("/stripe/webhook", new StringContent("{}"))).StatusCode);
        Assert.Equal(0, await DeliveredAsync(buyer.Id));
    }

    [Fact]
    public async Task Other_things_a_seller_sells_are_ignored()
    {
        Assert.Equal(HttpStatusCode.OK, (await store.SendEventAsync("checkout.session.completed", """{"id":"cs_other","object":"checkout.session"}""", "acct_x")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await store.SendEventAsync("customer.subscription.updated", """{"id":"sub_other","object":"subscription"}""", "acct_x")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await store.SendEventAsync("invoice.paid", """{"id":"in_1","object":"invoice"}""", "acct_x")).StatusCode);
    }

    [Fact]
    public async Task Buyers_can_open_only_their_own_billing_page()
    {
        var (buyer, _, _) = await BuyAsync(BillingPeriod.Month);
        var license = Assert.Single(await Licenses.ListForAccountAsync(buyer.Id));
        Assert.Equal("https://billing.stripe.example/portal", await Payments.OpenBillingAsync(buyer.Id, license.Id, Url));
        var other = await store.SignInAsync(null);
        await RefusedAsync(() => Payments.OpenBillingAsync(other.Id, license.Id, Url));
    }

    [Fact]
    public async Task Nobody_is_charged_while_a_plugin_is_suspended()
    {
        var admin = new Actor(default, true);
        var (buyer, plugin, checkout) = await BuyAsync(BillingPeriod.Month);
        await Payments.PauseSuspendedAsync(default);
        Assert.Null(checkout.Paused);

        await store.Listings.SuspendAsync(admin, plugin, "x");
        await Payments.PauseSuspendedAsync(default);
        Assert.Equal("void", checkout.Paused);
        await RefusedAsync(() => store.Listings.DeleteAsync(admin, plugin));

        await store.Listings.ReinstateAsync(admin, plugin);
        await Payments.PauseSuspendedAsync(default);
        Assert.Null(checkout.Paused);
        Assert.Equal(1, await DeliveredAsync(buyer.Id));
    }

    [Fact]
    public async Task Buying_through_the_pages()
    {
        var plugin = await AddPluginAsync(await NewSellerAsync(), billing: BillingPeriod.Month);
        var browser = await store.SignInWithDiscordAsync("7700", "buyer7700@example.com", true);
        var page = await browser.GetStringAsync("/");
        Assert.Contains("£4.99 a month", WebUtility.HtmlDecode(page));

        var response = await browser.PostAsync("/", FormTests.Fill(page, "subscriptions", ("Buy", $"{plugin}")));
        var checkout = store.Stripe.Checkouts[^1];
        Assert.Equal($"https://checkout.stripe.example/{checkout.Id}", response.Headers.Location!.OriginalString);

        (checkout.Status, checkout.PaymentStatus) = ("complete", "paid");
        response = await browser.GetAsync($"/purchases/complete?session_id={checkout.Id}"); // before any event
        Assert.Equal("/account?payment=received", response.Headers.Location!.OriginalString);
        page = await browser.GetStringAsync("/account?payment=received");
        Assert.Contains("Payment received", page);
        Assert.Contains("Paid subscription, renews", page);

        var license = Assert.Single(await Licenses.ListForAccountAsync((await store.SignInAsync(null, "7700")).Id));
        response = await browser.PostAsync("/account", FormTests.Fill(page, "subscriptions", ("Billing", $"{license.Id}")));
        Assert.Equal("https://billing.stripe.example/portal", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Owners_see_who_pays_and_who_has_it_for_free()
    {
        var browser = await store.SignInWithDiscordAsync("9", "owner9@example.com", true);
        var owner = new Actor((await store.SignInAsync(null, "9")).Id, true);
        await Payments.StartSellingAsync(owner.AccountId, "GB", Url);
        var account = (await store.Accounts.GetAsync(owner.AccountId))!.StripeAccountId!;
        store.Stripe.ActiveSellers.Add(account);
        await Payments.RefreshSellerAsync(account);
        var plugin = await AddPluginAsync(owner, billing: BillingPeriod.Month);

        await store.PayAsync(await CheckOutAsync((await store.SignInAsync(null, "7710")).Id, plugin));
        await Licenses.GrantAsync(owner, plugin, (await store.SignInAsync(null, "7711")).DiscordId);
        var page = await browser.GetStringAsync($"/publish/{plugin}");
        var free = page.IndexOf("Free <span", StringComparison.Ordinal);
        Assert.InRange(page.IndexOf("Discord ID 7710", StringComparison.Ordinal), page.IndexOf("Paying <span", StringComparison.Ordinal), free);
        Assert.True(page.IndexOf("Discord ID 7711", StringComparison.Ordinal) > free);
    }

    [Fact]
    public async Task Stripe_being_down_is_explained_and_changes_nothing()
    {
        var (buyer, _, checkout) = await BuyAsync(BillingPeriod.Month);
        store.Stripe.IsDown = true;
        try
        {
            var other = await store.SignInAsync(null);
            var plugin = (await Licenses.ListForAccountAsync(buyer.Id)).Single().PluginId;
            Assert.Contains("Stripe couldn't", (await RefusedAsync(() => Payments.StartCheckoutAsync(other.Id, plugin, Url))).Message);
            var response = await store.SendEventAsync("customer.subscription.updated",
                $$"""{"id":"{{checkout.Subscription}}","object":"subscription"}""", checkout.Account);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode); // so Stripe sends it again
        }
        finally
        {
            store.Stripe.IsDown = false;
        }

        Assert.Equal(1, await DeliveredAsync(buyer.Id));
    }
}
