# Store lock and store change requests (WAS-347)

## Purpose and scope

This document owns the rule that a platform connection keeps its store after its first connection, and the request the
restaurant sends to the Wasla team when it needs another store. It covers when the lock starts, what stays editable,
the request and its states, the team's Central Admin pages, what applying does for each platform, the e-mail to the
team, and what is not verified.

The one-connection-per-platform rule itself is unchanged ([../architecture/tenancy.md](../architecture/tenancy.md#platform-connections-tenant-db)).
What a store change means for earlier orders is in [../orders/lifecycle.md](../orders/lifecycle.md#the-store-an-order-was-imported-under-was-241).

## Decisions

- **2026-12-23 (owner).** A connected panel keeps its store: there is no "Şubeyi değiştir". After the first connection
  only the Wasla team changes the store, and the restaurant sends a request for it.
- **2026-12-24 (owner), the open questions of WAS-347:**
  - Removing a connection and connecting the platform again stays the restaurant's own step, with any store.
  - The lock starts at the first successful order check for Trendyol GO, and when the setup is mapped for Yemeksepeti.
  - A new request e-mails Wasla Destek and `mehmetaliozdemir@wasla.tr`, with no setting of its own.
  - The restaurant keeps editing the API key and secret.
  - The requests live in CentralDb, next to the Yemeksepeti setups.

Multi-branch panel switching is a later idea and not part of this.

## The lock

`PlatformStoreLockRules` (Application) decides when a connection's store is locked:

| Platform | Locked from | Store identity |
| --- | --- | --- |
| Trendyol GO (every platform Wasla polls) | The first successful order check: `PlatformConnections.LastSuccessfulSync` is set | `StoreId` and `SupplierId` |
| Yemeksepeti | The setup is mapped: from the moment the restaurant may no longer correct its link or code (`YemeksepetiLinkRules.RestaurantMayCorrect` is false) | The link or code, and the Remote ID Wasla generated for it |

Before the lock the restaurant corrects a typing error itself, as before. A Yemeksepeti connection made before the setup
flow (WAS-328) has no setup: it is not locked and offers no request.

**What stays the restaurant's:**

- The API key and secret. They say how Wasla calls the provider, not which store is connected (lifecycle.md, "Not part
  of it"), so replacing them keeps earlier orders actionable.
- Removing the connection, and connecting the platform again with any store. Removing withdraws an open request of
  that connection. Earlier orders keep their store either way.

**Server side.** The tenant edit POST (`PlatformConnectionService.UpdateAsync`) refuses an edit of a locked connection
that would change the store id or the supplier id: `ErrorCode` `StoreLocked`, message key
`PlatformConnections.StoreLocked`. It is refused before any field is written, so a credential typed into the same form
is not saved either. The same store sent back is no change: the comparison is WAS-241's (`OrderStoreIdentity.SameStore`:
trimmed, two all-digit values compared as numbers), and the stored values are kept as they are. Wasla.Api has no
endpoint that edits a connection (`GET` and `POST /api/platform-connections` only); its create is refused as a duplicate
while the platform's connection exists. The Yemeksepeti setup was already closed to the restaurant once mapped.

**The page.** On a locked Trendyol GO connection's page the store id and the supplier account number are read-only, with
a line that says why, and a "Mağaza değişikliği" card offers the request. The Yemeksepeti page shows the same card once
the setup is mapped.

## The request

`IStoreChangeRequestService` (the restaurant's side) and `StoreChangeRequestsController` in the Tenant area, at
`/platform-connections/{id}/store-change`, Owners only (`CanManageTenantSettings`, as every connection page).

- **Asking.** Trendyol GO asks for the new store id and, optionally, the new supplier account number (blank keeps the
  current one). Yemeksepeti asks for the new link or code, read by the same parser as the setup. Both ask for a short
  reason (required, at most 500 characters).
- **Refused** when the store is not locked (the restaurant changes it on its page), when the connection has an open
  request, when the store asked for is the one connected, or when a field is missing or too long. Nothing is stored
  then.
- **One open request per connection.** A tenant has at most one connection per platform, so the filtered unique index
  `IX_StoreChangeRequests_TenantId_Platform_Open` (`Status = 0`) holds one open request per tenant and platform, also
  for two requests sent at the same moment. An open request left over from a removed connection (its withdrawal failed)
  is withdrawn when the platform's next connection sends one.
- **Status.** The connection's page shows the latest request: while it is open, what was asked and when, with
  "Talebi geri çek"; after it, one line that it was applied, turned down (with the team's note) or withdrawn.
- **Withdrawing** is one conditional update from `Open`, so a request the team decided meanwhile is not withdrawn, and
  the restaurant is told.
- **Scope.** Every read and write names the tenant from the server-side context and the tenant's own connection. A
  connection id of another tenant is not found (HTTP 404 on the pages), and a tenant that is not assigned to Wasla Orders
  is answered as not found.
- **What the restaurant sees.** Never a Remote ID: a Yemeksepeti request shows the link or code the restaurant gave.

States (`StoreChangeRequestStatus`): `Open`, `Applied`, `Declined`, `Withdrawn`.

## The Wasla team's pages

`/admin/store-change-requests` in Central Admin (`StoreChangesController`, Central Admins only), with a menu entry
"Mağaza değişiklikleri". `ICentralAdminStoreChangeRequestService` serves it.

- The list shows the latest 200 requests, open ones first: restaurant, platform, requested store, status and time.
- A request's page shows the restaurant, the current and the requested store, the reason and, while it is open, what
  applying does, "Değişikliği uygula", and "Talebi reddet" with a note for the restaurant (required, at most 500
  characters).
- Every decision posts the antiforgery token and is checked again on the server. A request that was withdrawn or decided
  meanwhile is refused and says so.

### What applying does

Applying first claims the request (one conditional update from `Open` to `Applied`), so a withdrawal, a decline or a
second operator at the same moment never also succeeds. Then it changes the store. The request is in CentralDb and the
connection in the tenant's database, with no transaction across them: if the store write fails, the claim is put back
and the request is open again.

- **Trendyol GO.** The connection gets the requested store id, and the requested supplier id when one was asked for. Its
  id, credentials, sync state and order history stay. The store is written only while the connection still has the store
  the request was sent from, so an edit or a removal in between is not overwritten: the team is told the store moved or
  the connection is gone, and turns the request down. A connection that already has the requested store (an earlier
  attempt that wrote it and failed before marking the request) only marks the request.
- **Yemeksepeti.** The setup starts again for the new link or code with a new Remote ID, as for a new restaurant, and the
  connection takes that Remote ID as its store id. The old setup is retired in the same CentralDb save, so its Remote ID
  routes no order and is never given again. The team then sends the details to Yemeksepeti and marks the restaurant
  mapped on the [Yemeksepeti setup pages](yemeksepeti-direct.md#the-operators-pages). Until it is mapped the restaurant
  may correct the new link itself. If the connection was removed or changed before it took the new Remote ID, the new
  setup is retired again and the old one put back while the tenant has no other open setup.

Writing the store is the change a store edit made before WAS-347, so WAS-241 holds as it did: earlier orders keep the
store they were imported under, Wasla sends no provider action for them (`Orders.StoreNotConfirmed`), and branch and menu
commands recorded under the earlier store are cancelled (`PlatformCommand.StoreChanged`). No provider is called.

## E-mail to the team

`StoreChangeRequestEmailFactory`, after the request is saved and outside any transaction. One Turkish message per
recipient, as the Support sender ([../operations/email.md](../operations/email.md#sender-profiles)):

- Wasla Destek, the Support sender's own address (`Email:Senders:Support:FromEmail`, or `Email:FromEmail` while no sender
  profile is set);
- `mehmetaliozdemir@wasla.tr`.

It names the restaurant, the platform, the current and the requested store and the reason, with the Central Admin path.
It holds no credential and no Remote ID, and it is marked sensitive, so no log carries its content. A failed send is
logged without an address and does not fail the request: the Central Admin list is the record. With `Email:Provider`
`Log` nothing is sent.

## Storage, rollout and rollback

CentralDb table `StoreChangeRequests` (`StoreChangeRequestConfiguration`), migration `AddStoreChangeRequests`. It only
creates the table and its indexes and writes no data. `TenantId` is not a foreign key, as for the Yemeksepeti setups.

- The migration is applied with `migrate-central` in a release that carries this change. Until it is applied, the
  connection pages of a locked connection fail when they read the requests.
- No TenantDb migration: the lock reads the existing `LastSuccessfulSync`. Every connection that has synced before the
  release is locked from the release on.
- Rolling back to a release without this change leaves the table unused. Reverting the migration drops every request.

## Verification

- Behavioral tests over SQLite: `StoreChangeRequestServiceTests` (the lock on the edit path, requests, withdrawal,
  tenant isolation, the Orders assignment, removal, applying and turning down for both platforms, the claim put back
  after a failed write), `StoreChangeRequestWebTests` (the tenant pages through the real pipeline: read-only fields,
  the refused edit, sending, status and withdrawing, other roles, another tenant, antiforgery, every culture with Arabic
  right to left, the Yemeksepeti page) and `AdminStoreChangesWebTests` (the Central Admin pages: list and request in
  every culture, applying, turning down with a note, sign-in and antiforgery).
- **Not verified:** SQL Server locking (SQLite proves the sequence, not the filtered index or the conditional updates
  under concurrency; there is no SQL Server test for this feature), a real e-mail delivery, a browser check of the new
  card and pages, and the Figma frames (not updated).
- **Known gap:** an edit that changes the store at the same moment as the very first successful order check can still
  pass, because the lock is read before the edit is written. Once a sync has succeeded, every later edit is checked.

## Source map

| Concern | Location |
| --- | --- |
| Lock rule | `src/Wasla.Application/PlatformConnections/PlatformStoreLockRules.cs` |
| Edit refusal | `src/Wasla.Infrastructure/Services/PlatformConnectionService.cs` |
| Request entity and status | `src/Wasla.Domain/Entities/Central/StoreChangeRequest.cs`, `src/Wasla.Domain/Enums/StoreChangeRequestStatus.cs` |
| Restaurant's service | `src/Wasla.Application/Abstractions/PlatformConnections/IStoreChangeRequestService.cs`, `src/Wasla.Infrastructure/Services/StoreChangeRequestService.cs` |
| Team's service | `src/Wasla.Application/Abstractions/Admin/ICentralAdminStoreChangeRequestService.cs`, `src/Wasla.Infrastructure/Services/CentralAdminStoreChangeRequestService.cs` |
| Pages | `src/Wasla.Web/Areas/Tenant/Controllers/StoreChangeRequestsController.cs`, `src/Wasla.Web/Areas/Admin/Controllers/StoreChangesController.cs`, `_StoreChangeCard.cshtml` |
| E-mail | `src/Wasla.Infrastructure/Email/StoreChangeRequestEmailFactory.cs`, `Templates/StoreChangeRequestReceived.tr.*` |
