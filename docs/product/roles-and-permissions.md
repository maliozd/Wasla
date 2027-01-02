# Roles and permissions

## Purpose and scope

This document records the **server-side** tenant authorization matrix currently registered in Wasla.Web. It owns role → policy mappings and the user-management rules (acting Owner, own account, last Owner). It does not redefine cookie schemes (see [authentication.md](../architecture/authentication.md)).

UI may hide buttons; **hiding UI is not authorization**. Controllers and services enforce policies/handlers.

## Roles

**Source:** `src/Wasla.Domain/Enums/UserRole.cs`

| Role | Value | Status |
|------|-------|--------|
| Owner | 1 | Active |
| Manager | 2 | Active |
| Kitchen | 3 | Active |
| Cashier | 4 | Active |
| Viewer | 5 | Active |
| Staff | 100 | `[Obsolete]` — not assignable in current tenant user APIs; not included in any policy below; not a session role: a stored Staff user's session is rejected on the request after login (Web redirects to `/auth/login`, the API answers 401) |

Assignable roles for create/update (`TenantUserRoleService` / `TenantUsersController`): Owner, Manager, Kitchen, Cashier, Viewer only.

The local CLI command `create-user` assigns the same five roles by name and applies the same password policy. It is a server operator's tool without an acting user, so the acting-Owner rules below do not apply to it; see [../operations/cli.md](../operations/cli.md#tenant-users).

## How enforcement works

1. Policies and the roles each admits are defined once, for Web and API, in `WaslaTenantPolicies` (`src/Wasla.Application/Security/WaslaTenantPolicies.cs`). Web's `TenantPolicies` (`src/Wasla.Web/Security/TenantPolicies.cs`) only aliases those names
2. Web `Program.cs` and the API's `AddWaslaApiTenantAuthentication` both register every policy from that table with `AddWaslaTenantRolePolicies` (`src/Wasla.Infrastructure/Security/TenantRoleRequirement.cs`) as a `TenantRoleRequirement`
3. Before any policy runs, the tenant session is revalidated against the user's row in the tenant database, by Web and API alike: it must belong to this tenant, the user must exist, be active, and still have the cookie's role and security stamp, and the cookie's stored login session must exist for that user and not have been logged out. Otherwise the request is anonymous. See [authentication.md](../architecture/authentication.md#tenant-session-revalidation)
4. `TenantRoleAuthorizationHandler` succeeds only when:
   - `ICurrentTenantService.CurrentTenant` is present
   - Claim `TenantId` occurs once, parses and equals that tenant’s id
   - Role claim (`ClaimTypes.Role` or `"Role"`, each at most once and equal when both are present) is exactly the name of one of the policy’s allowed roles (`Owner`, not `owner`, `1` or `Owner, Manager`)
5. Navigation visibility mirrors the same policies through `TenantNavigationAuthorizationService` (still via `IAuthorizationService`, not a second rule set)

## Policy matrix (Web and API registration)

**Source of truth:** `WaslaTenantPolicies.AllowedRoles` (`src/Wasla.Application/Security/WaslaTenantPolicies.cs`), registered by Web `Program.cs` and by Wasla.Api.

| Policy | Owner | Manager | Kitchen | Cashier | Viewer |
|--------|:-----:|:-------:|:-------:|:-------:|:------:|
| `TenantOwner` | ✓ | | | | |
| `TenantManagerOrOwner` | ✓ | ✓ | | | |
| `CanManageTenantUsers` | ✓ | | | | |
| `CanManageTenantSettings` | ✓ | | | | |
| `CanManagePrintBridgeDevices` | ✓ | | | | |
| `CanManageDeviceSecurity` | ✓ | | | | |
| `CanViewOrders` | ✓ | ✓ | ✓ | ✓ | ✓ |
| `CanManageOrders` | ✓ | ✓ | ✓ | ✓ | |
| `CanManualPrint` | ✓ | ✓ | | ✓ | |
| `CanViewLiveScreen` | ✓ | ✓ | ✓ | ✓ | ✓ |
| `CanViewReports` | ✓ | ✓ | | | ✓ |
| `ManagePlatformConnections` (named policy) | ✓ | | | | |
| `CanManagePlatformStoreAndMenu` (WAS-268) | ✓ | ✓ | | | |
| `CanAnswerRefundRequests` (WAS-379) | ✓ | ✓ | | ✓ | |
| `AuthenticatedTenantUser` (any assignable role; used by the API's `/api/auth/me` and Web's Account settings, WAS-301) | ✓ | ✓ | ✓ | ✓ | ✓ |

