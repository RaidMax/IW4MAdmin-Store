using IW4MAdmin.Store.Data;
using IW4MAdmin.Store.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IW4MAdmin.Store.Tests;

public class UserTests(ProductionFixture store) : IClassFixture<ProductionFixture>
{
    private async Task<string> RowAsync(HttpClient admin, string discordId, string query = "") =>
        (await admin.GetStringAsync($"/admin/users?q={query}")).Split("<strong").Skip(1).SingleOrDefault(r => r.Contains(discordId)) ?? "";

    [Fact]
    public async Task Admins_see_users_with_their_subscriptions_and_servers()
    {
        var admin = await store.SignInWithDiscordAsync("1", "admin@example.com", true);
        var (discordId, email) = ($"88{Random.Shared.Next()}", $"{Guid.NewGuid():N}@example.com");
        var account = await store.SignInAsync(email, discordId);

        Assert.Contains("No subscriptions", await RowAsync(admin, discordId));
        Assert.Contains("No server has connected", await RowAsync(admin, discordId));

        var plugin = await store.AddPluginAsync("a.js", "x"u8.ToArray());
        await store.Catalog.SubscribeAsync(account.Id, plugin);
        await store.Instance("i", email).StartAsync();

        var row = await RowAsync(admin, discordId);
        Assert.Contains("1 subscription<", row);
        Assert.Contains($"/publish/{plugin}\"", row);
        Assert.Contains("1 server, last seen", row);
        Assert.DoesNotContain("No licence", row);
        Assert.DoesNotContain(email, await admin.GetStringAsync("/admin/users"));
        Assert.Contains("/admin/users", await admin.GetStringAsync("/admin"));
    }

    [Fact]
    public async Task Search_matches_names_ids_and_plugins()
    {
        var admin = await store.SignInWithDiscordAsync("1", "admin@example.com", true);
        var (discordId, other) = ($"89{Random.Shared.Next()}", $"90{Random.Shared.Next()}");
        var account = await store.SignInAsync(null, discordId);
        await store.SignInAsync(null, other);
        var owner = await store.NewActorAsync(isAdmin: true);
        var details = StoreFixture.NewDetails();
        details.Name = $"Find{Guid.NewGuid():N}";
        var plugin = await store.Listings.CreateAsync(owner, details);
        await store.UploadAsync(owner, plugin, "x"u8.ToArray());
        await store.Listings.SubmitAsync(owner, plugin);
        await store.Catalog.SubscribeAsync(account.Id, plugin);

        foreach (var query in new[] { discordId, details.Name.ToUpperInvariant() })
        {
            Assert.NotEmpty(await RowAsync(admin, discordId, query));
            Assert.Empty(await RowAsync(admin, other, query));
        }

        Assert.NotEmpty(await RowAsync(admin, other, "someone"));
        Assert.Contains("0 users match", await admin.GetStringAsync("/admin/users?q=nothing-like-this"));
    }

    [Fact]
    public async Task Paid_plugins_need_a_licence_to_count_as_usable()
    {
        var admin = await store.NewActorAsync(isAdmin: true);
        var account = await store.SignInAsync(null);
        var plugin = await store.AddPluginAsync("a.js", "x"u8.ToArray());
        await store.Catalog.SubscribeAsync(account.Id, plugin);
        async Task<bool> IsUsableAsync() =>
            (await store.Accounts.ListUsersAsync(admin)).Single(u => u.Id == account.Id).Subscriptions.Single().IsUsable;

        Assert.True(await IsUsableAsync());
        await using var db = await store.Services.GetRequiredService<IDbContextFactory<StoreDbContext>>().CreateDbContextAsync();
        await db.Plugins.Where(p => p.Id == plugin).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.PriceAmount, 500).SetProperty(p => p.Currency, "usd"));
        Assert.False(await IsUsableAsync());

        db.Licenses.Add(new License { PluginId = plugin, AccountId = account.Id, State = LicenseState.Active });
        await db.SaveChangesAsync();
        Assert.True(await IsUsableAsync());
    }

    [Fact]
    public async Task Others_cannot_list_users()
    {
        var member = await store.NewActorAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => store.Accounts.ListUsersAsync(member));
    }
}
