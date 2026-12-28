using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace IW4MAdmin.Store.Data;

public class StoreDbContext(DbContextOptions<StoreDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Plugin> Plugins => Set<Plugin>();
    public DbSet<PluginRelease> Releases => Set<PluginRelease>();
    public DbSet<ListingUpdate> Updates => Set<ListingUpdate>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<License> Licenses => Set<License>();
    public DbSet<Instance> Instances => Set<Instance>();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder) =>
        builder.Properties<DateTime>().HaveConversion<UtcConverter>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Account>().HasIndex(a => a.StoreKeyHash).IsUnique();
        model.Entity<Account>().HasIndex(a => a.ApiKeyHash).IsUnique();

        model.Entity<Account>().HasIndex(a => a.DiscordId).IsUnique();
        model.Entity<Account>().HasIndex(a => a.VerifiedEmail);

        model.Entity<Plugin>().HasIndex(p => p.Slug).IsUnique();
        model.Entity<Plugin>().HasIndex(p => p.Status);
        model.Entity<Plugin>().HasOne(p => p.Owner).WithMany()
            .HasForeignKey(p => p.OwnerId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<Plugin>().HasOne(p => p.CurrentRelease).WithMany()
            .HasForeignKey(p => p.CurrentReleaseId).OnDelete(DeleteBehavior.SetNull);
        model.Entity<PluginRelease>().HasOne(r => r.Plugin).WithMany(p => p.Releases)
            .HasForeignKey(r => r.PluginId);

        model.Entity<ListingUpdate>().HasKey(u => u.PluginId);
        model.Entity<ListingUpdate>().HasOne(u => u.Plugin).WithOne(p => p.Update)
            .HasForeignKey<ListingUpdate>(u => u.PluginId);
        model.Entity<ListingUpdate>().HasOne(u => u.Release).WithMany()
            .HasForeignKey(u => u.ReleaseId).OnDelete(DeleteBehavior.SetNull);

        model.Entity<Subscription>().HasKey(s => new { s.AccountId, s.PluginId });

        model.Entity<Account>().HasIndex(a => a.StripeAccountId).IsUnique();
        model.Entity<License>().HasIndex(l => new { l.PluginId, l.AccountId });
        model.Entity<License>().HasIndex(l => l.CheckoutSessionId).IsUnique();
        model.Entity<License>().HasIndex(l => l.PaymentIntentId);
        model.Entity<License>().HasIndex(l => l.StripeSubscriptionId);

        model.Entity<Instance>().HasIndex(i => new { i.AccountId, i.InstanceId }).IsUnique();
    }

    /// <summary>SQLite has no notion of kind; everything stored is UTC.</summary>
    private sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(
        v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
}
