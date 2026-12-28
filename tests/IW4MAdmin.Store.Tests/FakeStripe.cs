using System.Net;
using System.Text;
using System.Web;
using IW4MAdmin.Store.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Stripe;

namespace IW4MAdmin.Store.Tests;

/// <summary>
/// Just enough of Stripe's API to sell something. Objects belong to one connected account, and asking for them as another
/// one fails, like it does at Stripe.
/// </summary>
public class FakeStripe : HttpMessageHandler
{
    public record Checkout(string Id, string Account, Dictionary<string, string> Request)
    {
        public string Status { get; set; } = "open";
        public string PaymentStatus { get; set; } = "unpaid";
        public string Payment => $"pi_{Id}";
        public string Subscription => $"sub_{Id}";
        public string SubscriptionStatus { get; set; } = "active";
        public bool IsCancelled { get; set; }
        public bool IsRefunded { get; set; }
        public string? Dispute { get; set; }
        public string? Paused { get; set; }
        public bool IsRecurring => Request["mode"] == "subscription";
    }

    private readonly Dictionary<string, string> _idempotent = [];
    private int _last;

    public List<Checkout> Checkouts { get; } = [];
    public HashSet<string> ActiveSellers { get; } = [];
    public List<string> CreatedSellers { get; } = [];
    public bool IsDown { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(token);
        lock (Checkouts)
        {
            var (status, json) = IsDown ? (500, Error("down")) : Answer(request, body);
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static string Error(string message) => $$"""{"error":{"type":"invalid_request_error","message":"{{message}}"} }""";

    private (int, string) Answer(HttpRequestMessage request, string body)
    {
        string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? values.Single() : null;
        var path = request.RequestUri!.AbsolutePath;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var account = Header("Stripe-Account");
        var form = HttpUtility.ParseQueryString(body);
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var isPost = request.Method == HttpMethod.Post;
        Checkout? Find(Func<Checkout, bool> filter) => Checkouts.SingleOrDefault(c => c.Account == account && filter(c));

        switch (parts)
        {
            case ["v2", "core", "accounts"] when isPost:
                CreatedSellers.Add(body);
                return (200, Seller($"acct_{Interlocked.Increment(ref _last)}"));
            case ["v2", "core", "accounts", var id]:
                return (200, Seller(id));
            case ["v2", "core", "account_links"]:
                return (200, """{"object":"v2.core.account_link","url":"https://connect.stripe.example/setup"}""");
            case ["v1", "checkout", "sessions"] when isPost:
                var key = Header("Idempotency-Key")!;
                if (!_idempotent.TryGetValue(key, out var existing))
                {
                    var created = new Checkout($"cs_{Interlocked.Increment(ref _last)}", account!,
                        form.AllKeys.ToDictionary(k => k!, k => form[k]!));
                    Checkouts.Add(created);
                    _idempotent[key] = existing = created.Id;
                }

                return (200, Session(Find(c => c.Id == existing)!));
            case ["v1", "checkout", "sessions", var id, ..] when Find(c => c.Id == id) is { } checkout:
                if (parts[^1] == "expire")
                {
                    if (checkout.Status != "open")
                    {
                        return (400, Error("Only open sessions can be expired."));
                    }

                    checkout.Status = "expired";
                }

                return (200, Session(checkout));
            case ["v1", "subscriptions", var id] when Find(c => c.Subscription == id) is { } checkout:
                if (isPost)
                {
                    checkout.Paused = form["pause_collection[behavior]"] ?? (form["pause_collection"] == "" ? null : checkout.Paused);
                }

                return (200, $$"""
                    {"id":"{{id}}","object":"subscription","status":"{{checkout.SubscriptionStatus}}","customer":"cus_1",
                     "cancel_at_period_end":{{(checkout.IsCancelled ? "true" : "false")}},"cancel_at":null,
                     "items":{"object":"list","data":[{"id":"si_1","object":"subscription_item","current_period_end":1830000000}]} }
                    """);
            case ["v1", "payment_intents", var id] when Find(c => c.Payment == id) is { } checkout:
                return (200, $$"""
                    {"id":"{{id}}","object":"payment_intent","latest_charge":{"id":"ch_1","object":"charge","refunded":{{(checkout.IsRefunded ? "true" : "false")}} } }
                    """);
            case ["v1", "disputes"]:
                var dispute = Find(c => c.Payment == query["payment_intent"])?.Dispute;
                return (200, $$"""
                    {"object":"list","has_more":false,"data":[{{(dispute is null ? "" : $$"""{"id":"dp_1","object":"dispute","status":"{{dispute}}"}""")}}] }
                    """);
            case ["v1", "billing_portal", "configurations"]:
                return (200, """{"id":"bpc_1","object":"billing_portal.configuration"}""");
            case ["v1", "billing_portal", "sessions"] when form["configuration"] == "bpc_1" && form["customer"] == "cus_1":
                return (200, """{"id":"bps_1","object":"billing_portal.session","url":"https://billing.stripe.example/portal"}""");
            default:
                return (404, Error($"No such object: {path}"));
        }
    }

    private string Seller(string id) => $$$"""
        {"id":"{{{id}}}","object":"v2.core.account","configuration":{"merchant":{"capabilities":{"card_payments":
        {"status":"{{{(ActiveSellers.Contains(id) ? "active" : "restricted")}}}" } } } } }
        """;

    private static string Session(Checkout c) => $$"""
        {"id":"{{c.Id}}","object":"checkout.session","status":"{{c.Status}}","payment_status":"{{c.PaymentStatus}}",
         "url":"https://checkout.stripe.example/{{c.Id}}","customer":{{(c.IsRecurring ? "\"cus_1\"" : "null")}},
         "payment_intent":{{(c is { Status: "complete", IsRecurring: false } ? $"\"{c.Payment}\"" : "null")}},
         "subscription":{{(c is { Status: "complete", IsRecurring: true } ? $"\"{c.Subscription}\"" : "null")}} }
        """;
}

/// <summary>A store whose payments go to <see cref="FakeStripe"/>.</summary>
public class PaidFixture : ProductionFixture
{
    private const string WebhookSecret = "whsec_test";

    public FakeStripe Stripe { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Store:StripeSecretKey", "sk_test_fake").UseSetting("Store:StripeWebhookSecret", WebhookSecret)
            .UseSetting("Store:StoreFeePercent", "7.5");
        builder.ConfigureTestServices(services => services.AddSingleton<IStripeClient>(new StripeClient(new StripeClientOptions
        {
            ApiKey = "sk_test_fake", HttpClient = new SystemNetHttpClient(new HttpClient(Stripe), maxNetworkRetries: 0)
        })));
    }

    public async Task<HttpResponseMessage> SendEventAsync(string type, string dataObject, string? account = null, string secret = WebhookSecret)
    {
        var body = $$"""
            {"id":"evt_1","object":"event","api_version":"2020-01-01","type":"{{type}}","account":{{(account is null ? "null" : $"\"{account}\"")}},"data":{"object":{{dataObject}} } }
            """;
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var request = new HttpRequestMessage(HttpMethod.Post, "/stripe/webhook") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Stripe-Signature", $"t={time},v1={EventUtility.ComputeSignature(secret, time.ToString(), body)}");
        return await CreateClient().SendAsync(request);
    }

    public async Task PayAsync(FakeStripe.Checkout checkout)
    {
        checkout.Status = "complete";
        checkout.PaymentStatus = "paid";
        await SendSessionEventAsync(checkout, "checkout.session.completed");
    }

    public async Task SendSessionEventAsync(FakeStripe.Checkout checkout, string type) => (await SendEventAsync(type,
        $$"""{"id":"{{checkout.Id}}","object":"checkout.session"}""", checkout.Account)).EnsureSuccessStatusCode();

    public async Task SendSubscriptionEventAsync(FakeStripe.Checkout checkout, string type = "customer.subscription.updated") =>
        (await SendEventAsync(type, $$"""{"id":"{{checkout.Subscription}}","object":"subscription"}""", checkout.Account)).EnsureSuccessStatusCode();
}
