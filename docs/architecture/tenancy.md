# Tenancy

## Purpose and scope

This document describes how Wasla isolates restaurant SaaS accounts (tenants) across CentralDb, per-tenant databases, host resolution, and connection-string handling.

It owns:

- Central registry vs tenant operational data
- Host/domain resolution and `CurrentTenant`
- `TenantDbContextFactory` and encrypted connection strings
- Provisioning / deletion / reset boundaries

It does not own authentication cookies/schemes (see [authentication.md](authentication.md)) or UI role matrices (see [roles-and-permissions.md](../product/roles-and-permissions.md)). Terminology lives in [terminology.md](../product/terminology.md).

## Current model

A tenant represents one independently operated restaurant location in the current architecture. That location has its own tenant database, orders, Live Screen, platform connections, provider store identifiers, Print Bridge setup, operational settings, and users.

Wasla uses **CentralDb + one physical database per tenant**. It does **not** use shared-schema multi-tenancy. Businesses operating multiple restaurant locations currently use separate tenants for those locations. Tenant remains the data-isolation boundary and the operational boundary. A grouping above tenants is not implemented; see [Future multi-location direction](#future-multi-location-direction).

```mermaid
flowchart LR
  Host["Request host\n{slug}.app.wasla.local"] --> MW["TenantResolutionMiddleware"]
  MW --> Resolver["TenantResolver\nCentralDb.Tenants"]
  MW --> Items["HttpContext.Items\nCurrentTenant"]
  Items --> CTS["ICurrentTenantService"]
  CTS --> Factory["TenantDbContextFactory"]
  Factory --> Decrypt["AesSecretManager\nENCRYPTION_MASTER_KEY"]
  Factory --> TenantDb["TenantDb\nSQL Server"]
```

### Agent warnings

Future agents must **not**:

- Reintroduce retired product, context or type names for new work (see the [clean-break policy](../product/terminology.md#clean-break-policy))
- Provision, create, migrate, or drop tenant databases from request middleware or tenant resolution
- Treat CentralDb as a shared operational store for orders
- Document shared-schema multi-tenancy as the Wasla model
- Model extra restaurant locations as extra `StoreId`s or extra same-platform connections inside one tenant
- Add `BranchId` to orders, platform connections, print jobs, settings, or Live Screen to represent those locations

## CentralDb

**Source:** `src/Wasla.Infrastructure/Persistence/Central/CentralDbContext.cs`

CentralDb is the central registry. Connection is a static config connection string (`ConnectionStrings:CentralDb`), not per-request decrypted.

Main `DbSet` entities:

| Entity | Role |
|--------|------|
| `Tenant` | One restaurant location: registry row, database, and operational boundary |
| `TenantMembership` | Central membership links |
| `TenantPackageChange` | Who changed a business's package (`Tenants.Package`), from what to what, and when (WAS-430; see [billing.md](billing.md#current-behavior)) |
| `CentralAdminUser` | Central admin operators |
| `PendingRegistration` | Signup / payment / provisioning pipeline |
| `BillingPlanPrice` / `BillingSubscription` / `BillingPayment` | Wasla plan prices, subscription identity and state, verified paid periods (WAS-147; see [billing.md](billing.md)) |
| `PrintBridgeDevice` / `PrintBridgeSetupSession` | Print Bridge device registry (central) |
| `ContactMessage` | Messages from the public contact form (`/contact`) and pilot restaurant applications from `/pilot` (`Topic = PilotApplication`, with a city plate code; [pilot-applications.md](../operations/pilot-applications.md)), and whether the Wasla team was e-mailed; read by Central Admin at `/admin/contact-messages`. Not tenant data: the sender is a prospective restaurant, not a tenant user |
| `TermsAcceptance` | Who accepted which version of the terms of use for which business, and when (WAS-314). No foreign key: it outlives the tenant and its registration ([legal-texts.md](../operations/legal-texts.md#the-acceptance)) |
| Address/catalog helpers | `BusinessType`, `Country`, `City`, `District`, `Neighborhood`, `Street`, and related pending-registration join |

### Tenant registry entity

**Source:** `src/Wasla.Domain/Entities/Central/Tenant.cs`

Current implementation stores, among other fields:

- `Name`, `Slug`, `PrimaryDomain`
- `DatabaseName`
- `EncryptedConnectionString` (AES-256-GCM Base64; never log)
- `EncryptionKeyVersion`
- `SchemaVersion`, migration metadata
- `IsActive`
- `Product`: the product the tenant is assigned to ([Product assignment](#product-assignment-was-235))
- Billing / provisioning / subscription status enums (written at provisioning, not the billing source of truth; see [billing.md](billing.md#what-is-reused-and-what-is-not))

Resolution looks up by `PrimaryDomain` (case-normalized) and requires `IsActive` and `Product` Orders.

### Product assignment (WAS-235)

A restaurant uses Wasla Orders or Wasla POS, never both at once. `Tenants.Product` (`TenantProduct`) is the one record of which, for each tenant:

| Value | Stored | Meaning |
| --- | --- | --- |
| `Orders` | 1 | The tenant uses Wasla Orders. The database default |
| `MovingToPos` | 2 | Moving to POS: Orders has stopped starting work for the tenant, POS has not started |
| `Pos` | 3 | The tenant uses Wasla POS |
| `MovingToOrders` | 4 | Moving back to Orders: POS has stopped, Orders has not started |

- **Orders serves only `Orders`.** A tenant in any other state is refused like an inactive tenant:
  - **Tenant resolution:** Web shows tenant-not-found and Api answers 404.
  - **Removal of order customer data** (WAS-369): left alone. This is the one job that also opens the database of an inactive tenant on Orders, because its orders hold the same data ([lifecycle.md](../orders/lifecycle.md#customer-data-is-removed-30-days-after-the-end-was-369)).
  - **Print Bridge sign-in:** refused with the inactive-tenant failure code.
  - **Services:**
    - order actions answer `Orders.ActionFailed`;
    - platform connection create, edit, reactivate and remove answer not found;
    - nothing is written and no provider is called.
  - **Worker:** loads only active `Orders` tenants (`OrdersTenantQueries.ActiveOrdersTenants`). It reads the assignment again before every tenant pass and every connection pass.
  - **Trendyol GO webhook processor:** finds only events of active `Orders` tenants, and reads the assignment again before it takes a restaurant's events.
  - **Trendyol GO webhook receiver** (WAS-175): matches an event only to an active `Orders` tenant; for any other tenant it stores nothing.
  - **CLI:** the migration gate (`migration-status`), `migrate-all-tenants` and `reset-all-tenant-dbs` skip the tenant and name it in their output.
- **When a change takes effect.** Each check reads CentralDb again (`ITenantProductReader`), so a change takes effect at the next such boundary.
  - Tenant resolution still uses its 5-minute cache, like `IsActive`.
  - Work that has already started is not stopped. Stopping it (quiescence or fencing) is the cutover's job, WAS-240.
- **Defaults.** Every existing tenant, every tenant provisioned today and every insert from a build that predates the column is `Orders`: the column's database default is 1 and the entity default is `Orders`.
- **Changing the assignment is the cutover (WAS-240).** No code path changes it yet. Central Admin shows it read-only on the tenant list and detail pages.
- **Orders database of a POS tenant (decision D3).** Whether a tenant that is not on Orders has an Orders database is decided with POS activation (WAS-158, WAS-165). Orders never opens one either way.
- **Rollback.** A rollback past the `AddTenantProduct` migration drops the column, and every tenant becomes Orders again. Roll back past it only while every tenant is on Orders. From the first other assignment on, the floor release, the rollback targets, the backups that may be restored and the reconciliation after a restore are in [linux-vds-runbook.md](../operations/linux-vds-runbook.md#product-floor-and-restore-reconciliation-was-236).

## Database-per-tenant

**Source:** `src/Wasla.Infrastructure/Persistence/Tenant/TenantDbContext.cs`

Each active tenant has a dedicated SQL Server database holding operational data (orders, users, platform connections, print jobs, settings, etc.).

`TenantDbContext` is created through `ITenantDbContextFactory` / `TenantDbContextFactory`, not via a single shared connection for all tenants.

Domain types for tenant-DB entities live in the namespace `Wasla.Domain.Entities.TenantDb` (for example `Order`, `PlatformConnection`, `TenantSession`). The central SaaS entity is `Tenant` in `Wasla.Domain.Entities.Central`.

## Host / domain resolution

### Host contract (WAS-66)

Wasla Orders answers on four kinds of host. Three settings in `Wasla:TenantOnboarding` define them; nothing else (no request value, no forwarded header) does.

| Host | Production | Development | Role |
|------|------------|-------------|------|
| Marketing | `wasla.tr` (`MarketingBaseDomain`), plus `www.wasla.tr` | `wasla.local`, `www.wasla.local`, and in Development only `localhost` and IP addresses | Public marketing site (homepage, `/pos`; only the coming-soon page until `Wasla:MarketingSite:FullSiteEnabled`), signup, checkout. `/auth` asks for the tenant address |
| Application | `app.wasla.tr` (`ApplicationBaseDomain`) | `app.wasla.local` | Central entry into Wasla Orders. Neither a tenant nor the marketing site (see the [host and path policy](#host-and-path-policy)) |
| Tenant | `{slug}.app.wasla.tr` | `{slug}.app.wasla.local` | One tenant, resolved by its stored `PrimaryDomain` |
| Order page (WAS-429) | `{slug}.wasla.tr`, only with `OrderPageBaseDomain` = `wasla.tr` | `{slug}.wasla.local` | The [order page](../orders/own-channel.md#the-address) of the tenant at `{slug}.{ApplicationBaseDomain}`, for its customers. Nothing else of the application |

Classification is `WaslaHostClassifier` (`src/Wasla.Application/Onboarding/WaslaHostClassifier.cs`). It compares exact host boundaries only:

- The host is trimmed and lower-cased, and one trailing dot is removed; the port is never part of it. `SUSHIM.App.Wasla.TR.` and `sushim.app.wasla.tr:8443` are the same tenant host, with one cache key.
- A tenant host is exactly one label followed by `.{ApplicationBaseDomain}`. The label must be a valid slug (`^[a-z0-9][a-z0-9_-]*$`, at most 63 characters) and not a reserved name.
- An order page host is exactly one label followed by `.{OrderPageBaseDomain}`. The label must be a valid slug and no reserved root name (below), and the host none of Wasla's own. Only Web names that domain when it classifies; for Wasla.Api and Print Bridge such a host is invalid.
- `localhost` and IP addresses (IPv4 and IPv6) are Development-only: in Development they act as the marketing host so a local run works without host names; in every other environment (Production, Staging, Pilot, …) they are invalid hosts. The caller decides with `allowLocalHosts`, which Web and Api set from `IHostEnvironment.IsDevelopment()`.
- Everything else is invalid: an empty or additional label (`a.b.app.wasla.tr`), an invalid slug, a reserved label (`admin.app.wasla.tr`), a look-alike suffix (`sushim.app.wasla.tr.evil.example`, `app.wasla.tr.evil.example`, `evilapp.wasla.tr`), `{slug}.wasla.tr` while `OrderPageBaseDomain` is not set, and any other host name.
- An invalid host serves only the any-host paths below. Everything else gets the same response as an unregistered tenant address (a redirect to `/tenant-not-found?host=…`, then 404; the Print Bridge API a plain 404) without any CentralDb lookup, so the two cannot be told apart and a flood of invented hosts costs nothing.
- Never a fallback: no host resolves to another tenant, the first tenant or a default tenant.

**Reserved names.** `RegistrationNameNormalizer.ReservedSlugs` holds the names that are no tenant address at all: `admin`, `api`, `app`, `docs`, `help`, `partners`, `pos`, `status`, `www`. Signup refuses them as unavailable addresses (`Signup.SlugUnavailable`), slug availability reports them as taken, and resolution never looks them up. Root-level names such as `admin.wasla.tr` or `api.wasla.tr` are reserved for Wasla infrastructure. The provider webhook host `api.wasla.tr` (Development `api.wasla.local`) forwards only `/webhooks/` and the couriers' phone app, `/courier/v1/`, to Wasla.Api. Each receiver identifies its tenant from its provider configuration or discriminator, and a courier's request from the phone's token ([courier-app-api.md](../orders/courier-app-api.md)). See the [webhook site runbook](../operations/linux-vds-runbook.md#provider-webhook-site).

**Reserved root names (WAS-429).** Because `{slug}.wasla.tr` is a restaurant's order page, signup and the pilot invitation refuse further names, and no order page is ever at one: names of mail, DNS and server hosts (`mail`, `mx`, `ns1`, …), of parts of the application and its environments (`panel`, `cdn`, `test`, …) and names a customer would take for a page of Wasla itself (`giris`, `odeme`, `destek`, …). The list is `RegistrationNameNormalizer.IsReservedRootName`. Host resolution does not refuse them: a restaurant that had such a name before keeps its panel, its data and its name, and its order page stays at `/order` on the panel's address. The CLI checks neither list.

**Former shape.** Tenant hosts used to be `{slug}.{MarketingBaseDomain}`. The production domain was not live under that shape, so nothing leads from it to a panel; since WAS-429 the same names can be order page hosts. Development tenants created before WAS-66 keep `{slug}.wasla.local` in `Tenants.PrimaryDomain` and are not reachable until that value is changed to `{slug}.app.wasla.local` (or the tenant is provisioned again).

**Startup validation.** Web and Api refuse to start when either domain is not a host name with at least two labels (no scheme, port or path), when the two are equal or the application domain is the `www.` host, or when the marketing domain is under the application domain (`TenantOnboardingOptionsValidator`, every environment). `OrderPageBaseDomain` may be empty; when it is set, it must be a host name too and must not be the application domain. Outside Development they also refuse to start when either key is not set or names a Development-only domain: `localhost`, or a name under `.localhost`, `.local`, `.test`, `.example`, `.invalid`, `.internal`, `.lan` or `.home.arpa` (`AddWaslaHostDomains` in both `Program.cs` files, `src/Wasla.Infrastructure/DependencyInjection/HostDomainRegistration.cs`). The same holds for an `OrderPageBaseDomain` that is set. The committed base `appsettings.json` names no domain; only `appsettings.Development.json` sets `wasla.local` and `app.wasla.local`, which are also the code defaults, and in Web the order page domain `wasla.local`, whose code default is none. Wasla.Worker and the CLI build no links and are not checked.

**Generated URLs.** Tenant links (status pages, panel sign-in, welcome and password-reset links, provisioning email, Central Admin) are built from the tenant's stored `PrimaryDomain` (`TenantWelcomeUrlBuilder`). The order page's address is built in one place, `OwnChannelOrderPage`. Marketing links (homepage, signup, canonical URL) and the application sign-in use the configured domains. The request contributes only its scheme and, in Development and Staging, its port. Only in Development does a request on `localhost` keep `localhost` for the marketing and application links (and a request on `localhost` or an IP address keep that host in the canonical URL), so a local run works without host names; elsewhere a direct or hostile `localhost`/IP request never decides a generated host.

### Host and path policy

`TenantResolutionMiddleware` classifies the host first and then the path; no path makes a host serve what its role does not. Prefixes match whole path segments (`/signupx` is not `/signup`). The table leaves out the order page host, whose rule is below it.

| Path | Marketing | Application | Tenant | Invalid |
|------|-----------|-------------|--------|---------|
| Static assets (`/css`, `/js`, `/lib`, `/images`, `/img`, `/favicon*`), `/error`, `/health/*`, `/culture`, `/setlanguage` | Served | Served | Served | Served |
| `/` | Served | → `/tenant-address-required` | Tenant resolved, then → `/auth/login`, which sends a signed-in user on to the panel's home page | → tenant-not-found |
| The other marketing pages (`/home`, `/pos`, `/contact`, …), `/robots.txt`, `/sitemap.xml` | Served | → `/tenant-address-required` | Tenant resolved, then 404 | → tenant-not-found |
| Every other page | Served | → `/tenant-address-required` | Tenant resolved, then served | → tenant-not-found |
| `/auth/*` | → `/tenant-address-required` | → `/tenant-address-required` | Tenant resolved, then served | → tenant-not-found |
| `/signup*`, `/checkout*` | Served | → same path on the marketing host | 404, without a tenant lookup | → tenant-not-found |
| `/signup/pending/{id}` | Served | → same path on the marketing host | Served while the address has no tenant (the status page a pending tenant host redirects to); a tenant's own address → `/auth/login` | → tenant-not-found |
| `/pilot*` (pilot application, WAS-217) | Served | 404 | 404, without a tenant lookup | → tenant-not-found |
| `/tenant-address-required` | Served | Served | Tenant resolved, then → `/auth/login` | → tenant-not-found |
| `/tenant-not-found` | Served | Served | Served while the address has no tenant; a tenant's own address → `/auth/login` | Served |
| `/admin/*` (Central Admin) | Served | Served | Served | → tenant-not-found |
| `/api/print-bridge/*` and `/hubs/print-bridge` (device hub, WAS-364) | Served | Served | Served | 404 |

- **An order page host serves the order page and nothing else** (WAS-429). Before routing, `OrderPageHostMiddleware` puts every path there below `/order`, where the application has the page, its status pages and its pictures: `/` is `/order`, `/status` is `/order/status`, and `/auth/login` or `/admin` become paths that do not exist and answer 404. Only the any-host paths of the first row and `/tenant-not-found` keep their meaning. The tenant is the one at `{slug}.{ApplicationBaseDomain}`, found with the same lookup, cache and rules (active, on Orders) as its panel. An address without a tenant, a pending registration included, gets the answer of an unregistered tenant address. `TenantHostPublicSiteTests` tries every route of the application there, with and without the panel's session.
- "Served" without a tenant means no tenant resolution and no `CurrentTenant`. Tenant pages on the marketing or application host get no tenant and fail their authorization as before.
- **No public site under a tenant's address** (owner decision of 2026-12-27). A restaurant's own address neither shows the marketing site, signup or checkout nor leads to them. Signup and checkout answer 404 on every tenant-looking address, with or without a tenant, so the answer says nothing about which exist. `/tenant-address-required`, `/tenant-not-found` and `/signup/pending/{id}` offer signup or the public homepage, so a tenant's own address answers them with its sign-in. `TenantHostPublicSiteTests` lists the application's routes and fails when a public one is reachable on a tenant host. One exception leads there: the sign-in page and Account settings link to the terms of use and the privacy notice on the marketing host (WAS-314, [legal-texts.md](../operations/legal-texts.md)).
- The marketing site's own pages (the homepage, `/pos`, `/contact`, `/privacy-notice`, the [legal texts](../operations/legal-texts.md#the-pages), the integration and feature pages) and `/robots.txt` and `/sitemap.xml` carry `MarketingHostRequired`: after the middleware passes them on, a tenant host answers 404, so no tenant address repeats them ([../frontend/design-system.md](../frontend/design-system.md#public-marketing-site)).
- **Search results.** `SearchIndexingMiddleware` adds `X-Robots-Tag: noindex` to every response of the application host, tenant hosts, order page hosts and invalid hosts, and to `/tenant-address-required` on the marketing host. The other marketing-host paths do not get it. No `robots.txt` rule blocks these pages, because a crawler must fetch a page to see the header.
- The redirect to the marketing host (application entry only) is built from `MarketingBaseDomain`, keeps the path and query, and keeps the request port only in Development and Staging.
- **Health probes** answer on every host, an empty `Host` included, because a probe may address the process by IP, `localhost` or a container name; they carry no tenant data. This is the only reason a `localhost` or IP request gets an answer outside Development: every other path treats it as an invalid host.
- **Central Admin** stays under `/admin` on the marketing, application and tenant hosts, as before WAS-66, with its own host-only cookie; it is not served on invalid hosts. There is no `admin.wasla.tr` routing.
- **Print Bridge** devices are authenticated by `X-PrintBridge-Token`, not by the host, so the API answers on every valid Wasla host (the setup page hands out the tenant host, or `Wasla:TenantWebBaseUrl` / `Wasla:PublicWebBaseUrl` behind a proxy). Invalid hosts get a plain 404.
- A request without a `Host` header gets 400, except on the any-host paths.
- **What a person sees.** On a tenant host an empty 404, from this middleware or from any page after it, gets the panel's own page when a browser opened it (`StatusPageMiddleware`, WAS-118); the status code stays 404. On the marketing host an unknown address and a closed page get the same page in the public site's frame, the one marketing page besides `/tenant-address-required` that sends `X-Robots-Tag: noindex`. On an order page host it is a plain page in the order page's look that leads to the menu and names nothing of the panel. Scripts, the Print Bridge API, Central Admin and the application host keep the plain answer. See [../frontend/design-system.md](../frontend/design-system.md#not-found-and-not-saved-pages-was-118).

DNS, wildcard DNS, the reverse proxy, the `www.wasla.tr` redirect and TLS certificates are deployment work (WAS-76); see [../operations/deployment.md](../operations/deployment.md#domains-and-https).

### Resolver

**Source:** `src/Wasla.Infrastructure/Tenant/TenantResolver.cs`

- Input: request host
- Lookup: `CentralDb.Tenants` where `PrimaryDomain` matches (lowercased), `IsActive` and `Product` is Orders (WAS-235)
- Result: `ResolvedTenantDto` (Id, Name, Slug, PrimaryDomain)
- In-resolver cache TTL: **5 minutes** (`tenant:{host}`)

### Web middleware

**Source:** `src/Wasla.Web/Middleware/TenantResolutionMiddleware.cs`

- Cache TTL: **5 minutes** (`tenant:{host}`)
- Sets `HttpContext.Items["CurrentTenant"]` to `ResolvedTenantDto`
- Paths answered without tenant resolution: `/admin`, `/signup`, `/checkout`, `/pilot`, static assets, `/api/print-bridge`, `/hubs/print-bridge` and health/swagger; see the [host and path policy](#host-and-path-policy)
- Classifies the `Host` header with the [host contract](#host-contract-was-66); `X-Forwarded-Host` is never applied
- Marketing hosts (the marketing domain, `www.{domain}`, and in Development `localhost` and raw IPs) skip tenant resolution for normal public routes; `/auth` on a marketing host redirects to tenant-address guidance
- The application host redirects every non-bypass path to `/tenant-address-required`
- Order page hosts (`{slug}.{OrderPageBaseDomain}`) are looked up under the tenant host with the same label; `OrderPageHostMiddleware` ran before
- Tenant hosts are `{slug}.{ApplicationBaseDomain}`, looked up by the normalized host. If no tenant exists: checks pending registration, else redirects to tenant-not-found. That outcome is kept in the [unknown-host cache](#unknown-host-cache)
- Invalid hosts redirect to tenant-not-found without any lookup
- Does **not** create databases, run migrations, or provision tenants

### API middleware

**Source:** `src/Wasla.Api/Middleware/TenantResolutionMiddleware.cs`

- Same `Items["CurrentTenant"]` key and **5-minute** host cache
- Same host contract as Web (WAS-66): the host is classified with `WaslaHostClassifier` (local hosts only in Development) before any lookup, and only exactly `{slug}.{ApplicationBaseDomain}` is looked up, by its normalized host
- `/health/*` and `/swagger` (mapped only in Development) answer on any host; `/api/print-bridge/*` (device-token authentication) answers on the marketing, `www`, application and tenant hosts and is a plain 404 on invalid hosts. Prefixes match whole path segments
- Every other path on a host that is not a tenant host (marketing, `www`, the application entry, order page hosts, reserved, extra-label, look-alike and arbitrary hosts, and `localhost`/IPs outside Development) → HTTP 404 `"Tenant not found"` without a CentralDb lookup, even when CentralDb holds a tenant whose stored domain is exactly that host
- Unknown tenant address → the same 404 (no pending-registration UX redirects), kept in the [unknown-host cache](#unknown-host-cache)
- Does **not** provision databases

### Unknown-host cache

**Source:** `src/Wasla.Infrastructure/Tenant/TenantHostMissCache.cs` (WAS-90), used by both middlewares.

The `Host` header is chosen by the client, so without this every request with an invented tenant-looking host was at least one CentralDb query (Web: two, tenant and pending registration).

- A host that resolves to no tenant is remembered with what was found (nothing, or a pending registration for the Web redirect) for **60 seconds** (`TenantResolution:MissCache:Ttl`). Repeated requests for it within that time do not query CentralDb.
- Requests for the same host that arrive while its lookup runs wait for that one lookup. The lookup is not cancelled when the request that started it ends. A lookup that fails (CentralDb down) is not remembered.
- The cache holds at most **10,000** hosts (`TenantResolution:MissCache:MaxEntries`). When it is full, a further miss is answered correctly but not remembered until entries expire, so random hosts cannot grow memory beyond the bound.
- The key is the host exactly as `TenantResolver` looks it up: in Web the normalized tenant host of the [host contract](#host-contract-was-66) (trimmed, lower-cased, one trailing dot removed, no port); in Api the trimmed, lower-cased `Request.Host.Host`. An entry can only answer for the host that produced it, and a miss is never served for a tenant's own host. Web looks up only valid tenant hosts, so invalid hosts never reach this cache there. `X-Forwarded-Host` is never applied. Tenants are not stored here; they stay in the 5-minute tenant cache.
- **Trade-off:** a tenant created (or reactivated) for a host that was just requested shows as unknown for at most the TTL, and a pending registration's redirect can be up to the TTL old. Both settle on their own; there is no manual invalidation.
- Validated at startup: `Ttl` from `00:00:01` to `00:10:00`, `MaxEntries` from 1 to 1,000,000. Process-local, like the other caches below.

### CurrentTenant

**Sources:**

- `src/Wasla.Web/Tenant/CurrentTenantService.cs`
- `src/Wasla.Api/Tenant/CurrentTenantService.cs`

Both read `HttpContext.Items["CurrentTenant"]` only. They do not query CentralDb themselves.

Authorization handlers that need tenant scope compare the authenticated `TenantId` claim to this resolved tenant (see authentication / roles docs).

## TenantDbContextFactory and secrets

**Source:** `src/Wasla.Infrastructure/Persistence/Tenant/TenantDbContextFactory.cs`

Current implementation:

1. Loads the `Tenant` row from CentralDb by id
2. Decrypts `EncryptedConnectionString` via `ISecretManager`
3. Builds SQL Server `DbContextOptions` and returns a new `TenantDbContext`
4. Caches options builders per tenant id in-process

**Encryption:** `src/Wasla.Infrastructure/Security/AesSecretManager.cs`

- Master key environment variable name: `ENCRYPTION_MASTER_KEY` (Base64, 32 bytes when decoded)
- Web and API call `AesSecretManager.ValidateMasterKeyOrThrow()` at startup
- Do not log plaintext connection strings, decrypted secrets, or the master key

### Serializable transactions and pooled sessions (WAS-206)

SQL Server keeps a session's isolation level after the transaction that set it. The connection pool's reset (`sp_reset_connection`) clears temporary tables and `SET` options such as `LOCK_TIMEOUT`, but not the isolation level. Measured on LocalDB 2025 (17.0.4025) with Microsoft.Data.SqlClient 5.1.5 (Web, Worker, Api) and 5.2.1 (CLI, tests): after a serializable transaction ended by commit, rollback, disposal, an exception or a cancelled command, the pooled session went back at `Serializable`. The next request's ordinary EF reads and single-statement `SaveChanges` on it then ran serializable and held key-range locks, until that session's next explicit transaction (`BeginTransactionAsync()` without a level runs read committed). The versions in use since WAS-397, 5.1.9 (Web, Worker, Api) and 5.2.3 (CLI, tests), do the same after a commit, a rollback and a disposal (measured on LocalDB 2019, 15.0.4382).

Every serializable transaction therefore begins with `SerializableTransaction.BeginAsync` (`src/Wasla.Infrastructure/Persistence/SerializableTransaction.cs`). It sets the session back to read committed inside the transaction, right before it commits or rolls back, also when it is disposed without a commit. What the transaction read before that keeps serializable protection until it ends. A disposal without a commit raises nothing when SQL Server or the network has ended the session, so the error that ended the work stays the one that is seen (WAS-383); an error on a living session and a failed rollback are raised. The users are the receipt and reprint jobs, tenant user changes, and Print Bridge setups and moves. SQL Server may end one of two serializable transactions as a deadlock victim (error 1205). The receipt and reprint jobs and the tenant user changes then run again from the start with a new context and transaction, a bounded number of times, through `DeadlockRetry` (`src/Wasla.Infrastructure/Persistence/DeadlockRetry.cs`); any other error is not tried again. `SerializableTransactionSqlServerTests` covers it on SQL Server, `SerializableTransactionEndTests` which errors its disposal raises, and `SerializableTransactionContractTests` keeps other code from asking for `IsolationLevel.Serializable`.

## Provisioning, deletion, and reset boundaries

### Allowed provisioning paths

Provisioning creates the tenant database and CentralDb registry state. Current shared orchestration:

- `src/Wasla.Infrastructure/Services/PendingRegistrationProvisioningService.cs`
- Invoked by:
  - CLI: `provision-signup-request` (`src/Wasla.Cli/CliCommandTree.cs`)
  - Central Admin UI: `PendingRegistrationsController.Provision` (`src/Wasla.Web/Areas/Admin/Controllers/PendingRegistrationsController.cs`)
- The same service prepares a free pilot's tenant (`PilotInvited` registration) without an owner user; the invited owner's completed signup form then activates the first owner account in that existing tenant database. That is a tenant-database write by Web, never database creation ([signup-registration.md](signup-registration.md#pilot-invitations))
- Related CLI onboarding: `add-tenant` (creates registry + DB + first admin)

### Tenant database identity (WAS-93)

Provisioning fails closed on databases it cannot prove it created for the tenant being provisioned.

- **Server-assigned names.** Signup and `add-tenant` assign `Wasla_{Label}_{12 hex}`, where the label is the slug in PascalCase (`Tenant` when empty, a `T` prefix when it starts with a digit) and the suffix is random (`TenantDatabaseNames`). The business name no longer forms the name, so a business called "Central" gets `Wasla_Central_3f9a…`, not the CentralDb catalog `Wasla_Central`. A new name is free when no tenant and no registration in any status uses it.
- **Reserved names.** Before any database work, provisioning and `add-tenant` refuse the CentralDb catalog (compared case-insensitively) and the SQL Server system databases (`master`, `model`, `msdb`, `tempdb`, `mssqlsystemresource`, `distribution`, `SSISDB`, `ReportServer`, `ReportServerTempDB`). An unknown CentralDb catalog is a refusal.
- **Ownership marker.** Right after `CREATE DATABASE`, provisioning stores the database-level extended property `Wasla.TenantDatabaseOwner` = `PendingRegistration:{registrationId}` (signup) or `Tenant:{tenantId}` (`add-tenant`). If the name already exists on the server, the database is reused only when that property names the same registration; a missing or different marker stops provisioning with "will not adopt it", and CentralDb is not written. `--force` does not bypass this. Source: `src/Wasla.Infrastructure/Services/TenantDatabaseOwnership.cs`.
- **Unique `Tenants.DatabaseName`.** Index `IX_Tenants_DatabaseName` (migration `AddTenantDatabaseNameUniqueIndex`). The migration stops with error 50093 and changes nothing if existing rows already share a name; an operator resolves those rows first (the query is in the error). It is not applied automatically.
- **Atomic CentralDb writes.** The tenant row, its membership and the registration's `Provisioned` status are committed in one transaction (`add-tenant`: tenant and membership). A failure leaves the registration `PaymentSucceeded` without a tenant row.
- **Partial failures.** A database created by a failed attempt is not dropped automatically (a timeout after a successful commit must never drop a live tenant). It keeps its marker, so only a retry of the same registration resumes it, and no other tenant can inherit it. If the process stops between `CREATE DATABASE` and writing the marker, the next attempt finds an unmarked database and refuses it; an operator checks that it is empty and removes it.
- **Existing tenants.** Databases created before WAS-93 have no marker and keep their old names. Nothing reads the marker for them in normal operation, migrations or the CLI; only provisioning them again (for example `--force` on a registration marked Provisioned without a tenant row) is refused.
- **Operator review.** Central Admin's pending-registration details show the registration's target `DatabaseName`.
- **Explicit SQL Server.** Tenant databases are created on `--sql-server`, else `TenantDb:ServerInstance` (`TenantSqlServerConfiguration`, WAS-136); no other key is read. Unset, empty or whitespace-only values do not count; with neither, provisioning and `add-tenant` stop before any database work. There is no fallback to LocalDB or `.`; Development configures LocalDB explicitly. A value that is set but malformed (for example containing `;`) stops provisioning instead of falling through to the configured server.
- **One attempt per registration.** Provisioning takes a session-owned SQL Server application lock in CentralDb (`sp_getapplock`, resource `Wasla.ProvisionRegistration.{registrationId}`) before reading the registration, and holds it until it returns (`ProvisioningRegistrationLock`). A simultaneous attempt from any Web or CLI process is refused at once ("in progress") before any database work; a later one reports AlreadyProvisioned. Without it, a second attempt could find the first attempt's marker, resume, and run EF migrations against the same tenant database at the same time. The lock ends with the session, so a crashed process does not leave it held. SQLite unit tests run without it; it was verified against LocalDB.

### Destructive CLI ops (high level)

| Command | Intent |
|---------|--------|
| `delete-tenant` | Delete central tenant record and drop tenant DB (destructive; requires confirm) |
| `reset-tenant-db` | Drop/recreate/migrate one tenant DB; keep CentralDb tenant row (destructive) |
| `migrate-tenant` | Apply pending tenant DB migrations for one tenant |

Full inventory and guards: [../operations/cli.md](../operations/cli.md).

### What resolution must not do

Tenant resolution (Web or API middleware / `TenantResolver`) must **not**:

- Create or delete SQL databases
- Run EF migrations
- Mark pending registrations as provisioned
- Write encrypted connection strings
- Treat payment success as automatic DB creation

Payment success and provisioning remain separate states (see product signup docs / AGENTS rules). Middleware may redirect to pending-signup UX; it must not perform provisioning.

### Signup and checkout access

A registration ID is not secret: the pending-tenant redirect and `/tenant-not-found?host=` reveal it. So the ID alone grants nothing.

- A successful registration draft submit (`POST /signup/draft/submit`, WAS-192, [signup-registration.md](signup-registration.md#submit-boundary)) is the only place that issues ownership proof: a Data Protection payload bound to that one registration ID, with the registration's expiry, in the HttpOnly, SameSite=Strict, host-only cookie `.Wasla.SignupRegistration` (Secure outside Development). It is never put in a URL. Proofs survive restarts and work across instances only when they share the key ring (`DataProtection:KeyPath`, application name `Wasla`).
- `/signup/pending/{id}` shows the status and tenant address to anyone, and the applicant's details and checkout link only to the proven browser. `/checkout/review` and `/checkout/success` redirect anyone else to that status page. `/checkout/failed` and `/checkout/cancelled` are generic. The pending, review, and success pages are sent with `Cache-Control: no-store`.
- `POST /checkout/cancel/{id}` requires the proof; without it the request gets 404 and nothing changes.
- The payment simulator (`POST /checkout/simulate-success|simulate-failed/{id}`, its buttons, and the "payment will be simulated" note) exists only in Development, and only for the proven browser. Elsewhere the endpoints return 404. There is no real payment integration yet; the provider-neutral billing model it will use is in [billing.md](billing.md), and the simulator writes none of it.
- Signup and checkout copy follows the same check (`CheckoutPaymentSimulator`, the host environment, never a request value; WAS-39). In Development the signup form, pending page, payment summary and failed page explain the simulator. Elsewhere they say that payment is not taken on these pages, that the registration awaits payment, and that the panel is prepared after payment is received; no page names a payment provider. There the signup form's submit button reads "Submit registration", `/checkout/review` is titled "Registration summary", and the buttons that lead to it (pending, failed and rate-limited pages) read "View registration summary" / "Return to registration summary". Status text such as "Payment pending" stays; nothing offers to start, continue or return to an online payment.
- A pilot invitation link (`/signup/invite?token=<token>`) is the one way through a closed signup: only the draft it opened, while the invitation is open, reaches the signup page and the draft API ([signup-registration.md](signup-registration.md#pilot-invitations)).
- Public signup can be closed with `Wasla:TenantOnboarding:PublicSignupEnabled` (default `true`; WAS-76, `PublicSignupRequiredAttribute`). When it is `false`, `GET /signup` shows a page saying that online registration is not open yet, with the Instagram contact link and no form; the registration draft API (`/signup/draft*`, `/signup/address-availability`) and the address lookups (`/signup/districts`, `/neighborhoods`, `/streets`) return 404 without a body. A draft write still passes the antiforgery check first, and the 404 comes ahead of model binding and the rate limits, so nothing is created or hashed. There is no form `POST /signup` (it answers 405). `/signup/pending/{id}` and the checkout pages keep working for existing registrations. Production sets it to `false` until a payment provider can complete a signup.
- Every POST validates the antiforgery token. Status changes are compare-and-set on the status that request read, so a concurrent payment, failure, or cancellation is never overwritten (`PendingRegistrationService`).

### Signup abuse limits

Added in WAS-90. Every anonymous request that creates or changes a pending registration is bounded:

| Bound | Default | Where | Over the bound |
|-------|---------|-------|----------------|
| `POST /signup/draft/submit` per client network | 10 per hour (`AuthenticationRateLimiting:SignupSubmission`) | Web rate-limit filter, after antiforgery and before the action | `429` with `Retry-After` and the JSON error `Signup.TooManyAttempts`; the draft is kept and can be submitted later |
| Registration draft writes and creation, code sends and checks, address checks (WAS-192) | See [signup-registration.md](signup-registration.md#limits) | The same filter, and CentralDb counts for the draft, number and global SMS limits | `429` (or `503` for the global SMS volume) with `Retry-After` and a JSON error code |
| Checkout POSTs that change a registration (`/checkout/cancel`, the Development simulator) per client network | 20 per 10 minutes (`AuthenticationRateLimiting:SignupCheckout`) | Same filter | `429` with `Retry-After`: a short page with `Checkout.TooManyAttempts` and a link back to the payment step; the registration is not read or changed |
| Active registrations (Draft, AwaitingPayment, PaymentSucceeded, not expired) per owner email | 3 (`Wasla:TenantOnboarding:MaxActivePendingRegistrationsPerOwnerEmail`) | The draft submit (`PendingRegistrationService.CreateAsync`), under the owner email's lock and before any other lookup or the insert; email compared trimmed and lower-cased, under the collation of the `OwnerEmail` column | `429` with the same JSON error as the network limit, so the response does not say which bound applied |
| Database-name assignment | 2 queries, at most 6 | `PendingRegistrationService`: a random server-assigned name (see [Tenant database identity](#tenant-database-identity-was-93)), one query per table per attempt, up to 3 attempts | `DuplicateDatabaseName` only if all 3 random names are taken |

A paid (`PaymentSucceeded`) registration keeps its slug, domain and database name, counts toward the per-email cap, and still shows the "panel being prepared" status page after its original expiry, until it is provisioned or otherwise resolved (WAS-93). Unpaid registrations still stop reserving at expiry.

A rejected submit creates no registration; the password was hashed once, when the owner section of the draft was saved. The network limits are the shared credential rate limiter ([authentication.md](authentication.md#credential-rate-limiting)), with the same partitions, logging and process-local counters. The per-email cap is read from CentralDb, so it holds across processes and restarts. Since WAS-99 the count, the decision and the insert run in the submit's transaction under the owner email's transaction-owned SQL Server application lock (`PendingRegistrationOwnerEmailLock`), taken before the count, so submits for one email made at the same moment, in any Web process, are counted one after the other. The lock name carries SQL Server's `CHECKSUM` of the email under the column's collation, never the address, so every two spellings the count treats as one email (case, and under the default collation also `ß` and `ss` or full-width letters) share a lock. A submit that finds the email at the cap answers `Signup.TooManyAttempts`, as before. A submit that does not get the lock within 5 seconds writes nothing, keeps its draft unsubmitted and answers `Signup.ProvisioningFailed` (try again); a request cancelled while it waits writes nothing either. The lock is held only for the submit's database work, never while an SMS or email is sent. SQLite tests run without it. The database-name search used to probe numbered names one at a time, about two queries per taken name and up to roughly 20,000 for a popular name.

**Sources:** `src/Wasla.Web/Security/SignupRegistrationOwnership.cs`, `src/Wasla.Web/Controllers/SignupController.cs`, `src/Wasla.Web/Controllers/SignupDraftController.cs`, `src/Wasla.Web/Controllers/CheckoutController.cs`, `src/Wasla.Infrastructure/Services/PendingRegistrationService.cs`, `src/Wasla.Infrastructure/Services/RegistrationDraftService.cs`, tests in `tests/Wasla.UnitTests/Signup/`.

## Platform connections (tenant DB)

Each tenant may have at most one `PlatformConnection` per platform. A second Trendyol GO connection for the same tenant is rejected even when the second row would use a different `StoreId`. Deactivating a connection does not allow another row for that platform; removing it (which deletes the row, see [../integrations/food-platforms.md](../integrations/food-platforms.md#identity)) does. Different platforms may each have one connection. Different tenants have their own databases, so the limit is per tenant.

`StoreId` identifies that tenant's location in the external provider. It is provider configuration, not part of `PlatformConnection` uniqueness, and not how Wasla models multiple physical restaurants. After a connection's first connection its store is locked: the restaurant asks the Wasla team for a store change, and removing the connection and connecting again stays its own step ([../integrations/store-change-requests.md](../integrations/store-change-requests.md), WAS-347). The tenant database enforces one row per platform with unique index `IX_PlatformConnections_Platform`. That index is not filtered by `IsActive`, so a deactivated connection still reserves the platform. `Platform` is immutable after the row is created: an update that posts a different platform is rejected and does not change the stored row. `PlatformConnectionService` rejects a duplicate platform on create.

**Sources:**

- Entity: `src/Wasla.Domain/Entities/TenantDb/PlatformConnection.cs`
- Service duplicate check: `src/Wasla.Infrastructure/Services/PlatformConnectionService.cs`
- EF config / snapshot: `src/Wasla.Infrastructure/Persistence/Tenant/Configurations/TenantDbConfigurations.cs`, `TenantDbContextModelSnapshot.cs`

## Future multi-location direction

Today, one tenant corresponds to one independently operated restaurant location. A business with multiple locations uses separate tenants. A future organization/branch layer may group those tenants for centralized management while preserving tenant database and operational isolation.

That grouping is not implemented. No organization or business-account entity exists. Cross-location dashboards, billing, location switching, and reporting are not current functionality.

Commercially, the planned multi-branch offering belongs to the Enterprise package ([billing.md](billing.md#plans-and-packaging), decisions of 2026-11-17 and 2027-01-02). It still needs technical discovery; this section records a direction, not a design.

Do not model those locations by adding a second `PlatformConnection` for the same platform, and do not add `BranchId` onto orders, platform connections, print jobs, settings, or Live Screen.

## Current Branch record

The tenant database has a `Branch` row with name, address, and an active flag, edited at `/branches`. `AppUser` has an optional `BranchId`. Orders, platform connections, print jobs, and Live Screen do not use that field. The entity comment describes a physical location; that comment is not the multi-location architecture above. Do not extend `Branch` into a second restaurant inside the tenant.

## Cache TTL summary

| Location | Key pattern | TTL |
|----------|-------------|-----|
| `TenantResolver` | `tenant:{host}` | 5 minutes |
| Web `TenantResolutionMiddleware` | `tenant:{host}` | 5 minutes |
| API `TenantResolutionMiddleware` | `tenant:{host}` | 5 minutes |
| `TenantHostMissCache` (Web and API, hosts without a tenant only) | the host, lower-cased | 60 seconds, at most 10,000 hosts |

## Related docs

- [authentication.md](authentication.md)
- [terminology.md](../product/terminology.md)
