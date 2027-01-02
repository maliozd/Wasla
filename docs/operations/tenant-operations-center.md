# Tenant Operations Center (central Admin)

## Purpose and scope

The Tenant Operations Center is the read-only operational view of the central Admin area for Wasla Orders. It answers which tenants exist, which are unhealthy, which registrations wait for payment or provisioning, and, for one selected tenant, whether its database, providers, orders and Print Bridge devices are working.

It owns the `/admin`, `/admin/restaurants` and `/admin/restaurants/{id}` pages. It does not own signup, provisioning, migrations, provider credentials or Print Bridge setup, and it is not Wasla POS.

## Pages

| Page | Reads | Notes |
|------|-------|-------|
| `/admin` overview | CentralDb only | What waits for the team, tenant, Print Bridge and registration totals with their parts, the five longest-waiting paid registrations, recent tenants |
| `/admin/restaurants` list | CentralDb only | Search, filters, sort, server-side pagination |
| `/admin/restaurants/{id}` detail | CentralDb + that one tenant database | What needs attention, orders, providers, Print Bridge, account, mode and automation, and the technical details (database, migrations, provider mode), closed while the database is reachable and up to date |

The writes are on the detail page: activate, deactivate, the business's package ([../architecture/billing.md](../architecture/billing.md#current-behavior), WAS-430; going to Starter asks first, because automatic approval, reports and menu and store management stop at once), its courier package ([../orders/couriers.md](../orders/couriers.md#the-package), WAS-381; it counts at once and deletes nothing, so it asks nothing), and its right to the own order channel ([../orders/own-channel.md](../orders/own-channel.md#the-right), WAS-412; ending it asks first, because the order page closes at once). Deactivating asks for confirmation first, because the business stops: its users cannot open the panel, its orders do not reach Wasla and its receipts are not printed. Each change is logged once with the admin's id, the tenant and the new state (`Central Admin {AdminUserId} set tenant {TenantId} ({Slug}) active state to {IsActive}`; the id is `CentralAdminUsers.Id` in CentralDb). The log is the only record of who did it: CentralDb keeps the state, not its history.

**What waits for the team.** `ICentralAdminWaitingWorkService` counts five things in CentralDb, each with the time the longest-waiting one started to wait, and the menu shows the counts on every Admin page:

