using System.Net;
using IW4MAdmin.Store.Data;
using IW4MAdmin.Store.Services;

namespace IW4MAdmin.Store.Tests;

public class ListingTests(ProductionFixture store) : IClassFixture<ProductionFixture>
{
    private static readonly byte[] File1 = "one"u8.ToArray();
    private static readonly byte[] File2 = "two"u8.ToArray();

    private async Task<PluginStatus> StatusAsync(int id) =>
        (await store.Listings.GetAsync(await store.NewActorAsync(isAdmin: true), id))!.Status;

    [Fact]
    public async Task New_listing_is_only_public_after_an_admin_approves_it()
    {
        var author = await store.NewActorAsync();
        var admin = await store.NewActorAsync(isAdmin: true);
        var id = await store.Listings.CreateAsync(author, StoreFixture.NewDetails());
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.SubmitAsync(author, id));

        var release = await store.UploadAsync(author, id, File1);
        await store.Listings.SubmitAsync(author, id);
        Assert.Equal(PluginStatus.InReview, await StatusAsync(id));
        Assert.DoesNotContain(await store.Catalog.ListAsync(null), p => p.Id == id);
        await Assert.ThrowsAsync<StoreException>(() => store.Catalog.SubscribeAsync(author.AccountId, id));

        await store.Listings.ApproveAsync(admin, id, release.Id);
        Assert.Contains(await store.Catalog.ListAsync(null), p => p.Id == id);
    }

    [Fact]
    public async Task Author_cannot_swap_the_file_during_review_or_under_an_approval()
    {
        var author = await store.NewActorAsync();
        var admin = await store.NewActorAsync(isAdmin: true);
        var id = await store.Listings.CreateAsync(author, StoreFixture.NewDetails());
        var reviewed = await store.UploadAsync(author, id, File1);
        await store.Listings.SubmitAsync(author, id);

        await Assert.ThrowsAsync<StoreException>(() => store.UploadAsync(author, id, File2));
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.UpdateAsync(author, id, StoreFixture.NewDetails()));

        await store.Listings.WithdrawAsync(author, id);
        await store.UploadAsync(author, id, File2);
        await store.Listings.SubmitAsync(author, id);
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.ApproveAsync(admin, id, reviewed.Id));
        Assert.Equal(PluginStatus.InReview, await StatusAsync(id));
    }

    [Fact]
    public async Task Authors_cannot_moderate_or_touch_other_peoples_listings()
    {
        var author = await store.NewActorAsync();
        var stranger = await store.NewActorAsync();
        var id = await store.Listings.CreateAsync(author, StoreFixture.NewDetails());
        var release = await store.UploadAsync(author, id, File1);

        Assert.Null(await store.Listings.GetAsync(stranger, id));
        Assert.Null(await store.Listings.GetReleaseAsync(stranger, release.Id));
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.UpdateAsync(stranger, id, StoreFixture.NewDetails()));
        await Assert.ThrowsAsync<StoreException>(() => store.UploadAsync(stranger, id, File2));
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.SubmitAsync(stranger, id));
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.DeleteAsync(stranger, id));

        await store.Listings.SubmitAsync(author, id);
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.WithdrawAsync(stranger, id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.Listings.ApproveAsync(author, id, release.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.Listings.RejectAsync(author, id, "x"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.Listings.SuspendAsync(author, id, "x"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.Listings.ReinstateAsync(author, id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.Listings.ListAllAsync(author));
    }

    [Fact]
    public async Task Rejected_can_be_fixed_and_suspended_is_locked()
    {
        var author = await store.NewActorAsync();
        var admin = await store.NewActorAsync(isAdmin: true);
        var id = await store.Listings.CreateAsync(author, StoreFixture.NewDetails());
        await store.UploadAsync(author, id, File1);
        await store.Listings.SubmitAsync(author, id);
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.RejectAsync(admin, id, " "));
        await store.Listings.RejectAsync(admin, id, "Rename it");
        Assert.Equal("Rename it", (await store.Listings.GetAsync(author, id))!.ReviewNote);

        var fixedRelease = await store.UploadAsync(author, id, File2);
        await store.Listings.SubmitAsync(author, id);
        await store.Listings.ApproveAsync(admin, id, fixedRelease.Id);
        await store.Listings.SuspendAsync(admin, id, "Abusive");

        Assert.DoesNotContain(await store.Catalog.ListAsync(null), p => p.Id == id);
        await Assert.ThrowsAsync<StoreException>(() => store.UploadAsync(author, id, File1));
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.SetListedAsync(author, id, true));
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.SubmitAsync(author, id));
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.DeleteAsync(author, id));
        await store.Listings.DeleteAsync(admin, id);
        Assert.Null(await store.Listings.GetAsync(admin, id));
    }

    [Fact]
    public async Task Unapproved_listings_and_old_files_are_limited()
    {
        var author = await store.NewActorAsync();
        var id = 0;
        for (var i = 0; i < ListingService.MaxUnapprovedListings; i++)
        {
            id = await store.Listings.CreateAsync(author, StoreFixture.NewDetails());
        }

        await Assert.ThrowsAsync<StoreException>(() => store.Listings.CreateAsync(author, StoreFixture.NewDetails()));
        await store.UploadAsync(author, id, File1);
        await store.UploadAsync(author, id, File2);
        Assert.Single((await store.Listings.GetAsync(author, id))!.Releases);

        var admin = await store.NewActorAsync(isAdmin: true);
        var published = await store.AddPluginAsync("a.js", File1);
        for (var i = 0; i < 12; i++)
        {
            await store.UploadAsync(admin, published, File2);
        }

        Assert.Equal(10, (await store.Listings.GetAsync(admin, published))!.Releases.Count);
    }

    /// <summary>A listing by an ordinary author that an admin has approved.</summary>
    private async Task<(Auth.Actor Author, Auth.Actor Admin, int Id, int ReleaseId)> ApprovedAsync()
    {
        var author = await store.NewActorAsync();
        var admin = await store.NewActorAsync(isAdmin: true);
        var id = await store.Listings.CreateAsync(author, StoreFixture.NewDetails());
        var release = await store.UploadAsync(author, id, File1);
        await store.Listings.SubmitAsync(author, id);
        await store.Listings.ApproveAsync(admin, id, release.Id);
        return (author, admin, id, release.Id);
    }

    private async Task<string> SentAsync(int id)
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        await store.Catalog.SubscribeAsync((await store.SignInAsync(email)).Id, id);
        return System.Text.Encoding.UTF8.GetString(Assert.Single(await store.Instance("i", email).StartAsync()).Bytes);
    }

    [Fact]
    public async Task Updates_reach_servers_and_the_store_only_once_approved()
    {
        var (author, admin, id, _) = await ApprovedAsync();
        await store.UploadAsync(author, id, File2, version: "2.0");
        var details = StoreFixture.NewDetails();
        details.Name = "Renamed";
        await store.Listings.UpdateAsync(author, id, details);

        Assert.Equal("one", await SentAsync(id));
        Assert.Equal(("Test", "1.0"), (await store.Catalog.ListAsync(null)).Where(p => p.Id == id).Select(p => (p.Name, p.Version)).Single());
        Assert.True((await store.Listings.ListAllAsync(admin)).Single(l => l.Id == id).NeedsReview);

        var before = (await store.Listings.GetAsync(admin, id))!;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.Listings.ApproveUpdateAsync(author, id, before.Update!.Revision));
        await store.Listings.ApproveUpdateAsync(admin, id, before.Update!.Revision);

        Assert.Equal("two", await SentAsync(id));
        var after = (await store.Listings.GetAsync(admin, id))!;
        Assert.Equal(("Renamed", before.Slug), (after.Name, after.Slug));
        Assert.Null(after.Update);
    }

    [Fact]
    public async Task Approval_only_covers_the_revision_the_admin_saw()
    {
        var (author, admin, id, _) = await ApprovedAsync();
        await store.UploadAsync(author, id, File2);
        var seen = (await store.Listings.GetAsync(admin, id))!.Update!.Revision;
        await store.UploadAsync(author, id, "three"u8.ToArray());

        await Assert.ThrowsAsync<StoreException>(() => store.Listings.ApproveUpdateAsync(admin, id, seen));
        Assert.Equal("one", await SentAsync(id));
        Assert.Equal(2, (await store.Listings.GetAsync(admin, id))!.Releases.Count); // the replaced upload is gone
    }

    [Fact]
    public async Task Rejected_update_leaves_the_live_version_and_can_be_retried_or_discarded()
    {
        var (author, admin, id, first) = await ApprovedAsync();
        var bad = await store.UploadAsync(author, id, File2);
        var revision = (await store.Listings.GetAsync(admin, id))!.Update!.Revision;
        await store.Listings.RejectUpdateAsync(admin, id, revision, "No");

        await Assert.ThrowsAsync<StoreException>(() => store.Listings.ApproveUpdateAsync(admin, id, revision));
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.SetCurrentReleaseAsync(author, id, bad.Id));
        Assert.Equal("one", await SentAsync(id));

        await store.UploadAsync(author, id, "three"u8.ToArray());
        var retried = (await store.Listings.GetAsync(author, id))!.Update!;
        Assert.False(retried.IsRejected);
        Assert.Null(retried.ReviewNote);

        await store.Listings.DiscardUpdateAsync(author, id);
        Assert.Equal([first], (await store.Listings.GetAsync(author, id))!.Releases.Select(r => r.Id));
    }

    [Fact]
    public async Task Author_can_go_back_to_an_approved_release_without_review()
    {
        var (author, admin, id, first) = await ApprovedAsync();
        await store.UploadAsync(author, id, File2);
        await store.Listings.ApproveUpdateAsync(admin, id, (await store.Listings.GetAsync(admin, id))!.Update!.Revision);
        await store.Listings.SetCurrentReleaseAsync(author, id, first);
        Assert.Equal("one", await SentAsync(id));
    }

    [Fact]
    public async Task Scripts_are_sent_only_to_servers_that_can_load_them_and_can_be_downloaded()
    {
        var id = await store.AddPluginAsync("MyScript.cs", File1);
        var slug = (await store.Catalog.ListAsync(null)).Single(p => p.Id == id).Slug;
        var account = await store.SignInAsync($"{Guid.NewGuid():N}@example.com");
        await store.Catalog.SubscribeAsync(account.Id, id);
        async Task<bool> LoadsScripts() => (await store.Accounts.GetAsync(account.Id))!.Instances.Single().LoadsScripts;

        Assert.Empty(await store.Instance("i", account.VerifiedEmail).StartAsync());
        Assert.False(await LoadsScripts());

        var request = new HttpRequestMessage(HttpMethod.Get,
            $"/plugin_subscriptions?instance_id=i&subscription_id={account.VerifiedEmail}");
        request.Headers.Add("X-Plugin-Capabilities", "Other, CSharpScript");
        var json = await (await store.CreateClient().SendAsync(request)).Content.ReadAsStringAsync();
        Assert.EndsWith(@""",""type"":2,""name"":""MyScript.cs""}]", json);
        Assert.True(await LoadsScripts());

        var response = await store.CreateClient().GetAsync($"/plugins/{slug}/download");
        Assert.Equal(File1, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("MyScript.cs", response.Content.Headers.ContentDisposition!.FileName);

        var admin = await store.NewActorAsync(isAdmin: true);
        await Assert.ThrowsAsync<StoreException>(() => store.UploadAsync(admin, id, File1, "a.js"));
        await store.Listings.SuspendAsync(admin, id, "x");
        Assert.Equal(HttpStatusCode.NotFound, (await store.CreateClient().GetAsync($"/plugins/{slug}/download")).StatusCode);

        var fetched = await store.AddPluginAsync("a.js", File1);
        var fetchedSlug = (await store.Catalog.ListAsync(null)).Single(p => p.Id == fetched).Slug;
        Assert.Equal(HttpStatusCode.NotFound, (await store.CreateClient().GetAsync($"/plugins/{fetchedSlug}/download")).StatusCode);
    }

    [Theory]
    [InlineData("My Cool_Plugin!", "Test", "my-cool-plugin")]
    [InlineData("  --Already-fine-- ", "Test", "already-fine")]
    [InlineData("Zoë's VPN+", "Test", "zoes-vpn")]
    [InlineData("", "Named After Me 2", "named-after-me-2")]
    [InlineData(null, "And Me", "and-me")]
    public async Task Web_address_is_tidied_up_or_taken_from_the_name(string? typed, string name, string expected)
    {
        var admin = await store.NewActorAsync(isAdmin: true);
        var id = await store.Listings.CreateAsync(admin, new ListingDetails { Name = name, Slug = typed!, Summary = "x" });
        Assert.Equal(expected, (await store.Listings.GetAsync(admin, id))!.Slug);

        await Assert.ThrowsAsync<StoreException>(() => store.Listings.CreateAsync(admin,
            new ListingDetails { Name = "Other", Slug = expected.ToUpperInvariant(), Summary = "x" })); // taken
        await Assert.ThrowsAsync<StoreException>(() => store.Listings.CreateAsync(admin,
            new ListingDetails { Name = "Other", Slug = new string('a', 61), Summary = "x" }));
    }

    [Fact]
    public async Task Author_name_cannot_be_faked()
    {
        var author = await store.NewActorAsync();
        var details = StoreFixture.NewDetails();
        details.Author = "RaidMax";
        var id = await store.Listings.CreateAsync(author, details);
        Assert.Equal("", (await store.Listings.GetAsync(author, id))!.Author);
        Assert.Equal("Someone", Assert.Single(await store.Listings.ListOwnAsync(author)).Author);

        await store.Listings.UpdateAsync(await store.NewActorAsync(isAdmin: true), id, details);
        Assert.Equal("RaidMax", (await store.Listings.GetAsync(author, id))!.Author);
    }

    [Fact]
    public async Task Uploads_stop_at_the_size_limit()
    {
        var author = await store.NewActorAsync();
        var id = await store.Listings.CreateAsync(author, StoreFixture.NewDetails());
        async Task Upload(long size) => await store.Listings.AddReleaseAsync(author, id, "a.js", new Zeros(size), "1", null, default);

        await Upload(ContentStore.MaxBytes);
        var error = await Assert.ThrowsAsync<StoreException>(() => Upload(ContentStore.MaxBytes + 1));
        Assert.Contains("95 MB", error.Message);
    }

    [Fact]
    public async Task Release_file_is_only_served_to_its_author_and_admins()
    {
        var author = await store.SignInWithDiscordAsync("50", "a50@example.com", true);
        var stranger = await store.SignInWithDiscordAsync("51", "a51@example.com", true);
        var admin = await store.SignInWithDiscordAsync("1", "admin@example.com", true);
        var actor = new Auth.Actor((await store.SignInAsync("a50@example.com", "50")).Id, false);
        var id = await store.Listings.CreateAsync(actor, StoreFixture.NewDetails());
        var url = $"/publish/releases/{(await store.UploadAsync(actor, id, File1)).Id}/file";

        Assert.Equal(File1, await author.GetByteArrayAsync(url));
        Assert.Equal(File1, await admin.GetByteArrayAsync(url));
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/publish/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/publish/{id}")).StatusCode);
    }

    private class Zeros(long length) : Stream
    {
        private long _left = length;
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, _left);
            _left -= read;
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
