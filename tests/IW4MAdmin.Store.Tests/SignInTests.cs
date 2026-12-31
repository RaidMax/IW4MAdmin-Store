using System.Net;
using System.Text;
using IW4MAdmin.Store.Auth;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace IW4MAdmin.Store.Tests;

/// <summary>Production settings, with Discord's servers replaced by a canned user.</summary>
public class ProductionFixture : StoreFixture
{
    public string DiscordUser { get; set; } = "";
    protected override string Environment => "Production";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Store:DiscordClientId", "id").UseSetting("Store:DiscordClientSecret", "secret")
            .UseSetting("Store:Admins", "1, 9");
        builder.ConfigureTestServices(services => services.PostConfigure<OAuthOptions>("discord",
            o => o.Backchannel = new HttpClient(new FakeDiscord(this))));
    }

    private class FakeDiscord(ProductionFixture fixture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/token")
                    ? """{"access_token":"t","token_type":"Bearer"}"""
                    : fixture.DiscordUser, Encoding.UTF8, "application/json")
            });
    }

    public async Task<HttpClient> SignInWithDiscordAsync(string id, string email, bool verified)
    {
        DiscordUser = $$"""{"id":"{{id}}","username":"user{{id}}","global_name":null,"email":"{{email}}","verified":{{(verified ? "true" : "false")}}}""";
        var client = CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost")
        });
        var challenge = await client.GetAsync("/auth/signin?returnUrl=/setup");
        var state = System.Web.HttpUtility.ParseQueryString(challenge.Headers.Location!.Query)["state"]!;
        var callback = await client.GetAsync($"/signin-discord?code=c&state={Uri.EscapeDataString(state)}");
        var complete = await client.GetAsync(callback.Headers.Location);
        Assert.Equal("/setup", complete.Headers.Location!.OriginalString);
        return client;
    }
}

public class SignInTests(ProductionFixture store) : IClassFixture<ProductionFixture>
{
    [Fact]
    public async Task Discord_email_only_counts_when_discord_verified_it()
    {
        var pluginId = await store.AddPluginAsync("a.js", "x"u8.ToArray());

        var client = await store.SignInWithDiscordAsync("100", "victim@example.com", verified: false);
        Assert.Contains("no verified email address", await client.GetStringAsync("/account"));

        await store.SignInWithDiscordAsync("101", "Owner@example.com", verified: true);
        var account = await store.SignInAsync("owner@example.com", "101");
        await store.Catalog.SubscribeAsync(account.Id, pluginId);

        Assert.Empty(await store.Instance("i", "victim@example.com").StartAsync());
        Assert.Single(await store.Instance("i", "Owner@example.com").StartAsync());
    }

    [Fact]
    public async Task Only_configured_admins_can_open_the_admin_pages()
    {
        var admin = await store.SignInWithDiscordAsync("1", "admin@example.com", true);
        var member = await store.SignInWithDiscordAsync("2", "member@example.com", true);
        var anonymous = store.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        foreach (var page in new[] { "/admin", "/admin/api", "/admin/users" })
        {
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(page)).StatusCode);
            Assert.Equal(HttpStatusCode.Redirect, (await member.GetAsync(page)).StatusCode);
            Assert.StartsWith("/login", (await anonymous.GetAsync(page)).Headers.Location!.PathAndQuery);
        }
    }

    [Fact]
    public async Task Development_sign_in_does_not_exist_in_production() => Assert.Equal(HttpStatusCode.NotFound,
        (await store.CreateClient().GetAsync("/auth/dev?email=admin@example.com")).StatusCode);

    [Fact]
    public async Task An_address_belongs_to_whoever_verified_it_last()
    {
        await store.SignInAsync("moved@example.com");
        var newOwner = await store.SignInAsync("Moved@Example.com");
        await store.Catalog.SubscribeAsync(newOwner.Id, await store.AddPluginAsync("a.js", "x"u8.ToArray()));

        Assert.Single(await store.Instance("i", "moved@example.com").StartAsync());
    }

    [Theory]
    [InlineData("/plugins/x", "/plugins/x")]
    [InlineData("//evil.example", "/account")]
    [InlineData("/\\evil.example", "/account")]
    [InlineData("https://evil.example", "/account")]
    [InlineData(null, "/account")]
    public void Return_url_stays_on_this_site(string? url, string expected) =>
        Assert.Equal(expected, StoreAuthentication.SafeReturnUrl(url));
}