| Count | What it counts | Waits since |
|-------|----------------|-------------|
| Pending registrations | Paid, without a tenant | The payment |
| Yemeksepeti setups | Not retired, with the operator's step next: requested, or a first order that was not routed (`YemeksepetiLinkRules.WaitsForOperator`) | The request or the problem |
| Store changes | Open requests | The request |
| Web orders | Open [requests to publish an order page](../orders/own-channel.md#publishing-for-the-first-time-was-410) of active businesses on Wasla Orders with the right | The request |
| Contact messages | Messages whose e-mail notification needs attention (`ContactNotificationRetry`) | The message |

A contact message has no read or answered state, so its count is not the number of unanswered messages. The overview lists the same five and the tenants whose last recorded migration failed: what has waited a day or longer first, in the danger colour. A count that cannot be read is left out of the menu, and the page still opens.

**Times.** The overview, the list and the detail show Turkey time in the page culture; the other Admin pages still show UTC and say so.

An unknown address or record under `/admin` answers 404 with a page inside the Admin layout (`AdminNotFoundPageAttribute`, `NotFoundController`). Without a Central Admin session the 404 of an unknown address stays empty.

## Data access boundaries

- **No fan-out.** The overview and the list never open a tenant database. A tenant whose database is down does not affect them.
- **Query budget (CentralDb).** Every Admin page: the menu's five waiting counts (tag `Central Admin menu: waiting work`), read once per request. Overview: four aggregate queries plus the attention list (five). List: count, page and per-page device counts (three), plus one existence check only when a filtered result is empty. Detail: the tenant, membership and registration (three), then one aggregate row of device counts and one page of at most 50 device rows (five; four for a tenant without devices), and the own order channel's last change and requests (two more, and up to two for the payment day once its page was published). No list of device ids is read or sent, so the rows and parameters that cross the connection do not grow with the devices; on SQL Server both device statements scan the device table's clustered index (the WAS-205 device reads in [print-bridge.md](../integrations/print-bridge.md)).
- **Selected-tenant reads only.** The detail page opens exactly one tenant database, resolved through `ITenantDbContextFactory` by the id of the CentralDb row just read. Nothing from the request (database name, connection string, sort field) reaches a query unvalidated.
- **Tenant read budget.** One explicit connection open, then twelve read-only commands in total: the migration history (existence check and read), settings, users, connections, recent sync failures, four order counts and two print-job counts. No tracking, no writes.
- **Timeouts.** The whole tenant read is bounded at 5 seconds (`TenantOperationalHealthOptions.Timeout`), with the same command timeout and a hard stop even if the driver ignores cancellation. The probe connection disables SqlClient connection retries and uses a connect timeout one second under the deadline, set on that context only; the stored connection string and normal application connections are unchanged.
- **Concurrency.** Concurrent requests for the same tenant share one in-flight read. Nothing is cached after it finishes. A caller that cancels stops waiting; the shared read ends at its own deadline.

## Health states

| Database state | Meaning |
|----------------|---------|
| Reachable | The database answered; sections were read |
| Not configured | The CentralDb row has no stored connection details |
| Unavailable (`Unreachable`) | Server or database could not be reached, including a missing database (SQL error 4060) |
| Timed out | The read did not finish within the deadline |
| Connection details unreadable | The stored value could not be decrypted or parsed (for example a different `ENCRYPTION_MASTER_KEY`) |
| Unknown (`Failed`) | Unexpected failure; see server logs |

Migrations compare the database's `__EFMigrationsHistory` with the migrations this build ships: Up to date, Pending (with count), Database newer than app, or Unknown. A section that cannot be read (typically because a pending migration has not created a column) is shown as unreadable while the rest of the page renders.

Provider connections: Healthy, Disabled (the connection is inactive, an internal state; no restaurant switch stops order intake since WAS-343), Paused after repeated failures (circuit open), Failing (consecutive failures), Not synced yet, Sync overdue (no successful sync for more than 10 minutes; an Admin presentation threshold, not a Worker setting). Mock/Real is the process's `Platforms:ProviderMode` and the registered client per platform: a client marked `IMockFoodPlatformClient` is Mock, any other is Real.

Print Bridge presence uses the canonical `PrintBridgeConnectionStatusCalculator`: Online when the last heartbeat is at most 120 seconds old, Stale up to 5 minutes, Offline after that; Never connected and Disabled are shown separately. Removed devices are excluded. A tenant may have any number of devices (there is no device limit), so the detail page lists them 50 per page, active devices first and then by name (`?devicesPage=`, previous and next links under the list; a page that does not exist shows the nearest one). The guidance (no device, auto receipt without a device, offline, jobs queued without an online device) reads counts over all of the tenant's devices, never the page shown. Before this change the list was cut at 50 devices with no way to see the rest.

## Secret redaction

- Queries project only displayed columns. Encrypted connection strings, token hashes, password hashes, provider API keys and secrets, supplier ids, executor e-mails, IP addresses, installation ids and print payloads are never selected. The connection-details check returns a boolean computed in the database.
- The Contact messages pages (`/admin/contact-messages`, 50 per page newest first, and its detail) read only `ContactMessages` (the list a count and one page, the detail one query); the list shows no e-mail address or message text, the detail shows the message as text with its line breaks and a reply link. The list filters to pilot applications (`?kind=pilot`) or contact messages (`?kind=contact`) with the `(Topic, CreatedAtUtc)` index, or to notifications that need attention (`?kind=attention`: failed, not configured, or started more than 15 minutes ago without an outcome, the same rule as the resend); a pilot application's detail adds its city, read from the city catalog in the same query. The detail's "Send notification again" (antiforgery, Central Admin only) appears for those notifications and claims one attempt at a time; an attempt that cannot tell whether the SMTP server took the email can lead to a second copy ([pilot-applications.md](pilot-applications.md#notification-and-its-failure)). A pilot application's detail also shows the team's status, its last activity and when it may be deleted, and offers the status change, "Record a contact" and the data subject request actions (find, download as JSON, correct, delete with a destruction record), all posted with the antiforgery token (WAS-222, [pilot-applications.md](pilot-applications.md#data-subject-requests)).
- The Pending Registrations pages (`/admin/pending-registrations` and its detail, WAS-38) follow the same rule with one CentralDb query each. Neither selects the registration's password hash or simulated payment reference, or a tenant's connection string. The list selects the owner's name but no contact fields and reads no tenant row; the detail selects the contact and address fields it shows plus the linked tenant's primary domain, and its provision action uses that same projection. Provisioning reads the full registration only inside `PendingRegistrationProvisioningService`.
- `LastMigrationResult`, sync error messages and integration error messages contain raw exception text and are never shown; only their outcome (succeeded/failed/not recorded) is.
- Logs for failed health reads contain the tenant id, the state, the exception type name and the SQL error number. Never the message.
- Tests plant marker secrets in every sensitive column and assert they appear in no rendered page, response model or selected SQL.

## Authorization

The pages use the existing central-admin attribute `[Authorize(AuthenticationSchemes = AuthSchemes.CentralAdmin)]`. Anonymous requests and tenant sessions (even with a forged role claim) are redirected to `/admin/login`. Unknown ids, registration ids and malformed ids return 404.

Every Central Admin request is revalidated against the admin's row in CentralDb (WAS-37): a session whose admin was deactivated or deleted, or whose password was reset, is signed out and redirected to `/admin/login` on its next request. The check reads only `CentralAdminUsers`, never a tenant database. If CentralDb cannot be read during that check, the request gets the global error page instead of the Admin error panel. See [../architecture/authentication.md](../architecture/authentication.md#central-admin-session-revalidation).

## Troubleshooting

| Observation | Next step |
|-------------|-----------|
| Database unavailable or timed out | Check SQL Server, that the tenant database exists and accepts the configured login; run `migration-status` |
| Connection details unreadable | Check that this server uses the `ENCRYPTION_MASTER_KEY` that provisioned the tenant |
| Migrations pending | Apply with `migrate-tenant` / `migrate-all-tenants` following [deployment.md](deployment.md#release-order-migrate-every-database-first) |
| Sync overdue or never synced | Check that `Wasla.Worker` is running |
| Paused after repeated failures | Check the platform's status; the owner verifies the connection's credentials |
| Print Bridge offline with queued jobs | The restaurant checks the Print Bridge computer; jobs are picked up on reconnect |

The page only reads. It never migrates, repairs, retries, provisions or changes payment, provider or device state.

## Source map

| Concern | Location |
|---------|----------|
| Contracts | `src/Wasla.Application/Abstractions/Admin/TenantOperationsContracts.cs` |
| Rules (migrations, provider health, guidance) | `src/Wasla.Application/Admin/TenantOperationsRules.cs` |
| CentralDb reads | `src/Wasla.Infrastructure/Services/CentralAdminTenantOperationsService.cs` |
| Tenant health read | `src/Wasla.Infrastructure/Services/TenantOperationalHealthReader.cs` |
| Controllers and views | `src/Wasla.Web/Areas/Admin/` |
| Waiting counts | `src/Wasla.Infrastructure/Services/CentralAdminWaitingWorkService.cs` |
| Admin menu | `src/Wasla.Web/Areas/Admin/AdminSidebarViewComponent.cs` |
| Admin styles (the mark, the counts; the pages) | `src/Wasla.Web/wwwroot/css/wasla-admin-layout.css`, `wasla-admin-operations.css` |
