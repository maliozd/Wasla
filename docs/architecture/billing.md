# Billing

## Purpose and scope

This document owns the provider-neutral billing boundary of Wasla Orders and its CentralDb persistence (WAS-147): which records exist, who owns them, which invariants the database enforces, and how the single iyzico adapter will plug in. Wasla bills its own SaaS fee to tenants; restaurant end-customer payments and Wasla POS payments are out of scope.

What exists today is the model, the store and the contracts. Nothing calls them yet: there is no iyzico client, hosted checkout, callback or webhook endpoint, entitlement enforcement or billing UI. Signup still ends in the Development payment simulator or a manual payment state, as [tenancy.md](tenancy.md#signup-and-checkout-access) describes. The follow-up work is listed under [Deferred work](#deferred-work).

## Schema ownership

CentralDb is the only store of Wasla subscription identity and SaaS billing state. Tenant databases hold restaurant operations only and receive no billing table, column or copy.

| Table | Owner of each row | Holds |
|-------|-------------------|-------|
| `BillingSubscriptions` | The `PendingRegistration` the checkout started from (required, unique), and after provisioning also the `Tenant` that registration became (unique when set) | One Wasla subscription: Wasla id, provider and environment, plan/period/price snapshot, state, provider references, concurrency revision |
| `BillingPayments` | Its `BillingSubscription` (required) | One provider-verified paid period: provider payment reference, period, charged amount and currency, verification time |
| `BillingPlanPrices` | Wasla (platform data, not a tenant's); each row records the Central Admin who set it | Wasla's authoritative price for one plan and billing period from an effective time: plan code, period, amount, currency, whether VAT is included, revision. A new price is a new row; a row nothing references may be corrected in place ([Correcting and superseding a price](#correcting-and-superseding-a-price)) |
| `BillingPlanPriceCorrections` | Wasla; each row records the Central Admin who made the correction | Append-only audit of in-place corrections: price id, resulting revision, admin, time, and the amount, currency, VAT choice and effective time before and after |

**Sources:** `src/Wasla.Domain/Entities/Central/BillingSubscription.cs`, `BillingPayment.cs`, `BillingPlanPrice.cs`, `BillingPlanPriceCorrection.cs`, `src/Wasla.Domain/Billing/`, `src/Wasla.Infrastructure/Persistence/Central/Configurations/Billing*Configuration.cs`, `src/Wasla.Infrastructure/Services/BillingSubscriptionStore.cs`, `BillingPlanPriceReferences.cs`.

### What is reused and what is not

| Existing concept | Use |
|------------------|-----|
| `PendingRegistration` | The subscription's origin and owner before a tenant exists. The plan code and billing period are copied from it; checkout may start only while it is `AwaitingPayment` or `PaymentFailed` and not expired |
| `Tenant` | Linked once the registration is provisioned and names that tenant (`LinkTenantAsync`) |
| `SubscriptionStatus` | The subscription state, extended with `Pending` (6) and `ReconciliationRequired` (7). `None` and `Trialing` stay tenant-level values that a billing subscription never holds |
| `WaslaPlanCodes`, `Monthly`/`Yearly` | The plan and period vocabulary of signup, and the key of `BillingPlanPrices` |
| `WaslaPlanCatalog` | Plan names, features, order and recommendation, and Enterprise's custom-pricing label (`Pricing.ContactSales`). It holds no price and no printer or device count ([Plans and packaging](#plans-and-packaging)) |
| `TenantMembership` | Not reused for billing. It requires a tenant (none exists during checkout), it is deleted with the tenant (billing evidence must survive) and it has no environment, provider references or price snapshot. It keeps its current role |
| `Tenant.SubscriptionStatus`, `Tenant.BillingPaymentStatus` | Unchanged. Provisioning sets `Trialing` and `Paid`; nothing reads them. Whether entitlement projects the billing state onto them is WAS-151 |

## States

| From | Allowed to |
|------|------------|
| `Pending` | `Active`, `Cancelled`, `Expired`, `ReconciliationRequired` |
| `Active` | `PastDue`, `Cancelled`, `Expired`, `ReconciliationRequired` |
| `PastDue` | `Active`, `Cancelled`, `Expired`, `ReconciliationRequired` |
| `Cancelled` | `Expired` |
| `ReconciliationRequired` | `Active`, `PastDue`, `Cancelled`, `Expired` |
| `Expired` | none (terminal) |

Source: `SubscriptionStatusTransitions`. Every other move, including any to `None`, `Trialing` or an undefined value, is refused and changes nothing.

- **Verified observations only.** A state comes from a server-side provider read or an authenticated provider event, with the time it was observed. Browser redirects and client values never set a state.
- **Ordering.** An observation older than the stored `StatusObservedAtUtc` is `Stale`. The same state seen later only moves that time forward, so a late older observation is still recognised. A different state at exactly the stored time is `Stale` too.
- **Provider reference.** `Active` and `PastDue` require a provider subscription reference (domain rule and check constraint).
- **Fail closed.** `IsVerifiedActive(now)` is true only when the subscription is `Active` **and** one of its verified payments covers `now`: a paid period is half-open, `[PeriodStartUtc, PeriodEndUtc)`. `Pending`, `PastDue`, `Cancelled`, `Expired` and `ReconciliationRequired` are false. A provider state the adapter cannot map is reported as `ReconciliationRequired`, which grants nothing and leaves only through a newer verified state. Grace periods and what each state means for login and features are WAS-151.
- **No single "current period".** Coverage is read from the payments, never from one stored period. So a paid period that starts in the future does not cover today, nor does one on the far side of an unpaid gap; and a later payment never hides an earlier period that still covers today (a period recorded out of order counts the same). `BillingSubscriptionView` carries every verified period that had not ended when it was read (`UnexpiredPaidPeriods`, `ReadAtUtc`), so a view evaluated a little later still sees an already-paid next period, and asking about a moment before `ReadAtUtc` is false.
- **Payments.** A verified payment must match the subscription's price snapshot and needs a provider reference; recording one does not change the subscription row. A payment reported late, even after expiry, is still recorded as evidence.
- **For WAS-151.** Entitlement asks `IsVerifiedActive` at the moment of the request (reading the view per request or within a short cache is fine: periods that had not ended are kept). Grace for `PastDue` or access until the end of a cancelled period are policy decisions WAS-151 adds on top, reading the same paid periods; they are not in this check.

## Plans and packaging

Product decisions of 2026-11-17 (no count limits) and 2027-01-02 (the three packages and what separates them, WAS-430). What the code does now is under [Current behavior](#current-behavior), and what is still open under [Known discrepancies](#known-discrepancies).

| | Starter | Pro | Enterprise |
|---|---|---|---|
| Price, VAT included | 599 TL a month, 5,990 TL a year | 999 TL a month, 9,990 TL a year | On request, no public price |
| Orders on one screen, Live Screen with sound, receipt printing, order history | Yes | Yes | Yes |
| Automatic approval | No | Yes | Yes |
| Reports: pages, Excel, CSV and PDF files, report emails | No | Yes | Yes |
| Menu and store management on the platform: prices, off sale, opening and closing the store | No | Yes | Yes |

**Add-ons** are the same for every package and paid monthly: the own order channel, its own domain, and the courier package. Nothing bills them yet; the two below are the ones that exist in code.

**The courier package** (Wasla Kurye, WAS-381) is an add-on of 399 TL a month, VAT included, separate from these plans: one package with everything in it, the live location included (owner, 2027-01-02). Nothing here bills it, and no code knows the price. `Tenants.CourierPackage` is set by a Central Admin, with no price, payment or subscription record. Later the business buys it itself in its panel (owner, 2026-12-28); that work has its own issue and calls the same operation, `ICourierPackageService`. See [../orders/couriers.md](../orders/couriers.md#the-package).

**The own order channel** (WAS-412) is an add-on of 599 TL a month, VAT included, separate from these plans as well. A restaurant opens it itself and pays nothing until its page is published (WAS-410). Nothing here bills it: no price, payment or subscription record. The amount is the constant `OwnChannelPrice.Monthly`, and the first payment that holds it is the next monthly one after the first publishing. A payment provider would take the place of `IOwnChannelPaymentStep`, which lets every request pass today and records `NotCollected`. See [../orders/own-channel.md](../orders/own-channel.md#the-charge).

### Approved target

- **Packages.** Starter and Pro, which a restaurant can choose itself, and Enterprise. There is no fourth package: Pro+ was withdrawn on 2027-01-02.
- **Order work is in every package.** Approving, rejecting, cancelling, [taking a sold-out product out of an order](../orders/lifecycle.md#taking-a-sold-out-product-out-of-an-order-was-375), refund answers, printing and history never ask for a package.
- **No printer or device count limit.** No package limits how many printers or active Print Bridge devices a tenant uses, and packages are not distinguished by such counts. The 1 / 3 / 10 / unlimited device tiers are retired.
- **Protections stay.** Device registration, device-token authentication, revocation, tenant isolation and abuse protections remain required. They are not commercial limits and are not removed with them.
- **Enterprise.** For businesses with more than one branch, with custom pricing and manual onboarding. It has no public price and no "starting from" amount, and no self-service signup or checkout. Enquiries go through contact and sales. In code it includes what Pro includes, nothing more.
- **Multi-branch is planned, not built.** A tenant is one restaurant location and nothing groups tenants ([tenancy.md](tenancy.md#future-multi-location-direction)). The offering needs technical discovery before it is designed. Until it is built, documentation and product text do not present it as operational.

### Current behavior

- **The record.** `Tenants.Package` (`TenantPackage`: Starter 1, Pro 2, Enterprise 3) says which package a business has. Its database default is Pro: every business that existed before WAS-430 is Pro, and so is a row the release before it inserts. `TenantMemberships.PlanCode` and the registration's plan code only say what the signup named; nothing decides by them.
- **How a business gets its package.**
  - Provisioning takes the registration's plan. A plan code no package has (a Pro+ registration made by the previous release after the migration) becomes Pro.
  - A pilot invitation is always Pro, and so is a tenant made with `add-tenant`.
  - A Central Admin changes it on the business's page (`POST /admin/restaurants/{id}/package`, `ITenantPackageService`). Every change adds a row to `TenantPackageChanges`: before, after, who and when. Going to Starter asks first and says that automatic approval stops. Buying a package in the panel comes later (WAS-151) and will call the same operation.
- **What a package includes** is said in one place, `TenantPackages.Includes` (`PackageFeature`: automatic approval, reports, platform management).
- **The check.** `IPackageGate` reads the package from CentralDb on every call and keeps nothing, so a change counts from the next request or Worker pass. A tenant that is missing, inactive or not on Orders has no package. Every entry asks it on the server:

| Part | Where it is asked | Without the package |
|---|---|---|
| Automatic approval | `OrderAutoApproveService`, the one way every order takes in Worker, Api and Web | The pending approval ends without a provider call; the order stays New and waits for a person |
| Its setting | `POST /orders/order-settings` with `autoApproveNewOrders` | 403, nothing saved. The other settings of that page save as before |
| Report pages, files and the report emails' settings | `[ReportsPackageRequired]` on `ReportsController` and `ReportMailController` | 403: a page address shows one calm page, a write gets no body |
| Report emails | `ReportMailRun`, before anything is noted or sent | A waiting email is withdrawn and no new one is noted |
| `GET /api/dashboard/report` | The action, before the filter is read | 403. The day's figures (`summary`, `today`) stay open |
| Menu and store screens and writes | `[PlatformManagementRequired]`, and again in `PlatformCommandService` and `PlatformBranchQuery` (`IPlatformManagementGate.CheckUseAsync`) | The same 403; nothing is recorded or sent |

- **Saved choices stay.** Automatic approval, report email settings and every other saved choice are kept while the package does not include them. They have no effect, and they work again after the change back. An order that waited meanwhile is not approved afterwards.
- **What goes on for Starter.** A platform command sent before the change is followed to its end by the Worker. The Worker also keeps reading each store's status. Copying the Trendyol Go menu into the own order page only reads it, and stays open.
- **In the panel.** The entries stay in the menu with a small "Pro" mark. The page behind them says what the part does, that it belongs to Pro, the price in effect (none when no price is set) and how to get it: an Owner writes to us, anybody else asks the Owner. Order settings shows one row in place of the automatic approval switch, and says so when a saved "on" has stopped. The Live Screen shows nothing about packages.
- **No device limit.** No code counts a tenant's active Print Bridge devices against a number. The new-device exchange, a move (WAS-91), and the Web panel's create and reactivate add a device whatever the tenant already has; the `device_limit_reached` refusal, `PrintBridgeDeviceLimitReachedException`, the device quota of the Devices page and their texts are gone, in Web and in Print Bridge. No technical ceiling replaces the count.
- **Protections kept.** Those four writers still take the tenant's setup lock (with the installation lock first for the exchange and the move), because it serializes them with the session's end and the development tenant reset, and the installation lock keeps one computer registered to one tenant. Device-token authentication, revocation (token regeneration, removal, deactivation), tenant-scoped management, the move's proofs, the setup code's single use and expiry, and the rate limits are unchanged. Details: [print-bridge.md](../integrations/print-bridge.md#device-identity).
- **No count tiers.** `WaslaPlanDefinition` has no included device count, device-limit label or "starting from" flag. The marketing pricing cards and the signup plan summary show no printer or device count, and the plan features list none.
- **Add-ons on the pricing page.** One line under the cards names Web Sipariş and its price (`OwnChannelPrice.Monthly`), and only while the channel is released (`Wasla:OwnChannel:Enabled`). The own domain and the courier package cannot be bought today, so they are not named.
- **Printers.** Each Print Bridge installation prints to one selected printer (`PrintBridgeOptions.PrinterName`). There is no separate printer count, and no count bounds the number of installations.
- **Operational counts.** The Devices page shows the active devices and the devices online now; Central Admin shows a tenant's devices 50 per page, with counts over all of them ([tenant-operations-center.md](../operations/tenant-operations-center.md)). They describe the devices; none is a limit.
- **Enterprise price.** The Enterprise card (both periods) and the signup summary show the custom-pricing label (`Pricing.ContactSales`: "Özel fiyat", "Custom pricing"), never an amount.
- **Enterprise enquiries.** Signup refuses Enterprise (`Signup.EnterpriseContactOnly`), and its card links to the contact page. While the marketing site is in coming-soon mode (`Wasla:MarketingSite:FullSiteEnabled` is `false`), neither the pricing cards nor `/contact` are published.

## Plan prices

Two different mappings are involved, and only the first is Wasla's:

| Mapping | Owner | Where |
|---------|-------|-------|
| Wasla plan + billing period → amount + currency, from an effective time | Wasla; authoritative for what a checkout charges | CentralDb `BillingPlanPrices` (WAS-147) |
| Wasla price row → the provider's product and pricing-plan references, per provider environment | Provider configuration; created or looked up in iyzico | Keyed by `PlanPriceId` and `BillingEnvironment` (WAS-148; not stored by WAS-147) |

- **One rule, one source.** The price that applies to a plan and period at a moment is the row with the latest `EffectiveFromUtc` not after that moment (`BillingPlanPriceQueries`). Checkout, the checkout summary (`/checkout/review`), the public pricing section, the signup plan summary and the Central Admin page all use it, through `IBillingPlanPriceReader` for the public pages. No price lives in code or resources: monthly and yearly are separate rows, and a yearly price is never derived from a monthly one.
- **Public pages.** The marketing pricing cards and the signup summary show each self-service plan's monthly and yearly price in effect with its VAT choice, worded by one presenter (`PlanPriceText`); on the marketing cards a Monthly / Yearly tab control (monthly by default, and the only one shown without JavaScript) switches every card between the two server-rendered periods, so a card never shows the other period's price. A scheduled price appears only from its effective time. A plan or period without a price reads "price not set yet"; there is no fallback amount. A yearly saving is stated only when both prices exist with the same currency and VAT choice and the yearly price is below twelve monthly payments, and then with the exact amount. Enterprise keeps its contact-sales label and flow. If the prices cannot be read, the marketing page still renders and shows them as not set.
- **Checkout price.** `StartForRegistrationAsync` takes no price from its caller. It prices the subscription from the `BillingPlanPrices` row for the registration's plan and period with the latest `EffectiveFromUtc` not after now, and the subscription keeps that row's id (`PlanPriceId`) and amount and currency as its immutable snapshot. It inserts the subscription in a transaction that first locks that row at the revision it read. If the row was corrected in between, it reads the price again, so a snapshot always equals its row. A later row prices only later checkouts; an existing subscription, including a repeated start for the same registration, keeps its price. The provider must charge exactly the snapshot (`RecordVerifiedPaymentAsync` refuses another amount).
- **No price, no checkout.** Without a row in effect the start is `PriceNotConfigured` and writes nothing, and `/checkout/review` says that the price has not been set instead of showing an amount. Signup itself is not blocked: registering and paying stay separate steps.
- **The summary shows what checkout charges.** `/checkout/review` uses `BillingPlanPriceQueries.ForRegistrationAsync`: once the registration's subscription has started, its stored snapshot (amount, currency, plan and period), with the VAT choice of the very row it was priced from (`PlanPriceId`); before that, the price in effect. A later price, even with another VAT choice, never changes what an existing subscription shows or is charged, which is also what a repeated `StartForRegistrationAsync` keeps. The summary and checkout read the same clock.
- **VAT.** Each row states whether its amount includes VAT (`VatIncluded`, a required choice). The amount charged is the stored amount either way; Wasla does not add or remove VAT. Tax treatment of the payment is WAS-153.
- **Changes.** Rows are unique per plan, period and effective time and cannot be deleted while a subscription references them. EF refuses a tracked change to any column (`PropertySaveBehavior.Throw`). A price change is a new row with a later effective time. The only in-place change is the correction of a row that nothing references, described below.
- **Current state: no rows.** The migration creates the table empty and nothing seeds it, so every checkout start returns `PriceNotConfigured` until a Central Admin sets prices (see [Prices to enter at go-live](#prices-to-enter-at-go-live)). Nothing calls the start yet (WAS-149), so no current flow changes.

### Central Admin plan prices page

`/admin/billing/plan-prices` (`BillingPlanPricesController`, `IBillingPlanPriceAdminService`) is where prices are set. Like every Central Admin page it needs the Central Admin cookie, revalidated against CentralDb on every request ([authentication.md](authentication.md#central-admin-session-revalidation)); there are no Central Admin roles, so every active Central Admin may set prices. A tenant session never reaches it, and every POST validates the antiforgery token.

- **Shows** every plan that can be bought online (the self-service plans of `WaslaPlanCatalog`; never Enterprise) with each period: the price in effect, or "no price — checkout is blocked", and the next scheduled price. Below, every price with its state: in effect, scheduled or replaced.
- **Schedules** a price for a plan and period:
  - The amount is a whole number of kuruş, from 1 to 1,000,000,000. That cap is an input guard against typing errors, not a commercial limit. The amount is stored exactly as TRY with two decimals.
  - The VAT choice is required, with no default.
  - The date is a Türkiye calendar date, today or later. The price takes effect at 00:00 Türkiye time on that date (`BillingPlanPriceInput.EffectiveFromUtc`), so today's date takes effect immediately.
  - Every invalid input gets its own localized message and stores nothing, and a second price for the same plan, period and date is refused (also by the unique index when two admins save at once).
  - The row records the acting admin's id (`CreatedByCentralAdminUserId`), and the log line carries ids, plan, period and effective time.
- **Withdraws** a scheduled price that has not taken effect, in one conditional statement, so a price that has taken effect (and may be referenced) is never removed. A price in effect is replaced by scheduling a new one.
- **Per row**, a price that nothing references offers **Correct** (`/{id}/correct`). A referenced price shows how many subscriptions use it and that it cannot change. If it is the price in effect it offers **Supersede** (`/{id}/supersede`); an older one offers nothing.

### Correcting and superseding a price

GitHub #64. A price entered wrongly (for example a yearly price below the monthly one) is fixed in one of two ways, depending on whether anything references it.

- **The reference rule** lives in one place, `BillingPlanPriceReferences`. Today the only reference by id is `BillingSubscriptions.PlanPriceId`. Payments refer to their subscription, `PendingRegistrations` store only the plan code and period, and there is no invoice table. A future reference (for example invoices, WAS-153) must be added there, and its writer must take the same row lock before inserting the reference. Correction audit rows are not references.
- **Correct (unreferenced).** `CorrectAsync` changes the amount, VAT choice and effective date in place, with the schedule rules above: kuruş from 1 to 1,000,000,000, a required VAT choice, and a Türkiye date of today or later. The currency stays TRY, the only currency a price can have, and plan and period never change. A correction may keep a price's current date even when it is past, and then keeps its exact effective instant. It cannot move a price to another past date. A date that another price of the same plan and period uses is a duplicate. Submitting the stored values writes nothing.
- **Supersede (referenced).** A referenced price never changes. Supersede opens the schedule form prefilled with its plan, period, amount and VAT choice. The date is the first Türkiye date from today on that its plan and period do not use yet. Saving creates a new row through the normal schedule path. The old row and every subscription priced from it stay as they are, and the rule above makes the new row the price in effect from its date.
- **Race safety.** Each price has a `Revision`, raised by every correction. A correction runs in one transaction. It first locks the price row at the revision the form was loaded with, using an update that writes the same value (an exclusive row lock on SQL Server). Then it counts references and writes with one conditional `UPDATE … WHERE Id = @id AND Revision = @loaded AND Id NOT IN (references)`, which must change exactly one row. Checkout takes the same row lock before it inserts a subscription, so the two are serialized on that row:
  - A subscription committed first makes the correction refuse as referenced.
  - A correction committed first makes checkout read the corrected price again.
  - A form loaded before another admin's correction is refused as stale.

  This holds with or without `READ_COMMITTED_SNAPSHOT`, because both writers lock the row before they read what they decide on (`BillingPlanPriceCorrectionSqlServerTests`).
- **Audit.** The correction writes a `BillingPlanPriceCorrections` row in the same transaction: price id, resulting revision, acting admin, time, and the values before and after. The price row's `CreatedByCentralAdminUserId` keeps the original author. The correction page lists the history with each admin's display name. The log line `Plan price corrected.` carries ids, plan, period, revision and effective time, never amounts. The table has no foreign key to the price, like the author ids, so a withdrawn scheduled price keeps its history. Nothing deletes audit rows. A log line alone would not be enough: a correction overwrites the only row that held the previous values.
- **Outcomes.** Corrected, unchanged, invalid (each field's own message, as for a new price), not found, referenced (with the count; the page then offers supersede), or stale. Every outcome except corrected changes nothing. Every POST validates the antiforgery token, and only a Central Admin reaches the page.

## Invariants the database enforces

These hold even for a writer that bypasses the application.

| Rule | Constraint |
|------|------------|
| One subscription per registration | `IX_BillingSubscriptions_PendingRegistrationId` (unique) |
| One subscription per tenant | `IX_BillingSubscriptions_TenantId` (unique, filtered `TenantId IS NOT NULL`) |
| A provider subscription reference names one Wasla subscription per provider and environment | `IX_BillingSubscriptions_ProviderReference` on `(Provider, Environment, ExternalSubscriptionReference)` (unique, filtered not null) |
| A provider payment reference is recorded once per provider and environment | `IX_BillingPayments_ProviderReference` on `(Provider, Environment, ExternalPaymentReference)` (unique) |
| One payment per subscription period start | `IX_BillingPayments_SubscriptionId_PeriodStartUtc` (unique) |
| A payment has its subscription's provider and environment | `FK_BillingPayments_BillingSubscriptions` on `(SubscriptionId, Provider, Environment)` to `AK_BillingSubscriptions_Id_Provider_Environment` |
| One plan price per plan, period and effective time | `IX_BillingPlanPrices_PlanCode_BillingPeriod_EffectiveFromUtc` (unique) |
| A correction records positive amounts before and after | `CK_BillingPlanPriceCorrections_PreviousAmount`, `CK_BillingPlanPriceCorrections_NewAmount` |
| Billing states only; known provider and environment; Monthly or Yearly; positive amounts; periods end after they start; verified states have a provider reference | `CK_BillingSubscriptions_*`, `CK_BillingPayments_*`, `CK_BillingPlanPrices_*` |
| Billing history outlives the tenant row and pins its registration and its price row | `TenantId` FK `ON DELETE SET NULL`; `PendingRegistrationId`, `PlanPriceId` and payment FKs `RESTRICT` |

`delete-tenant` therefore keeps a deleted tenant's subscription and payments (tenant id cleared, registration owner kept). Nothing deletes registrations today.

Snapshot columns (registration, plan price, plan, period, amount, currency, created time), every payment column, every plan price column and every correction column are marked `PropertySaveBehavior.Throw`: EF refuses to save a change to them. The plan price correction is a set-based statement under the row lock, and it is the only writer that changes a price row. Provider and environment are part of the alternate key and cannot change either. Provider references and the tenant link are set once by the domain.

Sandbox and production identifiers never collide: the same reference string in both environments names two different rows, and every provider-driven write carries the `BillingProviderScope` (provider and environment) of the gateway that verified it. A write whose scope is not the record's returns `ScopeMismatch` and changes nothing.

## Idempotency and concurrency

`IBillingSubscriptionStore` never calls the provider. Every write is idempotent or ends in a deterministic `BillingStoreOutcome`:

| Command | Repeated | Contradicting |
|---------|----------|---------------|
| `StartForRegistrationAsync` | Same scope returns the existing id, with its original price, as `Unchanged` | Other scope: `Conflict` with the existing id; registration not awaiting payment or expired: `NotEligible`; no plan price in effect: `PriceNotConfigured` |
| `BindProviderReferencesAsync` | `Unchanged` | Other reference, or one held by another subscription: `Conflict` |
| `ApplyProviderStatusAsync` | `Unchanged` | Older: `Stale`; not allowed: `InvalidTransition` |
| `RecordVerifiedPaymentAsync` | Identical payment: `Unchanged` | Same reference with other data or on another subscription, a second payment for the same period start, a price other than the snapshot: `Conflict` |
| `LinkTenantAsync` | `Unchanged` | Registration not provisioned or naming another tenant: `NotEligible`; tenant already linked elsewhere: `Conflict` |

`Revision` is an optimistic-concurrency token raised by every change. A write that loses to a concurrent one (stale revision or a unique index) is evaluated again against the stored row, up to three times, and otherwise returns `ConcurrencyConflict` without writing. Other database errors are not reclassified. Retrying the same provider command (for example a second hosted checkout for one subscription) is the adapter's concern; `BillingCheckoutRequest.IdempotencyKey` is derived from the Wasla subscription for that purpose.

## Data minimization

Stored: Wasla ids, provider and environment, plan code, period, amount and currency, states and their times, opaque provider subscription, subscriber and payment references, verified paid-period boundaries per payment.

Not stored: card numbers, CVV, expiry, holder name or any card field (checkout and card update are provider-hosted pages), owner name, email, phone or address (they stay on the registration and are passed to the provider only inside `BillingSubscriberContact`), hosted-session tokens, provider request or response payloads, credentials and signatures. The store logs Wasla ids, operations and outcomes, never provider references, amounts or contact data. `BillingBoundaryTests` fails if a billing record gains a field named like card, contact, token, secret or payload data.

## Application boundary

| Contract | Role |
|----------|------|
| `IBillingGateway` (`src/Wasla.Application/Abstractions/Billing/`) | The provider as Wasla needs it: `StartCheckoutAsync`, `GetCheckoutResultAsync`, `GetSubscriptionAsync`, and the two management actions of the roadmap, `CancelSubscriptionAsync` and `StartCardUpdateAsync`. `Scope` names the provider account it is configured for |
| `IBillingSubscriptionStore` | CentralDb persistence above; registered in Infrastructure DI |
| `BillingPrice` (`src/Wasla.Domain/Billing/`) | Exact amount (positive, at most two decimals) and ISO 4217 code |

There is one implementation to come and no provider router, provider selection, plugin mechanism or second adapter. The domain and application assemblies reference no EF, Infrastructure or provider assembly, and every type in the billing contracts is a Wasla or BCL type (`BillingBoundaryTests`).

## How the iyzico adapter maps (WAS-148 onward)

The adapter lives in Infrastructure, implements `IBillingGateway`, and keeps every iyzico DTO, status string, endpoint and credential on its side. The provider's exact field names, status vocabulary and hosted-form shape are verified against the current iyzico documentation in WAS-148; the mapping below is the intent, not a verified contract.

| iyzico concept | Wasla |
|----------------|-------|
| Sandbox or live API base URL and keys | `BillingEnvironment` of the gateway's `Scope`; keys in secure configuration, never CentralDb |
| Product and pricing plan reference codes | Provider mapping of a Wasla price row: `BillingCheckoutRequest.PlanPriceId` per environment (WAS-148). The iyzico pricing plan's amount must equal that row's; a new Wasla price row needs its own pricing plan |
| Price of the selected pricing plan | Never the source: the amount comes from `BillingPlanPrices` and is frozen in the snapshot |
| Subscription checkout form initialize: token, form content or page | `BillingHostedSession` (`SessionToken`, `RedirectUrl` or `EmbeddedFormContent`, expiry). How the token correlates a callback to the subscription is WAS-149 |
| Checkout form result / subscription details | `BillingProviderSubscription`, then `BindProviderReferencesAsync`, `ApplyProviderStatusAsync`, `RecordVerifiedPaymentAsync` |
| Subscription reference code | `ExternalSubscriptionReference` |
| Reference of the paying subscriber | `ExternalSubscriberReference` (card update) |
| Payment or order reference of a paid period | `ExternalPaymentReference` |
| Subscription status | `SubscriptionStatus`; anything the adapter does not recognise is `ReconciliationRequired` |
| Cancel subscription, card update form | `CancelSubscriptionAsync`, `StartCardUpdateAsync` |

A second provider would add an enum value to `BillingProvider` (and its check constraint) and its own gateway; signup, provisioning and the subscription state machine stay as they are.

## Development payment simulation

The checkout simulator (`POST /checkout/simulate-success|simulate-failed/{id}`, WAS-26/WAS-39) is unchanged and stays Development-only (`CheckoutPaymentSimulator`). It changes only `PendingRegistrations` and writes no billing row. A registration it marked `PaymentSucceeded` can no longer start a billing subscription (`NotEligible`), so a simulated payment can never become, or be mistaken for, provider-verified billing state (`BillingSimulationIsolationTests`). Replacing it in the production flow is WAS-149.

## Migration and rollback

Migration `AddBillingSubscriptions` (CentralDb only; apply with `migrate-central`, see [../operations/migrations.md](../operations/migrations.md)):

- Additive: it creates the three tables with their keys, indexes and check constraints, and inserts no rows. No existing table, column or row changes, and existing tenants, registrations and the simulator behave as before.
- Order: like every CentralDb migration, apply it before the new Web, Api or Worker starts.
- Rollback: `Down` drops the three tables, so it refuses with error 50147 and changes nothing while any of them holds a row (plan prices included). Billing history must be exported and removed deliberately before a rollback; once real payments exist, roll forward instead.
- The application never applies it. It was verified on throwaway LocalDB databases only.

Migration `AddBillingPlanPriceCorrections` (CentralDb only, GitHub #64):

- Additive: it adds `BillingPlanPrices.Revision` (`int NOT NULL`; existing rows get 1) and creates `BillingPlanPriceCorrections` with its check constraints and the index on `(PlanPriceId, CorrectedAtUtc)`. It inserts no row and changes no other column.
- Order: apply it with `migrate-central` before the new Web starts, because checkout and the plan prices page read the revision.
- Rollback: `Down` refuses with error 50064 and changes nothing while any correction is recorded. With none, it drops the table and the column, and the prices keep their current values.
- It was verified on throwaway LocalDB databases only (`BillingPlanPriceCorrectionMigrationSqlServerTests`).

Migration `AddTenantPackages` (CentralDb only, WAS-430):

- It adds `Tenants.Package` (`int NOT NULL`, default 2 = Pro) and creates `TenantPackageChanges` with its index on `(TenantId, Id)`.
- It replaces the withdrawn plan code: `ProPlus` becomes `Pro` in `PendingRegistrations`, `RegistrationDrafts`, `TenantMemberships` and `BillingSubscriptions`, and every pilot registration and its draft becomes `Pro`. A database without such rows is left as it is.
- **Prices.** A Pro+ price never becomes a Pro price. A `BillingPlanPrices` row for `ProPlus` that no subscription and no correction refers to is deleted; any other stays as evidence and is offered nowhere.
- Safe beside the running release: that release reads none of it, and the default fills the column for the rows it inserts.
- Order: apply it with `migrate-central` before the new Web, Api and Worker start; they read the column.
- Rollback: `Down` refuses with error 50430 and changes nothing while any package change is recorded or any business is not Pro, because the previous release would give every business everything. The `ProPlus` values do not come back.
- It was verified on throwaway LocalDB databases only (`TenantPackageMigrationSqlServerTests`).

## Deferred work

| Issue | Left for it |
|-------|-------------|
| WAS-148 | iyzico Subscription API client implementing `IBillingGateway`, the provider product and pricing-plan references for each `BillingPlanPrices` row per environment, secure configuration |
| WAS-149 | Signup and checkout wiring: create the subscription, hosted checkout, callback verification, session-token correlation, provisioning and `LinkTenantAsync`, replacing the simulator in the production flow |
| WAS-150 | Webhook authenticity, a webhook inbox table for event idempotency (its key depends on iyzico's subscription event contract), reconciliation of state and payments |
| WAS-151 | Entitlement policy per state, grace, cancellation and card update actions, owner-only management |
| WAS-152 | Tenant billing page and Central Admin billing view, including a state history if needed |
| WAS-153 | Accounting ledger, refunds, chargebacks and invoice references |
| WAS-154 | End-to-end sandbox verification and the production rollout gate |

No outbox and no subscription state-history table exist: no current flow needs them, and each later issue adds what its flow requires. The only history table is the plan price correction audit above.

## Prices to enter at go-live

No price is seeded and none lives in code. Until a Central Admin enters the prices on the plan prices page (`/admin/billing/plan-prices`), every self-service plan and period shows "price not set yet" on the pricing section, signup and the checkout summary, the panel's page about a package names no price, and no checkout can start. The owner decided the amounts on 2027-01-02. These four rows are to be entered, each in TRY with VAT included, from the day of the go-live:

| Plan | Period | Amount |
|---|---|---|
| Starter | Monthly | 599 TL |
| Starter | Yearly | 5,990 TL |
| Pro | Monthly | 999 TL |
| Pro | Yearly | 9,990 TL |

If a row for Starter or Pro exists already, a new row with the new amount and date replaces it ([Correcting and superseding a price](#correcting-and-superseding-a-price)). Enterprise gets no row.

Once entered, every public page shows them without a code change. The Development payment simulator still marks a registration paid without a price; it writes no billing row and charges nothing.

## Known discrepancies

- **Tenant status fields.** `Tenant.SubscriptionStatus` and `Tenant.BillingPaymentStatus` are written at provisioning (`Trialing`, `Paid`) and never read. They are not the billing source of truth. A free pilot ([signup-registration.md](signup-registration.md#pilot-invitations)) keeps the values `add-tenant` leaves instead, and writes no `BillingSubscriptions` or `BillingPayments` row.
- **Enterprise and several branches.** The Enterprise card and the signup plan step speak to businesses with more than one branch and ask them to write to us. They name no multi-branch feature, because none is built.
- **A package is not tied to a payment.** Nothing changes `Tenants.Package` when a payment fails or a subscription ends, and a change of the package changes no subscription. That is WAS-151.

## Tests

Packages (`tests/Wasla.UnitTests/Plans/`, WAS-430): the matrix, the gate over the tenant registry and the change with its audit (`TenantPackageServiceTests`); every gated Web entry with a Starter and a Pro session of two businesses, the change back, the roles, the page and the settings row (`PackageWebAccessTests`); the Central Admin page (`TenantPackageAdminWebTests`); the migration on a real SQL Server (`TenantPackageMigrationSqlServerTests`). The Worker and Api sides are in `OrderAutomationRecoveryTests`, `ReportMailRunTests`, `PlatformCommandServiceTests`, `PlatformCommandWorkerTests` and `OrderReportApiFilterTests`.

`tests/Wasla.UnitTests/Billing/`: state machine and fail-closed checks (`SubscriptionStatusTransitionTests`), the store over a SQLite CentralDb built from the model, including plan price resolution, tenant A/B isolation, sandbox/production separation, duplicates, repeated writes, immutable snapshots and a concurrent write between read and save (`BillingSubscriptionStoreTests`), mapping and migration shape (`BillingPersistenceModelTests`), boundaries and data minimization (`BillingBoundaryTests`), paid-period coverage including future periods, gaps and out-of-order payments (`BillingVerifiedPeriodTests`), plan price input rules, effective dates, checkout and withdrawal (`BillingPlanPriceAdminServiceTests`), correction and supersede: the audit with the admin and both values, kept and past dates, validation, references, stale forms, duplicates, and a checkout or a reference arriving between read and write (`BillingPlanPriceCorrectionTests`), the Central Admin page over real HTTP: access, antiforgery, every validation message, duplicates and withdrawal (`Admin/AdminBillingPlanPricesWebTests`), and correction, supersede, refusal for a referenced price (also one referenced after the page loaded), stale forms and localized row actions (`Admin/AdminBillingPlanPriceCorrectionWebTests`), the rendered checkout summary (`Signup/CheckoutReviewPriceRenderedTests`), the public pricing section, signup and checkout summary following Central Admin prices, including future prices, separate monthly and yearly prices, missing prices in every culture and a started subscription keeping its price and VAT after a later price (`Signup/PublicPlanPricesRenderedTests`), the price wording and the yearly-saving rule (`Web/PlanPriceTextTests`, `Signup/signup-plan-price.test.js`), the simulator (`BillingSimulationIsolationTests`), and on a real SQL Server simultaneous writers, database constraints, the rollback guards and a correction racing a checkout start in both orders and at once (`BillingSqlServerTests`, `BillingMigrationSqlServerTests`, `BillingPlanPriceCorrectionSqlServerTests`, `BillingPlanPriceCorrectionMigrationSqlServerTests`; see [../operations/testing.md](../operations/testing.md#sql-server-concurrency-tests)).
