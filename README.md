# IW4MAdmin Store

Serves plugins to IW4MAdmin instances and lets their owners choose which ones they get. Replaces the ChargeBee-backed
store. .NET 10, Blazor static SSR, SQLite, Tailwind.

## How instances connect

Every IW4MAdmin since October 2020 makes this request once, when it starts:

    GET {master}/plugin_subscriptions?instance_id={Id}&subscription_id={SubscriptionId}
      -> 302 https://store.raidmax.org/plugin_subscriptions?...
      -> [{ "content": "<base64>", "type": 0, "name": "Plugin.dll" }]

`type` is 0 for a .dll, 1 for a .js, 2 for a .cs and 3 for a .zip bundle. `name` was added by this store; older
instances ignore it. `content` is AES-256-GCM encrypted with a key derived
from both query values. None of this can change, because deployed instances can't be updated.
`tests/.../LegacyClient.cs` holds a copy of the client code and the tests run against it.

`SubscriptionId` used to be the ChargeBee email, but the client never looks inside it. The store accepts two values:

| Value | How it is proven | Config change |
|---|---|---|
| Email address | Owner signs in with Discord, which confirms the address is verified | None |
| Store key (`IW4M-...`) | Random secret created on the account page, stored hashed | Once |

An email isn't secret: anyone who knows a subscriber's address can fetch what they subscribe to, as with the old
store. Owners can switch email matching off. Paid plugins are only sent to servers that use a store key.

### Builds from another pipeline

The subscription IDs in `Store__BuildIds` (comma-separated) don't belong to an account. They get
`{Store__BuildsPath}/{version}/{platform}/{Store__BuildFile}`, chosen by the request's `version` and `platform`, or the
file at the top of that folder when either is missing. The answer is one encrypted JSON string rather than an array, as
in the first store. Anyone who knows an ID can download the file, so keep the IDs out of this repository.

## Publishing and moderation

Anyone signed in can add a plugin under **Publish**. It stays private until an admin approves it. Files are uploaded to
and served by the store: .dll, .js, .cs or .zip bundles, up to 95 MB.

Admins are the Discord user IDs in `STORE_ADMINS`. Under **Manage store** they can download a submitted file, approve
it, send it back with a reason, edit any listing, or suspend one, which also stops it being sent to servers. Their own
plugins and changes don't need approval.

Updates are reviewed too, both files and text. The approved version stays live until an admin accepts the change, and
authors can go back to an earlier approved release at any time. Plugins run with full access to the server they're
installed on, and the automatic upload checks only confirm a file can load, not that it's safe.

Descriptions are Markdown. HTML in them is shown as text, only http(s) links work, and images become links.

**Script plugins (.cs)** need an IW4MAdmin that can load them from the store. Those send the header
`X-Plugin-Capabilities: CSharpScript`, and only they are sent type 2. For the rest, the account page says the server is
too old and the plugin's details offer the script as a download for the `Plugins` folder.

An author can have three unapproved listings at once. Unapproved listings keep one file, approved ones the last ten.

## API

Members can manage their own listings and upload releases at `/api/v1/listings`. `/publish/api` creates the key and documents
the endpoints. The rules are those of the Publish pages, because both use `ListingService`.

- The API key (`IW4MAPI-...`) isn't the store key: instances send that one in addresses, so it must not be able to publish.
- An account has at most one key, which can expire. Admins see when each was last used under **Manage store > API keys**, where
  they can revoke keys and block people from the API.
- The site's cookie doesn't work for the API, and the key doesn't work for the site.
- An admin's key only reaches their own listings and can't review anything. Their own changes go live without approval, as on
  the site, so an admin's key deserves extra care.

## Paid plugins

