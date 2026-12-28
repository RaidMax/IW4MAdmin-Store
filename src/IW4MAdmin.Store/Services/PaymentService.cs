using IW4MAdmin.Store.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Stripe;
using Stripe.Checkout;
using License = IW4MAdmin.Store.Data.License;
using Subscription = IW4MAdmin.Store.Data.Subscription;

namespace IW4MAdmin.Store.Services;

/// <summary>
/// Selling plugins through Stripe Connect with direct charges: every seller has their own Stripe account, buyers pay into
/// it, and refunds, disputes, Stripe's fees and tax are the seller's. The store never holds money, only its share if any.
/// <para>
/// Sellers fully control their Stripe account, so nothing in it is proof of anything about someone else's plugin. Only
/// checkouts the store itself started count, and they're found by the ids saved then, never by what an event says.
/// Events only say what to look at: the current state is always read from Stripe, so their order doesn't matter.
/// </para>
/// </summary>
public class PaymentService(
    IDbContextFactory<StoreDbContext> contextFactory,
    IStripeClient stripe,
    IOptions<StoreOptions> options,
    TimeProvider time,
    ILogger<PaymentService> logger)
{
    // one at a time, so an older answer from Stripe can't overwrite a newer one
    private readonly SemaphoreSlim _syncing = new(1);
    private readonly StripeClient _stripe = (StripeClient)stripe;

    public bool IsEnabled => !string.IsNullOrWhiteSpace(options.Value.StripeSecretKey);
    public bool CanReadEvents => IsEnabled && !string.IsNullOrWhiteSpace(options.Value.StripeWebhookSecret);
    public bool IsTestMode => IsEnabled && options.Value.StripeSecretKey!.Contains("_test_");

    /// <summary>Where Stripe offers accounts to sellers. It's the one thing Stripe wants to know before its own form.</summary>
    public static readonly (string Code, string Name)[] Countries =
    [
        ("AU", "Australia"), ("AT", "Austria"), ("BE", "Belgium"), ("BG", "Bulgaria"), ("CA", "Canada"), ("HR", "Croatia"),
        ("CY", "Cyprus"), ("CZ", "Czech Republic"), ("DK", "Denmark"), ("EE", "Estonia"), ("FI", "Finland"), ("FR", "France"),
        ("DE", "Germany"), ("GR", "Greece"), ("HK", "Hong Kong"), ("HU", "Hungary"), ("IE", "Ireland"), ("IT", "Italy"),
        ("JP", "Japan"), ("LV", "Latvia"), ("LI", "Liechtenstein"), ("LT", "Lithuania"), ("LU", "Luxembourg"), ("MT", "Malta"),
        ("NL", "Netherlands"), ("NZ", "New Zealand"), ("NO", "Norway"), ("PL", "Poland"), ("PT", "Portugal"), ("RO", "Romania"),
        ("SG", "Singapore"), ("SK", "Slovakia"), ("SI", "Slovenia"), ("ES", "Spain"), ("SE", "Sweden"), ("CH", "Switzerland"),
        ("GB", "United Kingdom"), ("US", "United States")
    ];

    /// <summary>Creates the seller's Stripe account if needed. Returns the page at Stripe where they fill in the rest.</summary>
    public Task<string> StartSellingAsync(Guid accountId, string? country, string storeUrl) => AskStripeAsync(async () =>
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        var account = await db.Accounts.FirstAsync(a => a.Id == accountId);
        if (account.StripeAccountId is null)
        {
            if (Countries.All(c => c.Code != country))
            {
                throw new StoreException("Choose the country you live in, or where your business is registered.");
            }

            var created = await _stripe.V2.Core.Accounts.CreateAsync(new Stripe.V2.Core.AccountCreateOptions
            {
                DisplayName = account.DisplayName,
                ContactEmail = account.VerifiedEmail,
                Dashboard = "full",
                Identity = new Stripe.V2.Core.AccountCreateIdentityOptions { Country = country!.ToLowerInvariant() },
                Configuration = new Stripe.V2.Core.AccountCreateConfigurationOptions
                {
                    Merchant = new Stripe.V2.Core.AccountCreateConfigurationMerchantOptions
                    {
                        Capabilities = new Stripe.V2.Core.AccountCreateConfigurationMerchantCapabilitiesOptions
                        {
                            CardPayments = new Stripe.V2.Core.AccountCreateConfigurationMerchantCapabilitiesCardPaymentsOptions
                            {
                                Requested = true
                            }
                        }
                    }
                },
                Defaults = new Stripe.V2.Core.AccountCreateDefaultsOptions
                {
                    // can't be changed later: this is what makes the seller, not the store, answer for their sales
                    Responsibilities = new Stripe.V2.Core.AccountCreateDefaultsResponsibilitiesOptions
                    {
                        FeesCollector = "stripe", LossesCollector = "stripe"
                    }
                }
            });
            account.StripeAccountId = created.Id;
            await db.SaveChangesAsync();
        }

        var page = $"{storeUrl}/publish/payments";
        var link = await _stripe.V2.Core.AccountLinks.CreateAsync(new Stripe.V2.Core.AccountLinkCreateOptions
        {
            Account = account.StripeAccountId,
            UseCase = new Stripe.V2.Core.AccountLinkCreateUseCaseOptions
            {
                Type = "account_onboarding",
                AccountOnboarding = new Stripe.V2.Core.AccountLinkCreateUseCaseAccountOnboardingOptions
                {
                    ReturnUrl = page, RefreshUrl = page
                }
            }
        });
        return link.Url;
    });

    /// <summary>Asks Stripe whether a seller can take payments by now.</summary>
    public Task RefreshSellerAsync(string stripeAccountId) => AskStripeAsync(async () =>
    {
        var account = await _stripe.V2.Core.Accounts.GetAsync(stripeAccountId,
            new Stripe.V2.Core.AccountGetOptions { Include = ["configuration.merchant"] });
        var canSell = account.Configuration?.Merchant?.Capabilities?.CardPayments?.Status == "active";
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.Accounts.Where(a => a.StripeAccountId == stripeAccountId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.CanSell, canSell));
    });

    /// <summary>Returns the page at Stripe where the buyer pays.</summary>
    public Task<string> StartCheckoutAsync(Guid accountId, int pluginId, string storeUrl) => AskStripeAsync(async () =>
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        var plugin = await db.Plugins.AsNoTracking().Include(p => p.Owner)
            .FirstOrDefaultAsync(p => p.Id == pluginId && p.Status == PluginStatus.Published);
        if (plugin?.Price is not { } price || plugin.Owner is not { CanSell: true, StripeAccountId: { } seller })
        {
            throw new StoreException("This plugin can't be bought right now.");
        }

        if (plugin.OwnerId == accountId)
        {
            throw new StoreException("You don't need a licence for your own plugin.");
        }

        // someone who went back and tries again mustn't be able to pay twice
        foreach (var earlier in await db.Licenses.AsNoTracking().Where(l => l.AccountId == accountId &&
                     l.PluginId == pluginId && l.State == LicenseState.Pending).ToListAsync())
        {
            await CloseCheckoutAsync(earlier);
        }

        var licenses = await db.Licenses.AsNoTracking()
            .Where(l => l.AccountId == accountId && l.PluginId == pluginId).ToListAsync();
        if (licenses.Any(l => l.State == LicenseState.Active))
        {
            throw new StoreException("You already have a licence for this plugin. It's under My subscriptions.");
        }

        if (licenses.Any(l => l.State == LicenseState.Pending))
        {
            throw new StoreException("Your payment for this plugin is still being processed.");
        }

        var fee = Math.Clamp(options.Value.StoreFeePercent, 0, 100);
        var session = await _stripe.V1.Checkout.Sessions.CreateAsync(new SessionCreateOptions
        {
            Mode = price.IsRecurring ? "subscription" : "payment",
            LineItems =
            [
                new SessionLineItemOptions
                {
                    Quantity = 1,
                    PriceData = new SessionLineItemPriceDataOptions
                    {
                        Currency = price.Currency.ToLowerInvariant(), UnitAmount = price.Amount,
                        ProductData = new SessionLineItemPriceDataProductDataOptions { Name = plugin.Name },
                        Recurring = price.IsRecurring
                            ? new SessionLineItemPriceDataRecurringOptions
                            {
                                Interval = price.Billing == BillingPeriod.Year ? "year" : "month"
                            }
                            : null
                    }
                }
            ],
            PaymentIntentData = !price.IsRecurring && fee > 0
                ? new SessionPaymentIntentDataOptions { ApplicationFeeAmount = (long)(price.Amount * fee / 100) }
                : null,
            SubscriptionData = price.IsRecurring && fee > 0
                ? new SessionSubscriptionDataOptions { ApplicationFeePercent = fee }
                : null,
            SuccessUrl = $"{storeUrl}{StorePayments.CompletePath}?session_id={{CHECKOUT_SESSION_ID}}",
            CancelUrl = $"{storeUrl}/?plugin={plugin.Slug}"
        }, new RequestOptions
        {
            StripeAccount = seller,
            // a double click gets the same page twice instead of two payments
            IdempotencyKey = $"checkout-{accountId:N}-{pluginId}-{licenses.Select(l => l.Id).DefaultIfEmpty().Max()}-{price}-{fee}"
                .Replace("£", "GBP").Replace("€", "EUR").Replace(' ', '-')
        });

        if (!await db.Licenses.AnyAsync(l => l.CheckoutSessionId == session.Id))
        {
            db.Licenses.Add(new License
            {
                AccountId = accountId, PluginId = pluginId, State = LicenseState.Pending,
                Kind = price.IsRecurring ? LicenseKind.Subscribed : LicenseKind.Purchased,
                StripeAccountId = seller, CheckoutSessionId = session.Id, CreatedAt = time.GetUtcNow().UtcDateTime
            });
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException) when (IsSaved(session.Id))
            {
                // the other half of the double click was faster
            }
        }

        return session.Url;
    });

    private bool IsSaved(string sessionId)
    {
        using var db = contextFactory.CreateDbContext();
        return db.Licenses.Any(l => l.CheckoutSessionId == sessionId);
    }

    /// <summary>Makes sure an earlier checkout can't be paid any more, unless that already happened.</summary>
    private async Task CloseCheckoutAsync(License license)
    {
        var seller = new RequestOptions { StripeAccount = license.StripeAccountId };
        if ((await _stripe.V1.Checkout.Sessions.GetAsync(license.CheckoutSessionId, requestOptions: seller)).Status == "open")
        {
            try
            {
                await _stripe.V1.Checkout.Sessions.ExpireAsync(license.CheckoutSessionId, requestOptions: seller);
            }
            catch (StripeException ex)
            {
                // most likely paid or expired in this very moment; what Stripe says next decides
                logger.LogInformation(ex, "Could not close checkout {Session}", license.CheckoutSessionId);
            }
        }

        await SyncCheckoutAsync(license.CheckoutSessionId!);
    }

    /// <summary>Activates the licence if its checkout was paid. True when it's active now.</summary>
    public Task<bool> SyncCheckoutAsync(string sessionId, bool paymentFailed = false) => SyncAsync(
        l => l.CheckoutSessionId == sessionId, async (db, license) =>
        {
            if (license.State != LicenseState.Pending)
            {
                return;
            }

            var seller = new RequestOptions { StripeAccount = license.StripeAccountId };
            var session = await _stripe.V1.Checkout.Sessions.GetAsync(sessionId, requestOptions: seller);
            if (session.Status == "expired" || paymentFailed && session.PaymentStatus == "unpaid")
            {
                license.State = LicenseState.Ended;
                return;
            }

            if (session.Status != "complete" || session.PaymentStatus == "unpaid")
            {
                return; // some ways to pay take days
            }

            license.PaymentIntentId = session.PaymentIntentId;
            license.StripeSubscriptionId = session.SubscriptionId;
            license.CustomerId = session.CustomerId;
            await UpdateFromStripeAsync(license);

            // buying it means wanting it, so save them the second click
            if (license.State == LicenseState.Active && !await db.Subscriptions.AnyAsync(s =>
                    s.AccountId == license.AccountId && s.PluginId == license.PluginId))
            {
                db.Subscriptions.Add(new Subscription
                {
                    AccountId = license.AccountId, PluginId = license.PluginId, SubscribedAt = time.GetUtcNow().UtcDateTime
                });
            }
        });

    public Task SyncSubscriptionAsync(string subscriptionId) =>
        SyncAsync(l => l.StripeSubscriptionId == subscriptionId, (_, license) => UpdateFromStripeAsync(license));

    /// <summary>After a refund or dispute.</summary>
    public Task SyncPaymentAsync(string paymentIntentId) =>
        SyncAsync(l => l.PaymentIntentId == paymentIntentId && l.Kind == LicenseKind.Purchased,
            (_, license) => UpdateFromStripeAsync(license));

    private async Task<bool> SyncAsync(System.Linq.Expressions.Expression<Func<License, bool>> filter,
        Func<StoreDbContext, License, Task> update)
    {
        await _syncing.WaitAsync();
        try
        {
            await using var db = await contextFactory.CreateDbContextAsync();
            if (await db.Licenses.FirstOrDefaultAsync(filter) is not { } license)
            {
                return false; // something else the seller sells
            }

            await update(db, license);
            await db.SaveChangesAsync();
            return license.State == LicenseState.Active;
        }
        finally
        {
            _syncing.Release();
        }
    }

    private async Task UpdateFromStripeAsync(License license)
    {
        var seller = new RequestOptions { StripeAccount = license.StripeAccountId };
        if (license.Kind == LicenseKind.Subscribed)
        {
            var subscription = await _stripe.V1.Subscriptions.GetAsync(license.StripeSubscriptionId, requestOptions: seller);
            // past_due keeps working while Stripe tries the card again; it then becomes canceled or unpaid
            license.State = subscription.Status is "active" or "trialing" or "past_due" ? LicenseState.Active : LicenseState.Ended;
            license.IsPastDue = subscription.Status == "past_due";
            license.IsCancelled = subscription.CancelAtPeriodEnd || subscription.CancelAt is not null;
            license.PeriodEndsAt = subscription.CancelAt ?? subscription.Items?.Data.FirstOrDefault()?.CurrentPeriodEnd;
            return;
        }

        var payment = await _stripe.V1.PaymentIntents.GetAsync(license.PaymentIntentId,
            new PaymentIntentGetOptions { Expand = ["latest_charge"] }, seller);
        var disputes = await _stripe.V1.Disputes.ListAsync(
            new DisputeListOptions { PaymentIntent = license.PaymentIntentId }, seller);
        // the other states are questions from the bank, or disputes the seller won
        var tookMoneyBack = payment.LatestCharge?.Refunded is true ||
                            disputes.Any(d => d.Status is "needs_response" or "under_review" or "lost");
        license.State = tookMoneyBack ? LicenseState.Ended : LicenseState.Active;
    }

    /// <summary>Returns the page at Stripe where a buyer cancels, changes their card and finds invoices.</summary>
    public Task<string> OpenBillingAsync(Guid accountId, int licenseId, string storeUrl) => AskStripeAsync(async () =>
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        var license = await db.Licenses.AsNoTracking().FirstOrDefaultAsync(l => l.Id == licenseId && l.AccountId == accountId &&
                          l.Kind == LicenseKind.Subscribed && l.CustomerId != null)
                      ?? throw new StoreException("That subscription doesn't exist.");
        var seller = await db.Accounts.FirstOrDefaultAsync(a => a.StripeAccountId == license.StripeAccountId)
                     ?? throw new StoreException("The seller disconnected from the store. Ask them to cancel your subscription.");
        var request = new RequestOptions { StripeAccount = license.StripeAccountId };
        if (seller.StripePortalId is null)
        {
            var portal = await _stripe.V1.BillingPortal.Configurations.CreateAsync(new Stripe.BillingPortal.ConfigurationCreateOptions
            {
                Features = new Stripe.BillingPortal.ConfigurationFeaturesOptions
                {
                    InvoiceHistory = new Stripe.BillingPortal.ConfigurationFeaturesInvoiceHistoryOptions { Enabled = true },
                    PaymentMethodUpdate = new Stripe.BillingPortal.ConfigurationFeaturesPaymentMethodUpdateOptions { Enabled = true },
                    SubscriptionCancel = new Stripe.BillingPortal.ConfigurationFeaturesSubscriptionCancelOptions
                    {
                        Enabled = true, Mode = "at_period_end"
                    }
                }
            }, request);
            seller.StripePortalId = portal.Id;
            await db.SaveChangesAsync();
        }

        var session = await _stripe.V1.BillingPortal.Sessions.CreateAsync(new Stripe.BillingPortal.SessionCreateOptions
        {
            Customer = license.CustomerId, Configuration = seller.StripePortalId, ReturnUrl = $"{storeUrl}/account"
        }, request);
        return session.Url;
    });

    /// <summary>Stops charging for plugins an admin suspended, and starts again for those that are back.</summary>
    public async Task PauseSuspendedAsync(CancellationToken token)
    {
        await using var db = await contextFactory.CreateDbContextAsync(token);
        var changed = await db.Licenses.Where(l => l.Kind == LicenseKind.Subscribed && l.State == LicenseState.Active &&
                                                   l.IsPaused != (l.Plugin.Status == PluginStatus.Suspended))
            .Select(l => new { l.Id, l.StripeSubscriptionId, l.StripeAccountId, Pause = !l.IsPaused }).ToListAsync(token);
        foreach (var license in changed)
        {
            try
            {
                var update = new SubscriptionUpdateOptions();
                if (license.Pause)
                {
                    update.PauseCollection = new SubscriptionPauseCollectionOptions { Behavior = "void" };
                }
                else
                {
                    update.AddExtraParam("pause_collection", ""); // how Stripe's API clears a value
                }

                await _stripe.V1.Subscriptions.UpdateAsync(license.StripeSubscriptionId, update,
                    new RequestOptions { StripeAccount = license.StripeAccountId }, token);
                await db.Licenses.Where(l => l.Id == license.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(l => l.IsPaused, license.Pause), token);
            }
            catch (StripeException ex)
            {
                logger.LogError(ex, "Could not {Action} payments for licence {LicenseId}", license.Pause ? "pause" : "resume", license.Id);
            }
        }
    }

    /// <summary>Null when it isn't really from Stripe.</summary>
    public Event? ReadEvent(string body, string? signature)
    {
        // with an empty secret anybody could sign
        if (!CanReadEvents || string.IsNullOrEmpty(signature))
        {
            return null;
        }

        try
        {
            // the version doesn't matter, because only ids are taken from the event
            return EventUtility.ConstructEvent(body, signature, options.Value.StripeWebhookSecret, throwOnApiVersionMismatch: false);
        }
        catch (StripeException ex)
        {
            logger.LogWarning("Refused a Stripe event: {Reason}", ex.Message);
            return null;
        }
    }

    /// <summary>When this throws, Stripe sends the event again later.</summary>
    public async Task HandleEventAsync(Event message)
    {
        switch (message.Type)
        {
            case EventTypes.CheckoutSessionCompleted or EventTypes.CheckoutSessionAsyncPaymentSucceeded or EventTypes.CheckoutSessionExpired
                when message.Data.Object is Session session:
                await SyncCheckoutAsync(session.Id);
                break;
            case EventTypes.CheckoutSessionAsyncPaymentFailed when message.Data.Object is Session session:
                await SyncCheckoutAsync(session.Id, paymentFailed: true);
                break;
            case EventTypes.CustomerSubscriptionUpdated or EventTypes.CustomerSubscriptionDeleted
                when message.Data.Object is Stripe.Subscription subscription:
                await SyncSubscriptionAsync(subscription.Id);
                break;
            case EventTypes.ChargeRefunded when message.Data.Object is Charge { PaymentIntentId: { } payment }:
                await SyncPaymentAsync(payment);
                break;
            case EventTypes.ChargeDisputeCreated or EventTypes.ChargeDisputeUpdated or EventTypes.ChargeDisputeClosed
                when message.Data.Object is Dispute { PaymentIntentId: { } payment }:
                await SyncPaymentAsync(payment);
                break;
            case EventTypes.AccountUpdated when await IsSellerAsync(message.Account):
                await RefreshSellerAsync(message.Account);
                break;
            case EventTypes.AccountApplicationDeauthorized:
                await DisconnectSellerAsync(message.Account);
                break;
        }
    }

    private async Task<bool> IsSellerAsync(string? stripeAccountId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return stripeAccountId is not null && await db.Accounts.AnyAsync(a => a.StripeAccountId == stripeAccountId);
    }

    private async Task DisconnectSellerAsync(string? stripeAccountId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        await db.Accounts.Where(a => a.StripeAccountId == stripeAccountId && stripeAccountId != null)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.StripeAccountId, (string?)null)
                .SetProperty(a => a.StripePortalId, (string?)null).SetProperty(a => a.CanSell, false));
    }

    private async Task<T> AskStripeAsync<T>(Func<Task<T>> ask)
    {
        if (!IsEnabled)
        {
            throw new StoreException("Payments aren't set up in this store yet.");
        }

        try
        {
            return await ask();
        }
        catch (Exception ex) when (ex is StripeException or HttpRequestException)
        {
            logger.LogError(ex, "Stripe refused a request");
            throw new StoreException("Stripe couldn't do that right now. Try again in a few minutes.");
        }
    }
}

/// <summary>Regularly calls <see cref="PaymentService.PauseSuspendedAsync"/>, so a failed attempt is made again.</summary>
public class SuspendedPluginBilling(PaymentService payments, ILogger<SuspendedPluginBilling> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!payments.IsEnabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await payments.PauseSuspendedAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not check for suspended plugins");
            }
        }
    }
}