Obsolete `Staff` is not listed in any of these policies.

**Couriers are not a role** (WAS-373). A courier has no `AppUser`, no session and no panel access. Adding, connecting and removing couriers is the Owner's (`TenantOwner`, WAS-381, [../orders/couriers.md](../orders/couriers.md)). Giving orders to couriers and the restaurant's other delivery steps need `CanManageOrders` ([../orders/couriers.md](../orders/couriers.md#giving-orders-to-couriers)).

## Surface mapping (server-side)

These are the primary Web surfaces that apply the policies (not an exhaustive action list):

| Capability | Policy | Typical controllers / routes |
|------------|--------|------------------------------|
| View orders / history | `CanViewOrders` | `OrdersController` class-level |
| Mutate order lifecycle | `CanManageOrders` | Order action endpoints on `OrdersController` |
| Confirm before Approve and Mark ready (own choice) | `CanManageOrders` | `OrderActionPreferenceController` |
| Answering a refund request, which can pay money back (WAS-379); everyone with `CanViewOrders` sees it | `CanAnswerRefundRequests` | `OrdersController.AnswerRefund` |
| Live Screen view / poll, including the read-only effective automation states, the receipt printing warning (counts and a problem per order only, WAS-340) and the restaurant logo image | `CanViewLiveScreen` | `/orders/live-display`, `/orders/live-screen`, `/orders/live-data`, `GET /restaurant-logo` |
| Manual print / reprint | `CanManualPrint` | Orders print actions; some Print Bridge job actions |
| Live receipt print status | `CanManualPrint` | `GET /orders/{id}/print-state`; the hub's `print-status` group ([../architecture/realtime.md](../architecture/realtime.md#the-hub)) |
| Live Screen invalidation | `CanViewLiveScreen` | The hub's `live-screen` group; the hub itself admits the roles of either stream (`CanReceiveLiveTenantUpdates`) |
| Order automation settings (order intake has no setting, WAS-343) | `TenantManagerOrOwner` | Orders order-settings endpoints; `OrderSettingsController`; nav `CanManageOrderSettings` |
| Platform, receipt printer and branch settings pages, and Account settings' Restaurant section (the restaurant logo upload, background style and removal) | `CanManageTenantSettings` | `PlatformConnectionsController`, `ReceiptPrinterSettingsController`, `BranchesController`; on `AccountSettingsController` the Restaurant section and the `logo`, `logo/remove` and `logo/background` actions |
| A connection's store change request and its withdrawal (WAS-347); the Wasla team decides in Central Admin (`StoreChangesController`, Central Admins only) | `CanManageTenantSettings` | `StoreChangeRequestsController`; see [../integrations/store-change-requests.md](../integrations/store-change-requests.md) |
| The signed-in user's own Account settings: profile, name, password, email language (WAS-300) and the browser's panel language and theme (WAS-301) | `AuthenticatedTenantUser` (every role) | `AccountSettingsController` class-level; nav `CanOpenAccountSettings` |
| Team / users | `CanManageTenantUsers` | `TenantUsersController` |
| Print Bridge devices | `CanManagePrintBridgeDevices` | Device management actions on `PrintBridgeController` |
| Print Bridge device security (tokens, etc.) | `CanManageDeviceSecurity` | Security-sensitive Print Bridge actions |
| Dashboard / reports and their CSV, PDF and Excel export (`GET /reports/export`, WAS-184), and the user's own report emails (`/reports/schedule`, WAS-215) | `CanViewReports` | `DashboardController`, `ReportsController`, `ReportMailController`; read again when an email goes out |
| Platform branch status, product sale status and one product's price (WAS-295): the branch and menu screens and every branch, product or price write | `CanManagePlatformStoreAndMenu`, plus an active Orders tenant | `PlatformManagementController` (the entry page), `PlatformBranchController` (the branch card, A2 WAS-273) and `PlatformMenuController` (the menu screen, B2 WAS-274); nav `CanManagePlatformStoreAndMenu`. See [Platform branch and menu management](#platform-branch-and-menu-management-was-268) |
| Couriers: the list, adding, connection codes, disconnecting a phone, removing (WAS-381) | `TenantOwner`, plus an open courier package (`[CourierModuleRequired]`, 404 otherwise) | `CouriersController`, a tab of Deliveries. A Central Admin sets the package itself |
| Assignment (WAS-384): giving orders to couriers, taking them back, a courier who leaves again, not delivered | `CanManageOrders`, plus an open courier package (`[CourierModuleRequired]`, 404 otherwise) | `DeliveriesController`; nav `CanOpenDeliveries` |
| Closing an order whose package came back (WAS-384) | `CanManageOrders`, also without a courier package | `OrdersController.CloseUndelivered` |
| Opening the own order channel, with a preview of its page (WAS-410) | `CanManageTenantSettings` (the Owner), only while the channel is released and the business does not have the right | `OwnChannelIntroductionController`; nav `CanOpenOwnChannel` |
| Asking for the order page's first publishing (WAS-410) | `CanManageTenantSettings` (the Owner), with the [right](../orders/own-channel.md#the-right); closing and opening it afterwards is the Manager's too | `OwnChannelController.RequestPublishing` |
| Looking up and asking for a domain of the restaurant's own (WAS-424) | `CanManageTenantSettings` (the Owner), with the [right](../orders/own-channel.md#the-right); a Manager reads that it was asked for | `OwnChannelDomainController` |
| The own order channel: its setup page with the preview (WAS-410), settings, publishing, stopping and opening again (WAS-412), and its menu (WAS-415) with the two imports (WAS-425, WAS-426) | `TenantManagerOrOwner`, plus the right to the channel (`[OwnChannelRequired]`, 404 otherwise) | `OwnChannelController`, `OwnChannelPreviewController`, `OwnChannelMenuController` and `OwnChannelMenuImportController`; nav `CanManageOwnChannel`. Who opens and ends the right: ([../orders/own-channel.md](../orders/own-channel.md#the-right)) |

`PrintBridgeController` is authenticated under the tenant scheme; individual actions apply device vs security vs manual-print policies as above.

`BranchesController` is a settings page inside the current tenant. It is not a multi-location model. Extra restaurant locations are separate tenants. See [tenancy.md](../architecture/tenancy.md).

Central admin uses scheme `WaslaCentralAdmin` and is outside this tenant role matrix.

## Platform branch and menu management (WAS-268)

**Source:** `WaslaTenantPolicies.CanManagePlatformStoreAndMenu`, `IPlatformManagementGate` (`src/Wasla.Application/Abstractions/PlatformManagement/`) and `PlatformManagementRequiredAttribute` (`src/Wasla.Web/Security/`). The rules come from the decision record, [platform-store-management.md](../integrations/platform-store-management.md#roles-and-tenant-check).

- **Policy.** `CanManagePlatformStoreAndMenu` admits Owner and Manager (owner decision 2026-11-29). Kitchen, Cashier and Viewer are refused.
  - It is not `ManagePlatformConnections`. That policy stays Owner-only, means connection and credential management, and no controller uses it.
  - Platform connections and their credentials keep `CanManageTenantSettings`.
- **The package decides.** An active tenant assigned to Wasla Orders may use it when its package is Pro or Enterprise (owner decision 2027-01-02, [billing.md](../architecture/billing.md#plans-and-packaging)); no other setting or list narrows it.
- **Server-side check.** `IPlatformManagementGate.CheckTenantAsync` reads CentralDb again and requires the tenant to be active and assigned to Orders (`ITenantProductReader.IsActiveOrdersTenantAsync`, the rule of the Worker's tenant list). A tenant that is missing, inactive, on POS or between the products is refused, also while tenant resolution still holds it in its cache.
- **Web entry points** carry three attributes:
  - `[Authorize(Policy = CanManagePlatformStoreAndMenu)]` in the tenant area;
  - `[PlatformManagementRequired]`, the tenant check;
  - on every write, `[ValidateAntiForgeryToken]`.
- **Order of the answers.**
  1. No session, or another tenant's session: sign-in.
  2. A role outside the policy: the access-denied page.
  3. A write without a valid antiforgery token: 400.
  4. A tenant that is inactive or not on Orders: 404 without a body. The action, its service and the provider are not reached.
  5. A package that does not include it: 403, with the page about the package for a page address and without a body for a write. Nothing else is reached either.
- **Not covered here.** The tenant check does not check the platform connection or the platform's capability. The Application service (C4, WAS-269) checks that the connection is this tenant's and active, and answers another tenant's connection or product as "not found".
- **Worker.** A Worker round visits every active Orders tenant (`IPlatformManagementGate.ListTenantsAsync`, read from CentralDb every round) and checks each with `CheckTenantAsync` before any provider call, so a tenant deactivated or moved off Orders after the list was read is skipped (C5, WAS-272).
- **Web only in M1.** No Api endpoint exists. A later one uses the same Application service and policy.
- **Central Admin** is unchanged and stays read-only.
- **Tests.**
  - `PlatformManagementEndpointContractTests` reads every endpoint Web maps. A platform management endpoint must be in the tenant area, admit exactly this policy, carry the tenant check and validate antiforgery on writes. Every real one must also be in the HTTP matrix.
  - `PlatformManagementWebAccessTests` runs that matrix through the real tenant pipeline: every role, another tenant's session, and a tenant that has left Orders or has been deactivated. Every case runs on each listed entry point.
  - The matrix runs on a test-only probe endpoint and on every entry point listed in `PlatformManagementWebAccessTests.RealEntries`: the entry page, the branch card read and the branch status write of A2 (WAS-273), the menu read and the product status write of B2 (WAS-274), the two checks the screens make while a command is under way (WAS-280), and the product price write and its check (WAS-295), against one seeded Trendyol GO connection.
- **Navigation.** The sidebar links (`TenantNavigationPermissions.CanManagePlatformStoreAndMenu`) need the policy in a resolved tenant. They stay visible for a business with Starter, with a small "Pro" mark (the package is read from CentralDb for it). Neither hiding nor the mark is the check.

## Sidebar navigation

**Source:** `_TenantLayout.cshtml`, `_TenantSettingsNav.cshtml` and `_TenantSidebarFooter.cshtml` (`src/Wasla.Web/Areas/Tenant/Views/Shared/`), with the permissions of `TenantNavigationAuthorizationService`, read once per page.

The tenant sidebar groups its links. Store status, Menu and products and Web orders follow Operations as links of their own, without a group heading. Each link is shown only with the policy of the page it opens, and a group with no link the user may open is not rendered, heading included. Hiding a link is not the check: every page enforces its own policy.

| Group | Link | Route | Policy |
|-------|------|-------|--------|
| Operations | Dashboard | `/dashboard` | `CanViewReports` |
| | Orders | `/orders` | `CanViewOrders` |
| | Live Screen (new tab) | `/orders/live-display` | `CanViewLiveScreen` |
| | Deliveries | `/deliveries` | `CanManageOrders`, only while the business has a courier package |
| | Reports | `/reports` | `CanViewReports` |
| (no heading) | Store status | `/platform-management` | `CanManagePlatformStoreAndMenu` |
| | Menu and products | `/platform-management/menu` | `CanManagePlatformStoreAndMenu` |
| | Web orders | `/own-channel` | `TenantManagerOrOwner`, only while the business has the [right](../orders/own-channel.md#the-right) |
| | Web orders | `/own-channel/introduction` | `CanManageTenantSettings`, only without the right and while the channel is released |
| Receipt printing | Devices | `/print-bridge/devices` | `CanManagePrintBridgeDevices` |
| | Printing setup | `/print-bridge/setup` | `CanManageDeviceSecurity` |
| | Receipt and printer settings | `/settings/receipt-printer` | `CanManageTenantSettings` |
| Setup and settings | Platform connections | `/platform-connections` | `CanManageTenantSettings` |
| | Branch details | `/branches` | `CanManageTenantSettings` |
| | Users | `/settings/users` | `CanManageTenantUsers` |
| | Order settings | `/settings/orders` | `TenantManagerOrOwner` |
| | Account settings | `/settings/account` | `AuthenticatedTenantUser` (every role, WAS-301) |
| | Logout | `POST /auth/logout` | a signed-in user |
| Foot | Help and guides | `/help` | `CanViewOrders` |

- **Menu and products** is the current link on its entry and on a connection's menu (`/platform-management/connections/{id}/menu`, which the branch card's "Open the product menu" opens); **Store status** on the rest of `/platform-management`. **Platform connections** is current on its list and on a connection's pages (`/platform-connections/...`).
- **Setup and settings** is a disclosure button with its links. It is closed unless the current page is one of them, and the choice is not stored. Logout is its last item.
- Every role reaches its own Account settings through this group's link, the same entry as the Owner's (owner decision of 2026-12-17, WAS-301), so every signed-in user has the group. A session without any of its links would get the Logout button in the foot instead, so every signed-in user has exactly one Logout.
- What each role sees today:
  - Owner: every group.
  - Deliveries stands in Operations for the Owner, the Manager, the Kitchen and the Cashier only with a courier package, which no business has yet.
  - Web orders stands below Menu and products for the Owner and the Manager with the right to the channel. Without it the Owner sees the link once the channel is released, and it leads to the [introduction](../orders/own-channel.md#the-introduction-was-410).
  - Manager: Operations, Store status and Menu and products, and Setup and settings with Order settings, Account settings and Logout.
  - Kitchen and Cashier: Orders and Live Screen, and Setup and settings with Account settings and Logout.
  - Viewer: the four Operations links, and Setup and settings with Account settings and Logout.
- `TenantSidebarNavigationWebTests` renders the sidebar for every role through the real tenant pipeline.

## Help and guides

**Source:** `HelpTopics` (`src/Wasla.Web/Models/Help/HelpTopics.cs`), drawn by `Views/Help/Index.cshtml` (WAS-291).

Every role opens `/help`, and the server leaves out the topics of pages and actions the user's policies do not admit. The table of contents and the content are drawn from one list, and a group without a topic is left out. The anchors (`help-…`) are stable.

| Topics | Policy |
|--------|--------|
| Connecting Trendyol Go and Yemeksepeti, managing connections, how orders arrive, API details, connection problems | `CanManageTenantSettings` |
| Installing Print Bridge | `CanManageDeviceSecurity` |
| Print Bridge devices, choosing a printer, test print | `CanManagePrintBridgeDevices` |
| Approving an order, marking it ready | `CanManageOrders` |
| Live Screen overview, how long delivered orders stay | `CanViewLiveScreen` |
| Preparation, courier pickup, delivery completion, completed orders | `CanViewOrders`; the steps to press need `CanManageOrders` |
| Troubleshooting and support | Every role; the checks on connection and device pages are for the roles that open them, the others learn when to tell the owner |

"How orders arrive" names Store status only while that page is open to the user: `CanManagePlatformStoreAndMenu` and the tenant check of `IPlatformManagementGate`. The Development tools section keeps its own guard (Development, option on, `TenantOwner`).


## Landing page after sign-in

**Source:** `TenantLandingPageResolver.LandingPages` (`src/Wasla.Web/Security/TenantLandingPages.cs`). Added in WAS-113.

After signing in, a user goes to a safe local return URL they may open. Otherwise they go to the first of these pages their policies admit. The check is made against each page's own `[Authorize]` metadata, not against role names:

| Order | Page | Policy | Lands here today |
|------:|------|--------|------------------|
| 1 | `/dashboard` | `CanViewReports` | Owner, Manager, Viewer |
| 2 | `/orders/live-display` (Live Screen) | `CanViewLiveScreen` | Kitchen, Cashier |
| 3 | `/orders` | `CanViewOrders` | Nobody today: every role reaches an earlier page |

Obsolete `Staff` has no landing page; its session is rejected on the next request. Before WAS-113 every role was sent to `/dashboard`, so Kitchen and Cashier saw Access denied after every sign-in. The Access denied page links to the same landing page. The return-URL rules are in [authentication.md](../architecture/authentication.md#where-a-tenant-user-goes-after-signing-in).

The sidebar's brand link is a separate navigation shortcut: the Dashboard with `CanViewReports`, otherwise Orders. It is unchanged.

## User management rules: acting Owner, own account, last Owner

**Source:** `src/Wasla.Infrastructure/Services/TenantUserRoleService.cs`

**Outcomes:** `TenantUserRoleUpdateOutcome` in `ITenantUserRoleService`

Every create, edit, activate, deactivate, role change and removal is made on behalf of the signed-in user (`TenantUserActor`: user id and security stamp from the validated session) and runs in one serializable transaction that, before writing:

1. Re-reads the acting user: they must still exist, be active, be an Owner (the `CanManageTenantUsers` role) and have the session's security stamp. Otherwise nothing is written (`ActorNotAuthorized`; `TenantUsersController` answers with Forbid). This closes the gap between the request's session check and the write, for example an Owner demoted by another Owner while their own request is in flight.
2. Refuses a change to the acting user's own role or active state, and removing themselves (`SelfChangeNotAllowed`, localized as `TenantUsers.SelfChangeBlocked`). Another Owner must make that change. An Owner may still change their own name and password; a new password ends their current session.
3. Keeps the last-Owner checks: demoting, deactivating or removing the last active Owner is blocked (`LastOwnerWouldBeRemoved`, localized “last owner blocked”). Because every change is made by an active Owner who cannot change themselves, that Owner always remains; the explicit checks stay as a second guard.

An edit also carries the `UpdatedAt` of the user its form was made from. When the user was changed since, by anyone, the save writes nothing (`UserChanged`, localized as `TenantUsers.UserChanged`) and the form shows the current values, so an old tab cannot put back an old role or give a deactivated user access again. The check reads the user in the transaction that would write. A form sent twice, whose values the user already has, is answered as saved. Activate and Deactivate write only the active state their button names, so they carry no such check.

A change to a user's role, active state or password replaces that user's security stamp, which ends their existing sessions on their next request.

Every user also changes their own name and password in Account settings (WAS-301) through `ITenantOwnAccountService`, not through these rules: only the session's own account, never its role or active state. Its rules and limits are in [authentication.md](../architecture/authentication.md#own-name-and-password-account-settings).

Concurrency: on SQL Server, the serializable transaction's read locks keep two Owners who change each other at the same time from both succeeding. One waits for the other and then fails step 1, or is chosen as the deadlock victim, writes nothing and is tried again (below), which then gives the real answer: usually `ActorNotAuthorized` or `LastOwnerWouldBeRemoved`. The re-check tests run on SQLite, which serializes the two transactions; `TenantUserCreateSqlServerTests` shows the deadlock and the retry on SQL Server.

Creating a user (WAS-116): the password is hashed before the transaction begins, so no lock waits for BCrypt. The transaction then takes the tenant database's application lock `Wasla.TenantUsers.Create` (exclusive, owned by the transaction, waited for up to 10 seconds; not granted, the request fails) before step 1, while it holds no other lock. Creates in one tenant therefore run one at a time across Web instances: of simultaneous creates with one email (compared as SQL Server compares it, case-insensitively), the first stores the user and the others find it and get `DuplicateEmail` (`TenantUsers.EmailAlreadyExists` at the Email field). Before the lock they all passed the email check under shared key-range locks and deadlocked at their inserts, and the losers got the generic error page. A create chosen as the deadlock victim of another user-management change was rolled back by SQL Server and is tried again (every other change too, WAS-250: an edit, a role change, an activation or deactivation and a removal; of two edits of one user at the same moment one is stored, and the other then finds the user changed) from the start, with a new context and transaction, at most three attempts in all; each retry is logged at Warning with only the tenant id, the SQL Server error number and the attempt number. The tenant contexts use EF's default execution strategy, which retries nothing, so this is the only retry. A duplicate key on `IX_AppUsers_Email` at the insert is answered with `DuplicateEmail`; any other database error fails the request. `TenantUserCreateSqlServerTests` covers these on SQL Server.

## API endpoints

Wasla.Api uses the same policies as Web, registered from the same table, after the same session revalidation (WAS-94). Each endpoint applies the policy of the Web screen for the same operation:

| Endpoint | Access | Owner | Manager | Kitchen | Cashier | Viewer | Web equivalent |
|----------|--------|:-----:|:-------:|:-------:|:-------:|:------:|----------------|
| `GET /api/auth/me` | `AuthenticatedTenantUser` | ✓ | ✓ | ✓ | ✓ | ✓ | (own identity) |
| `GET /api/orders`, `GET /api/orders/{id}` | `CanViewOrders` | ✓ | ✓ | ✓ | ✓ | ✓ | `OrdersController` |
| `GET /api/dashboard/summary`, `GET /api/dashboard/today`, `GET /api/dashboard/report` | `CanViewReports` | ✓ | ✓ | | | ✓ | `DashboardController` |
| `GET /api/branches`, `POST /api/branches` | `CanManageTenantSettings` | ✓ | | | | | `BranchesController` |
| `GET /api/platform-connections`, `POST /api/platform-connections` (a new connection is always active; no endpoint stops order intake, WAS-343) | `CanManageTenantSettings` | ✓ | | | | | `PlatformConnectionsController` |
| `POST /api/auth/validate` | Anonymous: credential check for API clients, issues no session; rate limited per tenant and client network and cooled down per account ([authentication.md](../architecture/authentication.md#credential-rate-limiting)) | | | | | | |
| `/api/print-bridge/*` | Anonymous to the cookie scheme: authenticated by the `X-PrintBridge-Token` device token (`PrintBridgeAuthMiddleware`) | | | | | | Print Bridge device API |
| `GET /`, `/health/live`, `/health/ready` | Anonymous: service banner and probes | | | | | | |

- A stored obsolete `Staff` user's session is rejected as a session: `401` everywhere, and the cookie is deleted.
- A request with no session, or a rejected one, gets `401`. A current session without the role gets `403`.
- `POST /api/branches` uses `IBranchService` and `CreateBranchCommandValidator` like Web, so an address is required.
- The API's default and fallback policies admit only a current Owner, so an endpoint added without a named policy is Owner-only.
- `ApiAuthorizationContractTests` reads every endpoint the API maps and fails when:
  - an endpoint has no decision above;
  - an `[Authorize]` names no policy;
  - an endpoint admits other roles than its Web policy.
- Limitation: the test names each endpoint's Web policy by hand (for example `CanManageTenantSettings` for branches); it does not read the paired Web controller's `[Authorize]`. If a Web screen moved to another policy, the API endpoint and this test would keep the old one until both are updated together.

The API has no endpoints for notification settings, product tours, operational mode, order lifecycle actions, receipt printers, users, account settings or platform branch and menu management; those exist only on Web.

## Related docs

- [authentication.md](../architecture/authentication.md)
- [terminology.md](terminology.md)