Authors can ask for a one-time payment or a monthly or yearly subscription. Payments use
[Stripe Connect](https://docs.stripe.com/connect/integration-recommendations) with direct charges: each author has their own
Stripe account, created under **Publish > Get paid**, and buyers pay into that. The author is the seller, so refunds, disputes,
Stripe's fees and tax are theirs, and the store never holds money. `STORE_FEE_PERCENT` is the store's share, 0 by default.

- A server gets a paid plugin if its account subscribed to it *and* has a licence, and connects with a store key.
- An owner can give anyone a free licence that lasts until they take it back. The plugin isn't added to that person's servers for
  them, because it could then run code there without being asked.
- Buyers cancel and change their card on a page at Stripe, opened from **My subscriptions**. Sellers refund in their Stripe dashboard.
- A full refund or a dispute ends a one-time licence. A subscription lasts until Stripe says it's cancelled or unpaid.
  Servers only ask for plugins when they start, so one that's running keeps a plugin until its next restart.
- While a plugin is suspended, its subscriptions aren't charged.
- Once published, a plugin can't switch between free and paid. New prices need approval and don't change existing subscriptions.

Sellers control their own Stripe account, so nothing in it proves anything about other people's plugins. `PaymentService` only
accepts checkouts the store started, and always asks Stripe for the current state instead of trusting what an event says.

Without `STRIPE_SECRET_KEY` the whole feature is hidden and every plugin is free. To turn it on:

1. Enable Connect in the store's Stripe account, for platforms whose sellers collect payments directly, with Stripe responsible for
   fees and losses.
2. Put a secret key in `STRIPE_SECRET_KEY`.
3. Add a webhook to `https://store.raidmax.org/stripe/webhook` with **Events from: Connected accounts**, and put its signing secret in
   `STRIPE_WEBHOOK_SECRET`. Events: `account.updated`, `account.application.deauthorized`, `charge.refunded`,
   `charge.dispute.created`, `charge.dispute.updated`, `charge.dispute.closed`, `checkout.session.completed`,
   `checkout.session.expired`, `checkout.session.async_payment_succeeded`, `checkout.session.async_payment_failed`,
   `customer.subscription.updated`, `customer.subscription.deleted`.

## Pages and forms

Every page is rendered on the server and every change is a form post, so there is no SignalR connection and the site
works without JavaScript. `blazor.web.js` only saves full page loads, and `dialog.js` makes the
plugin details (`?plugin=<slug>`) modal. Forms carry what the page showed, such as the
release an admin is approving, because the page is loaded again when it's posted.

## Run locally

    dotnet run --project src/IW4MAdmin.Store
    dotnet test

The first build downloads the pinned Tailwind CLI to `tools/tailwind` and checks its hash (`Tailwind.targets`).
In Development the sign-in page accepts any address without a password; `admin@example.com` is an admin.

## Deploy

1. Create a [Discord application](https://discord.com/developers/applications) with the redirect
   `https://store.raidmax.org/signin-discord`.
2. Copy `.env.example` to `.env` and fill it in. Discord user IDs come from **Copy User ID** with Developer Mode on.
3. `docker compose up -d --build`
4. Point the proxy for `store.raidmax.org` at `127.0.0.1:5002`. It must pass `Host` and `X-Forwarded-Proto`, and
   accept request bodies of 96 MB (`client_max_body_size 96m` in nginx). Master needs no change: it already redirects to that hostname.
5. Sign in and add your plugins under **Publish**.

Everything worth backing up is in the `store_data` volume: database, uploaded files and cookie keys.

### Automatic deploys

Every push to `main` is tested, built and installed by `.github/workflows/store.yml`, unless it only changes `.md` files.
On the server, `deploy/store-deploy.sh` backs up the data, switches version and goes back if the new one isn't healthy.

- The script is installed by hand as `/usr/local/sbin/store-deploy`, so changes to it here have no effect until it's copied.
- The user `store-deploy` logs in with a key that can only run that script.
- The repository secret `DEPLOY_KEY` holds the private key, and `DEPLOY_KNOWN_HOSTS` one line of `ssh-keyscan -t ed25519 <server>`.

## Database changes

    dotnet ef migrations add <Name> -p src/IW4MAdmin.Store -o Data/Migrations

Migrations are applied when the store starts.
