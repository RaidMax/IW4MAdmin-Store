using IW4MAdmin.Store.Auth;
using IW4MAdmin.Store.Data;
using IW4MAdmin.Store.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Refit;

namespace IW4MAdmin.Store.Tests;

/// <summary>A store with its own empty data directory.</summary>
public class StoreFixture : WebApplicationFactory<Program>
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "iw4madmin-store-tests", Guid.NewGuid().ToString("N"));

    public StoreFixture() => ClientOptions.BaseAddress = new Uri("https://localhost");

    protected virtual string Environment => "Development";

    public AccountService Accounts => Services.GetRequiredService<AccountService>();
    public ListingService Listings => Services.GetRequiredService<ListingService>();
    public CatalogService Catalog => Services.GetRequiredService<CatalogService>();

    protected override void ConfigureWebHost(IWebHostBuilder builder) => builder
        .UseEnvironment(Environment).UseSetting("Store:DataPath", _data);

    public LegacyClient Instance(string id, string? subscriptionId) => new(
        RestService.For<IMasterApi>(new HttpClient(new MasterRedirect(Server.CreateHandler()))
        {
            BaseAddress = new Uri("https://master.example")
        }), id, subscriptionId);

    public Task<Account> SignInAsync(string? verifiedEmail, string? discordId = null) =>
        Accounts.SignInAsync(discordId ?? Guid.NewGuid().ToString(), "Someone", verifiedEmail, default);

    public async Task<Actor> NewActorAsync(bool isAdmin = false) => new((await SignInAsync(null)).Id, isAdmin);

    public Task<PluginRelease> UploadAsync(Actor actor, int id, byte[] content, string fileName = "a.js", string version = "1.0") =>
        Listings.AddReleaseAsync(actor, id, fileName, new MemoryStream(content), version, null, default);

    public static ListingDetails NewDetails() =>
        new() { Name = "Test", Slug = $"p-{Guid.NewGuid():N}", Summary = "Summary" };

    /// <summary>A plugin published by an admin.</summary>
    public async Task<int> AddPluginAsync(string fileName, byte[] content)
    {
        var admin = await NewActorAsync(isAdmin: true);
        var id = await Listings.CreateAsync(admin, NewDetails());
        await UploadAsync(admin, id, content, fileName);
        await Listings.SubmitAsync(admin, id);
        return id;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, true);
        }
    }
}
