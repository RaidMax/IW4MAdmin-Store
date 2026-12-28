using System.Net;
using IW4MAdmin.Store.Data;
using IW4MAdmin.Store.Services;

namespace IW4MAdmin.Store.Tests;

/// <summary>A store without Stripe keys has no trace of paid plugins.</summary>
public class ParkedPaymentTests(ProductionFixture store) : IClassFixture<ProductionFixture>
{
    [Fact]
    public async Task Pages_do_not_mention_payments()
    {
        var admin = await store.SignInWithDiscordAsync("9", "admin9@example.com", true);
        var plugin = await store.AddPluginAsync("a.js", "x"u8.ToArray());
        foreach (var page in new[] { "/", "/setup", "/terms", "/account", "/publish", "/publish/new", "/publish/api", $"/publish/{plugin}" })
        {
            var html = await admin.GetStringAsync(page);
            foreach (var word in new[] { "Stripe", "payment", "licence", "Every month" })
            {
                Assert.False(html.Contains(word, StringComparison.OrdinalIgnoreCase), $"{page} mentions \"{word}\"");
            }
        }

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/publish/payments")).StatusCode);
    }

    [Fact]
    public async Task Plugins_cannot_get_a_price()
    {
        var actor = await store.NewActorAsync();
        var details = StoreFixture.NewDetails();
        var id = await store.Listings.CreateAsync(actor, details);
        details.Price = "5";
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.UpdateAsync(actor, id, details));
        details.Slug = $"p-{Guid.NewGuid():N}";
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.CreateAsync(actor, details));
    }

    [Fact]
    public async Task Stripe_events_are_refused_without_a_signing_secret()
    {
        const string body = """{"id":"evt_1","object":"event","type":"invoice.paid","data":{"object":{"id":"in_1","object":"invoice"}}}""";
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var request = new HttpRequestMessage(HttpMethod.Post, "/stripe/webhook") { Content = new StringContent(body) };
        request.Headers.Add("Stripe-Signature", $"t={time},v1={Stripe.EventUtility.ComputeSignature("", time.ToString(), body)}");
        Assert.Equal(HttpStatusCode.BadRequest, (await store.CreateClient().SendAsync(request)).StatusCode);
    }
}
