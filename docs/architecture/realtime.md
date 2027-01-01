# Live tenant notifications (SignalR)

## Purpose and scope

This document describes the live notification channel of Wasla Orders: the SignalR hubs in Wasla.Web, how changes in
Wasla.Web, Wasla.Worker and Wasla.Api reach them, what a browser and a Print Bridge device receive, and what happens
when the channel is down.

Implemented:

- **Receipt print status (WAS-23).** The shared print action (`_OrderPrintAction`) in an open Live Screen detail modal,
  the Focus detail panel, the order-path page and the side window of the Orders list shows Pending, Printing, and the
  outcome of the newest receipt without a reload.
- **Live Screen invalidation (WAS-24).** When an order is stored or changed (provider ingestion, an operator's lifecycle
  action, automatic approval), open Live Screens read their snapshot (`/orders/live-data`) at once instead of waiting
  for the next poll. Polling stays, at a lower rate while connected ([../orders/live-screen.md](../orders/live-screen.md)).
- **Automation indicators (WAS-403).** When automatic approval or automatic receipts are switched, open Live Screens read
  the same snapshot at once, so the settings menu follows on every screen of the restaurant
  ([below](#where-a-settings-change-is-published-was-403)).
- **An awaited answer (WAS-399).** The order-path page and the side window use the same `OrderChanged` notice while their
  order waits for the platform's answer to a removal
  ([../orders/lifecycle.md](../orders/lifecycle.md#taking-a-sold-out-product-out-of-an-order-was-375)), and ignore it otherwise.
- **Print Bridge device hub (WAS-364).** When a receipt job is created, the restaurant's connected devices are told that
  receipts are waiting. The contract is [Print Bridge device hub](#print-bridge-device-hub-was-364); what the app does with
  it is in [../integrations/print-bridge.md](../integrations/print-bridge.md#live-notices-was-364). Versions of Print Bridge
  from before it only poll.

refreshes on its own, [../integrations/print-bridge.md](../integrations/print-bridge.md#devices-page-presence-web-panel)),
and the print history page.

## Principles

- **The database is the source of truth.** A notification only says "this changed, at this version". The screen then
  reads the current state through its normal, authorized HTTP request. A notification is never shown as the state.
- **Published only after the commit.** Creation is announced after `CommitAsync`; a status transition after its
  conditional update changed a row; an order write after its `SaveChanges` or transaction commit. Work that did not
  happen (a duplicate print, a skipped Bridge report, a refused or failed order action, an unchanged provider order, a
  rollback, a settings save that failed or switched nothing) announces nothing.
- **Best effort.** A notification can be lost. One that fails is logged with its exception type only and never changes
  the result of the work it reports. What a screen missed while it was connecting or disconnected is read on reconnect
  and by the fallback. A notification lost while the screen stays connected (a failed send in Web, or the internal
  channel's 30-second pause) is **not** repaired for the print action until the next notification for that order, a
  reopen or a reload; the Live Screen repairs it at its next poll (while connected, 30 seconds with Web's internal
  listener on, 10 without it). See
  [Limitations](#limitations).
- **The server chooses the tenant.** The group of a connection comes from the tenant resolved from the request's host
  and the revalidated tenant cookie. A client cannot name a tenant or a group.
- **Print Bridge works over HTTP.** It reads pending jobs and claims them with the conditional `mark-printing` update.
  The device hub only tells it when to read; polling stays as the safety net, so a lost notice delays a receipt and
  never loses it, and the claim keeps two devices from printing the same job.

## Processes

```text
Browser ──same origin (WebSocket, SSE or long polling)──► Wasla.Web  /hubs/tenant-events   (TenantEventsHub)
Print Bridge ──device token (WebSocket)─────────────────► Wasla.Web  /hubs/print-bridge    (PrintBridgeHub)
                                                            ▲
                     in process (IHubContext) ──────────────┤  manual print, reprint, operator order actions,
                                                            │  Print Bridge reports to Web, order settings
Wasla.Worker ──HTTP POST 127.0.0.1:{Realtime:Internal:Port}─┤  ingested orders, automatic approval and receipts
Wasla.Api    ──HTTP POST 127.0.0.1:{Realtime:Internal:Port}─┘  Print Bridge reports to Api (Api writes no orders)
```

`ITenantChangeNotifier` (`src/Wasla.Application/Abstractions/Realtime/ITenantChangeNotifier.cs`) is the
transport-free contract. Each process registers one implementation:

| Process | Implementation | Registration |
|---------|----------------|--------------|
| Wasla.Web | `SignalRTenantChangeNotifier`: sends to the tenant's group on the browser hub and, for a job created as Pending, to the tenant's devices on the device hub, both at once; waits at most 2 seconds | `AddWaslaRealtime` (`src/Wasla.Web/Realtime/RealtimeRegistration.cs`) |
| Wasla.Worker, Wasla.Api | `WebTenantChangeNotifier`: POST to Wasla.Web's loopback listener | `AddWaslaWebTenantChangeNotifier` (`src/Wasla.Infrastructure/Realtime/InternalTenantChanges.cs`) when `Realtime:Internal` is set |
| Everything else (CLI, tests), or Worker/Api with the channel disabled (or, in Development only, missing) | `NullTenantChangeNotifier`: drops notifications | default in `AddWaslaInfrastructure` |

No Application or Infrastructure service uses SignalR types. The services call `TenantChangePublisher.PublishAsync`
(`src/Wasla.Infrastructure/Realtime/TenantChangePublisher.cs`), which uses `CancellationToken.None` (an aborted request
must not drop the notice of committed work) and catches every exception.

## Where receipt changes are published

| Change | Service | Called from |
|--------|---------|-------------|
| New receipt job (Pending) | `ReceiptPrintJobService.TryCreateReceiptJobAsync`, after its serializable transaction commits | Web manual print and Approve (in process); Worker auto-approve during sync (internal channel) |
| Reprint job (Pending) | `PrintJobHistoryService.CreateReprintAsync`, after its serializable transaction commits | Web reprint of a printed or failed receipt, confirmed by the operator, the print history reprint, and the Bridge's reprint request (Web or Api) |
| Pending → Printing, Printing → Printed / Failed | `PrintBridgeJobService.TryMarkPrinting/Printed/FailedAsync`, when the conditional update changed a row | `PrintBridgeApiController` on Web (in process) or `PrintBridgeController` on Api (internal channel) |
| Pending → Cancelled (WAS-341) | `PrintBridgeJobService.TryMarkPrintingAsync`, when a claim cancels a waiting receipt of an order that has ended | Same as above |
| Printing → Failed / Cancelled (WAS-342) | `PrintBridgeJobService.TryMarkClaimLostAsync`, when Print Bridge reports a claim whose answer it never received | Same as above |

`Cancelled` is written by the two rows above, and for the old receipt of a changed order (WAS-375) by
`ReceiptPrintJobService.TryCreateChangedReceiptJobAsync`. The CLI's development `seed-print-job` sets a version but announces
nothing.

Print Bridge talks to the server named by its `ServerUrl`. The setup page always hands out the tenant's Web URL
(`PrintBridgeController.ResolveTenantWebBaseUrl`: `Wasla:TenantWebBaseUrl`, else `Wasla:PublicWebBaseUrl`, else the request host), so normally its reports are recorded and announced inside Wasla.Web.
A device pointed at Wasla.Api by hand has its reports announced over the internal channel when Api has
`Realtime:Internal` configured, and not at all otherwise (its screens then rely on the fallback refresh).

## Where order changes are published (WAS-24)

| Change | Service | Called from |
|--------|---------|-------------|
| New order stored by ingestion | `OrderIngestion.IngestPackageAsync`, after the insert's `SaveChanges`; a caller whose insert lost to a concurrent one announces nothing for the insert | Worker sync (internal channel) |
| Order updated by ingestion (status, items, amounts, customer fields) | `OrderIngestion.IngestPackageAsync` (and the status-only `ApplyStatusObservationAsync`, whose only caller is the Trendyol GO Meal webhook stage pilot, off by default and limited to one configured connection), after its transaction commits; an order whose provider data did not change writes and announces nothing | Worker sync (internal channel) |
| Approve, Reject, Mark ready, Hand to courier, Mark delivered | `OrderActionService`, after `SaveChanges` changed the row; a wrong status, a refused user command, a missing connection or a failed provider call announces nothing | Web operator actions on Orders and the Live Screen (in process); Worker automatic approval (`OrderAutoApproveService` → `TryApproveAsync`, internal channel) |
| A courier delivery changed: given, taken back, refused, left, delivered, undelivered, closed (WAS-373) | `DeliveryService`, and `OrderActionService` when the platform refused or did not answer a departure, after the commit; one version and one notice per change. An order without a courier delivery gets none | Nothing yet: the courier module is closed |

`OrderChanged` is an invalidation, not a state: the Live Screen reads its whole snapshot, so ordering, role filters,
Wasla.Api writes no orders.
stage ([../orders/live-screen.md](../orders/live-screen.md)). The Development-only tenant reset announces nothing.

## Where a settings change is published (WAS-403)

`TenantOrderSettingsService.UpdateAsync` is the only code that switches automatic approval (`AutoApproveNewOrders`) or
automatic receipts (`AutoPrintReceiptOnAutoApprove`) of a running restaurant. It announces `AutomationSettingsChanged`
after its `SaveChanges`, and only when one of the two is different from before. Its one caller is
`POST /orders/order-settings` in Web, which the order settings page and the receipt settings page both use, so the notice
goes to the hub in process.

| Other writer of the settings row | Announced | Why |
|----------------------------------|-----------|-----|
| Copy count (same method), order numbering (`UpdateOrderNumberingAsync`), receipt settings (`ReceiptTemplateSettingsService`), hiding the setup guide (`TenantSetupStatusService`) | No | They change neither of the two; a row they create has both off, as a missing row does |
| Provisioning (`EnsureNewTenantSettingsAsync`) | No | A new restaurant has no open screen; a stored row is kept |
| Development-only tenant reset | No | As for orders, it announces nothing |
| Central Admin, Worker, Wasla.Api, Print Bridge | — | They do not write the settings. The internal channel therefore does not carry this change |

## Message and version

A browser receives, on client method `tenantChange`:

```json
{ "type": "PrintJobChanged", "orderId": "…", "printJobId": "…", "status": "Printing", "version": 2 }
```

Nothing else: no order content, customer data, receipt payload, device, printer, token or error text.

For an order change (WAS-24), the connections of the roles that may see the Live Screen receive, on whatever page they are:

```json
{ "type": "OrderChanged", "orderId": "…", "version": 3 }
```

No status, customer, items, amounts or notes. This is the "versioned snapshot-changed signal" of WAS-24: `version` is
the order's `Order.ChangeVersion` (bigint, tenant migration `AddOrderChangeVersion`), a genuine **per-order** sequence:

- A new order is stored with 1 (`OrderChangeVersions.Initial`).
- Every later write that changes the order raises it with one atomic `UPDATE Orders SET ChangeVersion = ChangeVersion + 1`
  inside the **same transaction** as the change, after the change, and reads the new value back before the commit
  (`OrderChangeVersions.NextAsync`, which refuses to run outside a transaction). The row lock taken by that update is
  held to the commit, so the value is that change's own: concurrent writers of one order never share a version, and
  versions only grow.
- Writers: ingestion updates (`OrderSyncService`, in its existing transaction) and every lifecycle action
  (`OrderActionService`, whose save now runs in a short transaction with the raise; provider calls stay before it).
- The lock is per order row and lasts only to the commit. There is no tenant-wide counter or lock.
- A snapshot carries each order's `changeVersion`. Because the raise commits together with the change, a snapshot that
  shows version N for an order includes every change of that order up to N.

The Live Screen therefore skips the read when the snapshot it shows already has the order at this version or a later
one (a duplicate, or a change an earlier read already included), and otherwise reads the snapshot. An order it does not
The snapshot stays the only
state it renders. Orders stored before the migration have 0 until their next change.

Not chosen: a SQL Server `rowversion` (not generated by SQLite, which the tests use, and EF would turn it into a
concurrency token, changing how concurrent order writes behave); a tenant-wide counter (a lock on every order write
of the tenant).

A switched automation setting (WAS-403) reaches the same connections as its type alone, without a setting, a value or a
version. There is no version to compare, so the Live Screen always reads its snapshot:

```json
{ "type": "AutomationSettingsChanged" }
```

The rest of this section is about `PrintJobChanged`.

`version` is `PrintJob.StatusVersion` (bigint, tenant migration `AddPrintJobStatusVersion`). It is **order-scoped and
only grows**:

- A new receipt job gets one more than the highest `StatusVersion` of its order, read inside the same serializable
  transaction that checks that no job of the order is Pending or Printing (`PrintJobStatusVersions.NextForNewJobAsync`).
- Every status transition adds one in the same conditional `UPDATE` that changes the status, so it is atomic with the
  transition and a skipped report (a retry, a late or duplicate report) changes neither.
- After a transition the service reads the job's status and version together and announces that pair. If another
  transition already followed, both announcements carry the newer pair; screens drop the duplicate.
- This holds because only one receipt job of an order can be active and a finished job (Printed, Failed) never changes
  again, so a newer job always starts above every older one. Reprints therefore continue the order's sequence
  (for example Pending 1, Printing 2, Failed 3, then the reprint's Pending 4).

Jobs created before the migration have `StatusVersion` 0 and keep working; their next transition takes them to 1, 2…
The read model (`IManualOrderPrintService`, `OrderReceiptPrintState.Version`) orders an order's jobs by `StatusVersion`
and then `CreatedAt`, and reports the highest version, so a rendered page and a notification use the same scale.

The Development-only CLI `seed-print-job` skips the active-job check, so it can put two active jobs on one order and
give them the same version; it is a test helper, not a production path.

## The hub

`TenantEventsHub` (`src/Wasla.Web/Realtime/TenantEventsHub.cs`), mapped at `/hubs/tenant-events` by
`MapWaslaRealtime`:

- `[Authorize(AuthenticationSchemes = WaslaTenant, Policy = CanReceiveLiveTenantUpdates)]`. The policy admits a role
  that may receive at least one stream: the roles of `CanViewLiveScreen` and of `CanManualPrint` together (today every
  assignable role). It is registered by `AddWaslaRealtime` from the shared role table.
- The negotiate and connect requests go through the normal Web pipeline: tenant resolution from the host, the tenant
  cookie with its per-request revalidation ([authentication.md](authentication.md#long-lived-live-connections)), and
  the tenant role policy.
- `OnConnectedAsync` checks each stream's role against the tenant resolved for the connection's request and joins only
  the groups that pass:

  | Group | Roles (policy) | Receives |
  |-------|----------------|----------|
  | `tenant:{tenantId:N}:print-status` | Owner, Manager, Cashier (`CanManualPrint`) | `PrintJobChanged` |
  | `tenant:{tenantId:N}:live-screen` | Owner, Manager, Kitchen, Cashier, Viewer (`CanViewLiveScreen`) | `OrderChanged`, `AutomationSettingsChanged` |

  A connection that passes neither is closed. Kitchen and Viewer never receive print status.
- After joining its groups the hub sends the caller `tenantEventsReady`. A client's start completes at the handshake,
  before `OnConnectedAsync` has joined the groups, so `wasla-realtime.js` reports "connected" (and screens read their
  state) only on this message; a change made between a screen's read and the join can therefore not be missed.
- The periodic session check also requires the role to still admit every stream the connection joined.
- The hub declares no method a client can call. A client invocation fails with a hub error and changes nothing.
  `OnConnectedAsync` and `OnDisconnectedAsync` are server-side handlers that SignalR never exposes to clients.
- The `attempt` query parameter of the hub URL (`initial` or `reconnect`, set by `wasla-realtime.js`) is read only as
  a metric label; any other value is counted as `unknown`. Tenant, groups and authorization never depend on it.
- Every connection that reaches the hub, each admission, each closure with its reason and each periodic session check
  is counted in the `Wasla.Realtime` meter ([../operations/observability.md](../operations/observability.md#live-notification-metrics)).
- Requests under `/hubs` with an `Origin` header for another host are refused with 403 before tenant resolution and
  authentication (`RealtimeOriginMiddleware`), because browsers apply no CORS to WebSockets and a tenant cookie is sent
  from any same-site page. Only the host is compared (and the port when the `Host` header has one), not the scheme,
  because TLS ends at the proxy. When the `Host` header has no port (behind the proxy), any port of the same host name
  is accepted; only the proxy's port is public.
- `CloseOnAuthenticationExpiration` closes a connection when its cookie ticket expires. A session that stops being valid
  earlier is closed by the periodic check described in [authentication.md](authentication.md#long-lived-live-connections).
- Transports: WebSockets, then Server-Sent Events, then long polling. Detailed errors are off.

Connections and groups live in the Wasla.Web process. With more than one Web instance a notification would reach only
the instance it was sent on; that needs a backplane and sticky routing, which are not built. One Web instance is the
recorded decision for the first production stage: [realtime-scale-out.md](realtime-scale-out.md).

## Print Bridge device hub (WAS-364)

`PrintBridgeHub` (`src/Wasla.Web/Realtime/PrintBridgeHub.cs`) tells a restaurant's Print Bridge devices that receipts are
waiting, so that they read them at once instead of at their next poll. It is separate from the browser hub: another
address, another way to sign in, other messages.

### Contract

| | |
|---|---|
| URL | `{ServerUrl}/hubs/print-bridge`, on the same hosts as `/api/print-bridge/*` (marketing, application and tenant hosts). Wasla.Api does not have it |
| Protocol | ASP.NET Core SignalR, JSON hub protocol version 1. **WebSockets only**: negotiate offers no other transport |
| Headers | The device API's, on the negotiate request and on the WebSocket request: `X-PrintBridge-Token` (required), `X-PrintBridge-Installation-Id`, and optionally `X-PrintBridge-Name`, `X-PrintBridge-Version` and `X-PrintBridge-Printer`. The token is never in the URL. No `Origin` header: one that names another host is refused with 403 |
| Client to server | Nothing. The hub has no method a client can call; an invocation fails with a hub error |
| `printBridgeReady` | Server to this connection, **no arguments**, once, after its group is joined |
| `receiptsWaiting` | Server to every connected device of the restaurant, **no arguments**, after a receipt job was committed as Pending |

On the wire the two messages are exactly:

```json
{"type":1,"target":"printBridgeReady","arguments":[]}
{"type":1,"target":"receiptsWaiting","arguments":[]}
```

They carry no order, customer, receipt, job, device or tenant data, and no count or version. The device learns everything
else from `GET /api/print-bridge/jobs/pending`.

**Refusals.** The negotiate request, and a WebSocket request made without it, get the device API's answer for the same
device: 401 or 403 with the code in `X-PrintBridge-Error-Code` (`print_bridge_token_required`, `device_auth_invalid`,
`device_disabled` (403), `device_removed`, `installation_invalid`, `installation_mismatch`, `installation_already_bound`,
`tenant_inactive`, which also stands for a restaurant that is not on Wasla Orders).

**404: this server does not offer the hub.** An older Web, Wasla.Api, or a Web without its internal listener
(`Realtime:Internal`, below). An older Web answers on its application host with a redirect instead. The device keeps its
normal polling in every such case.

**When `receiptsWaiting` is sent.** For every `PrintJobChanged` with status Pending, which is announced only when a job
was created: the two Pending rows of [the table above](#where-receipt-changes-are-published), whether the job was created
in Web, Worker or Api. It uses that same path, after the commit. A duplicate, a refused or a rolled back creation, a claim
and a report announce nothing.

**How a connection ends.**

- *Refused later.* Every `Realtime:SessionRevalidationSeconds` (default 60) the server checks the connection's token and
  installation id again by the rules of a request. When the device was disabled or removed, its token was replaced, its
  restaurant is inactive or no longer on Orders, or CentralDb could not be read, the server closes the connection. The
  close message does not allow an automatic reconnect, so the .NET client raises `Closed`, not `Reconnecting`, even with
  `WithAutomaticReconnect`. Until that check a refused device can still hear that a receipt is waiting; its requests are
  refused at once.
- *Dropped.* A network loss, or a Web restart or release. The server sends a keep-alive every 15 seconds and closes a
  client it has not heard from for 30 seconds (SignalR's defaults, which the .NET client shares).

### What the app has to do

1. **Read on `printBridgeReady`.** The client's start completes before the group is joined, so "connected" means this
   message. A receipt created before the join was not announced to this connection.
2. **Read on `receiptsWaiting`.** A notice that arrives while a read is under way needs one more read after it, because
   the first may have looked before the job was committed. Several notices during one read need only one more. An empty
   answer is normal: another device may have claimed the job.
3. **Keep polling.** Every 30 seconds while connected, every 5 seconds otherwise (owner decision, 2026-12-27). Not
   connected means: before `printBridgeReady`, from `Reconnecting` or `Closed` on, and with a server that does not offer
   the hub.
4. **Connect again itself after `Closed` and after a failed first start.** Automatic reconnect covers neither. Lengthen the
   waits (the browser client uses 2, 5, 10 and then every 30 seconds) and add a random 0–50 %, so that devices dropped
   together by a Web restart do not all return in the same second. After 404 or a redirect, ask again only every few
   minutes. After 401 or 403 the device API gives the same answer, so the app's handling of a refused device applies.
5. **Do not follow redirects** on the negotiate request: the client would send the token to the new address
   ([../integrations/print-bridge.md](../integrations/print-bridge.md), WAS-191).
6. **Open a new connection when the server address, token or installation id changes.** The headers belong to the
   connection.

### Design notes

- **Sign-in is the device API's.** `PrintBridgeAuthMiddleware` runs `IPrintBridgeAuthService` on the hub's path too, so a
  refused device never opens a connection. The hub joins the group `tenant:{tenantId:N}:print-bridge` of that result's
  tenant; the host, the URL and the client do not take part.
- **An open connection does not make a device look online.** `LastSeenAt` comes from HTTP requests. The negotiate and
  connect requests are such requests and count once each; the periodic check (`IPrintBridgeAuthService.CheckAsync`) applies
  the same rules and writes nothing, and a WebSocket sends no further requests. That is why the other transports are off:
  with long polling, every poll of the transport would be recorded as contact.
- **Not offered without the internal listener.** Automatic receipts come from the Worker. When Web does not receive its
  changes, a connected device that polls every 30 seconds would print them later than today, so Web does not map the hub
  (the reason of WAS-103 for the Live Screen's rate). Web's startup warning says so.
- **Not visible to the device:** Web's listener is on but the Worker cannot deliver (another port or secret, or its
  30-second pause after a failure). Automatic receipts can then wait for the 30-second poll.

## The internal channel (Worker and Api to Web)

Configuration section `Realtime:Internal`, the same values in Web, Worker and Api:

| Key | Meaning |
|-----|---------|
| `Port` | Wasla.Web listens on `127.0.0.1:Port`; Worker and Api post to it. Not set: the channel is off (see the startup policy below). |
| `Secret` | Shared secret, at least 32 printable ASCII characters without spaces, sent in `X-Wasla-Realtime-Secret`. A secret: set it as an environment variable, never in a committed file. |
| `TimeoutSeconds` | How long a sender waits for Web (default 3, 0.1–10). Keep it above Web's 2-second bound on the hub send, so a slow send is not taken for an unreachable Web. |
| `Disabled` | `true` declares an environment that is polling-only on purpose (WAS-103). Only then may Worker and Api start outside Development without `Port`. Not allowed together with `Port`. |

### Startup policy (WAS-103)

Each process reads only its own configuration. The five states behave and log differently:

| State | Wasla.Web | Wasla.Worker and Wasla.Api |
|-------|-----------|----------------------------|
| **Enabled**: `Port` and a valid `Secret` | Opens the listener and logs its address; a connected Live Screen polls every 30 seconds | Send to Web; information line at startup |
| **Disabled**: `Disabled=true`, no `Port` | Starts without the listener; warning naming `Realtime:Internal:Disabled`; a connected Live Screen keeps polling every 10 seconds | Start in every environment and drop notifications; warning naming `Realtime:Internal:Disabled` (polling-only) |
| **Missing**: neither `Port` nor `Disabled` | Same as Disabled, with a warning that `Realtime:Internal:Port` is not set | Development: start and drop notifications as before, with a warning that `Realtime:Internal` is not configured. Any other environment: refuse to start, naming `Port`, `Secret` and `Disabled` |
| **Incomplete**: `Port` without a secret of at least 32 characters, or `Secret` without `Port` | Refuses to start | Refuses to start |
| **Invalid**: port outside 1–65535, timeout outside 0.1–10, a secret with spaces or non-ASCII characters, or `Disabled=true` together with `Port` | Refuses to start | Refuses to start |

Startup errors and warnings name keys and whether a value is set, never the secret's value. A `Port`, `TimeoutSeconds`
or `Disabled` value of the wrong type stops startup in configuration binding.

- **Why Web starts without its listener.** Web serves every tenant page. Without the listener nothing reaches its
  screens later than before WAS-24, because the Live Screen keeps its 10-second rate while connected
  (`LiveScreenPolling`, rendered as `connectedPollingIntervalMs`). Refusing to start would take the whole tenant UI
  down for a slower-updates configuration.
- **Why Worker refuses.** New platform orders come from the Worker, and new-order awareness is the Live Screen's main
  job. Web cannot see the Worker's configuration, so a Web with its listener on would keep connected screens at 30
  seconds while a Worker without the channel pushes nothing. Outside Development a missing section is treated as a
  mistake, not as a choice.
- **Decision for Wasla.Api: the same policy as Worker.** Api shares the section and the deployment with Worker, and a
  Print Bridge report sent to Api is the only way an open print action learns Printing, Printed or Failed while
  connected (it does not poll while connected). A silently missing channel in Api would leave print status stale until
  a reopen. A deployment that does not run Api is not affected. A polling-only environment sets `Disabled=true` for
  Web, Worker and Api.

See [../operations/deployment.md](../operations/deployment.md#live-notifications).

**Receiving (Web).** `InternalTenantChangeListener` is a second Kestrel server inside the Web process, bound to the
IPv4 loopback address only, with one route (`POST /internal/tenant-changes`) and nothing else: no tenant resolution,
cookies, MVC or static files. The public listener the proxy forwards to does not serve that path. It answers 401 to a
missing or wrong secret (compared in constant time), 400 to anything that is not a complete, known message, and 202
after handing the notification to the hub. The tenant id in the message is accepted only because the caller proved the
secret; the most a message can cause is that the named tenant's open screens read their own state again.

**Sending (Worker, Api).** `WebTenantChangeNotifier` posts after the commit and waits at most `TimeoutSeconds`, with no
cookies, redirects or proxy. It never throws. After a failure (timeout, refusal, Web not running) it stops sending for
30 seconds and logs one warning, so a stopped Web cannot slow order synchronization or Print Bridge reports; the next
successful send logs that delivery resumed. Notifications in that window are dropped. A change type the channel does
not carry is dropped without pausing it.

## The browser

| File | Job |
|------|-----|
| `wwwroot/lib/microsoft-signalr/signalr.min.js` | The official browser client, `@microsoft/signalr` 8.0.29, unchanged from the npm package (integrity in its `LICENSE.txt`). Served from the app; no CDN at run time. |
| `wwwroot/js/realtime/wasla-realtime.js` | One connection per page (`window.WaslaRealtime.get`). Handlers are attached before the first start; the first start is retried (2, 5, 10, then every 30 seconds), because automatic reconnect does not cover it; automatic reconnect retries at 0, 2, 5, 10 and then every 30 seconds without giving up. Every delay after the immediate first retry is lengthened by a random 0–50 % (at most 45 seconds), so screens dropped together by a Web restart do not reconnect in the same second (WAS-25). Stopped on `pagehide` and started again if the page returns from the back/forward cache; a message that arrives after the stop reaches no screen. "Connected" means the hub's `tenantEventsReady` arrived (groups joined), not just that the transport opened. The hub URL carries `attempt=initial` or `attempt=reconnect` for the server's metrics only. `stats()` returns read-only counters (starts, failed starts, drops, ready messages, reconnects, messages) for tests and support. |
| `wwwroot/js/orders/orders-print-status.js` | Keeps every shown print action current (below). |
| `wwwroot/js/orders/orders-live-realtime.js` | Live Screen invalidation (WAS-24, below). |
| `wwwroot/js/orders/orders-item-answer.js` | An order page or side window whose order waits for the platform's answer (WAS-399). It subscribes to `OrderChanged` on the connection that the receipt status started and starts none of its own; without one its own look every 10 seconds remains. |
| `Views/Orders/_LiveConnectionScripts.cshtml` | Loads the SignalR client and `wasla-realtime.js`: on the Live Screen for every user, on the order-path page and the Orders list for `CanManualPrint` users. |
| `Views/Orders/_OrderPrintStatusScripts.cshtml` | Loads `orders-print-status.js`, only for users with `CanManualPrint`. |

Each print action carries `data-print-action-for` (the order) and `data-print-version` (the version it was rendered or
last updated at). `orders-print-status.js` reads `GET /orders/{id}/print-state` (Owner, Manager, Cashier; 404 for an
order not in this tenant; `Cache-Control: no-store`), which returns `{ orderId, version, mode, outcome }` from the same
`OrderPrintActionModel` the server-side render uses:

- **Notification:** only for an order that is on screen, and only when its version is higher than the shown one. A
  duplicate, stale or out-of-order notification fetches nothing.
- **On the Orders list** (`printStatusOnDemand`) the connection and the fallback reads run only while the side window is
  open: the list itself opens no connection and polls nothing.
- **One request per order at a time.** Notifications that arrive during a request cause exactly one more request
  afterwards. An answer older than what is shown is not applied, so a slow answer never moves the screen back.
- **While a manual print of the order is being submitted** the answer is left to that submit, which asks again when it
  finishes.
- **Connected (first time or after a reconnect):** every shown order is read at once, because notifications sent before
  or during the drop were missed. The fallback stops.
- **Disconnected or not yet connected:** every 10 seconds the shown orders are read, and only while a print action is on
  screen and the tab is visible. Nothing is polled when no detail is open. Returning to a hidden tab reads at once.
- `pagehide` stops the connection and the timers. A page restored from the back/forward cache reconnects, and that
  reconnect reads every shown order again.

What the action shows (`_OrderPrintAction.cshtml`, text from SharedResource in tr-TR, en-US, ar-SA and ru-RU):

| Newest receipt | Button | Status text (`role="status"`) |
|----------------|--------|-------------------------------|
| none | Print (`Orders.Print.Action`) | — |
| Pending | Waiting for the printer (`Orders.Print.InQueue`), disabled | — |
| Printing | Printing… (`Orders.Print.Printing`), disabled | — |
| Printed | Reprint (`PrintBridge.Reprint`) | Receipt sent to the printer (`Orders.Print.Status.Printed`) |
| Failed | Reprint | Receipt could not be printed (`Orders.Print.Status.Failed`) |
| Cancelled | Print, or Reprint when an earlier receipt was printed or failed | Not printed (order cancelled) or (order delivered), or only Not printed (`PrintJobStatusLabelKeys`) |

"Sent to the printer" is what Print Bridge's `mark-printed` means: the Windows spooler accepted the receipt; it is not
proof of paper output. A receipt is Cancelled only when it was waiting while its order ended (WAS-341,
[../integrations/print-bridge.md](../integrations/print-bridge.md#job-flow)), or when Print Bridge reports that it never
received the claim answer of such a receipt (WAS-342), or when a changed order got a new one (WAS-375); the operator may still print the order on purpose. The status text uses Bootstrap's theme-aware `text-success-emphasis` / `text-danger-emphasis` colours, and
`text-body-secondary` for a cancelled receipt, is written only when it changes (so it is announced once), and follows
the page direction in Arabic.

### Live Screen invalidation (WAS-24)

`orders-live-realtime.js` subscribes to `OrderChanged` and `AutomationSettingsChanged` on the page's single connection and
drives the existing snapshot coordinator (`O.liveStore`); it renders nothing itself.

| Connection state | Behavior |
|------------------|----------|
| Connected | An `OrderChanged` for a version the snapshot does not show yet, or any `AutomationSettingsChanged`, schedules one `requestRefresh()`: notifications within 150 ms are read together and notification-triggered reads are at least 1 second apart. The coordinator still runs one request at a time with one follow-up. Polling continues as a safety net: every **30 seconds** when Web's internal listener is on, every **10 seconds** when it is off (WAS-103), because the page's own connection says nothing about whether Worker and Api changes can reach it |
| Connecting, disconnected or reconnecting | Polling every **10 seconds**, as before WAS-24 |
| Each (re)connect, including after a back/forward-cache restore | One full snapshot read at once (notifications sent meanwhile were missed); a scheduled read is folded into it |

- The polling rate is switched with `setPollingIntervalMs` on the coordinator; a shorter rate reschedules the pending
  poll at once. Error backoff is unchanged.
- Both rates come from the server: `pollingIntervalMs` and `connectedPollingIntervalMs` in `waslaOrdersOptions`,
  rendered from `LiveScreenPolling` (`src/Wasla.Web/Realtime/LiveScreenPolling.cs`). `pollingRates()` keeps the normal
  rate while connected when the page gives no usable connected rate; the browser never lowers it on its own.
- Older or slower responses never replace newer state: the coordinator's single-flight, generation and mutation guards
  are unchanged.
- New-order detection, sound, browser notifications and the "silent first snapshot" baseline stay in the coordinator,
so an order is announced once however many invalidations arrive.
  leaves real orders off the board and carries their ids and waiting count; an invalidation makes the count and the
  one announcement of a new real order come sooner (WAS-117). Training is not paused or advanced.
- `pagehide` disposes the module only when the page is really unloading; a page kept in the back/forward cache keeps
  it, and the reconnect on `pageshow` reads the snapshot.

The print-status flow does not use the snapshot coordinator, and the Live Screen flow does not use the print-state
endpoint.

## Failure behavior

| Situation | Result |
|-----------|--------|
| SignalR send fails or times out in Web | Warning with the exception type; the work's result is unchanged; print actions catch up on reconnect or reopen, the Live Screen at its next poll |
| Web not running or refusing, seen from Worker or Api | One warning, 30-second pause, the work continues; screens catch up when they reconnect to the restarted Web |
| `Realtime:Internal` missing or disabled in Web | Web warns at startup and opens no listener. It does not offer the Print Bridge device hub, so devices keep their normal polling. Its Live Screens keep polling every **10 seconds** while connected, so ingested orders, automatic approvals and their sound and browser notification show within 10 seconds, as before WAS-24. Print actions show Worker and Api changes within 10 seconds only while disconnected, otherwise on reopen or reload |
| `Realtime:Internal` missing in Worker or Api | Development: a warning, and their changes are not pushed. Any other environment: the process refuses to start unless `Disabled=true` declares the environment polling-only |
| Web's listener on, but Worker or Api cannot deliver (a different port or secret, Web briefly unreachable) | Not visible to the page: a connected Live Screen stays at 30 seconds, so Worker orders can show **up to 30 seconds late** until delivery resumes. The sender logs a warning per 30-second pause, Web logs each refused request, and the `Wasla.Realtime` meter counts pauses and refusals ([../operations/observability.md](../operations/observability.md#live-notification-metrics)). Set the same values for all three processes |
| Browser never connects (blocked WebSockets and fallbacks, proxy without upgrade) | Print actions read every 10 seconds while shown; the Live Screen keeps polling every 10 seconds |
| Session revoked or tenant deactivated while connected | Connection closed at the next check (default 60 s; a deactivated tenant once the 5-minute host cache has expired, as for HTTP); reconnect is refused; the next page request goes to sign-in |
| Print Bridge device disabled or removed, its token replaced, or its restaurant inactive or not on Orders, while connected | Connection closed at the next check (default 60 s); a new one is refused. Its HTTP requests are refused at once |
| `receiptsWaiting` lost, or the device not connected | The receipt stays Pending and is read at the device's next poll |
| Notification lost while the page stays connected | Print action: not repaired until the next notification for that order, a reopen of the panel or a reload. Live Screen: repaired at the next poll (30 seconds with Web's internal listener on, 10 without it) |
| A client stops reading (frozen device, dead network) | Its outgoing buffer fills (about 2,000 small messages); then each send to its tenant's group waits the full 2-second bound (counted as `timeout`) until the server's client timeout (30 seconds) closes it. Other tabs receive everything; memory stays bounded. Measured in WAS-25 (`RealtimeLoadTests`) |
| Many tabs of one user, or a reconnect storm after a Web restart | Each tab is one connection, joins its groups once and reads its state once per (re)connect; reconnects are spread by jitter. Each tab announces a new order itself (one sound and notification per tab, as before live updates) |

## Limitations

- **One Web instance.** No backplane, no sticky routing. A second Web instance would need both, and the internal
  channel would reach only one instance. WAS-22 names multi-instance support as a goal; WAS-25 recorded the decision,
  the topology to use and the thresholds that should trigger it in [realtime-scale-out.md](realtime-scale-out.md).
- **A stuck client slows its tenant's sends.** Until the client timeout closes it, every notification to that
  tenant's group waits up to 2 seconds inside the request that sends it (see the failure table).
- **Announcements are per tab.** Two Live Screen tabs of one user both play the sound and show the browser
  notification for a new order. Live updates add no duplicates within a tab; cross-tab de-duplication would be a
  product decision.
- **Metrics are local.** The `Wasla.Realtime` meter is read on the server with `dotnet-counters`; there is no exporter
  or dashboard.
- **Not durable.** Notifications are not stored or replayed. Missed ones are covered by the read on reconnect, the
  fallback while disconnected, and for the Live Screen its poll while connected (30 seconds, or 10 without Web's
  internal listener). The print action does not
  read on a timer while connected (WAS-23 decision), so a lost print notification leaves it stale until the next
  notification of that order, a reopen or a reload.
- **The Live Screen polls less while connected** when Web's internal listener is on (30 seconds instead of 10, as
  WAS-24 asks for a lower-frequency fallback). Anything that changes the snapshot without a notice (the platform
  connection badge, the 2-minute Delivered window) then shows up to 30 seconds later than before while connected. Not
  measured yet; WAS-24 forbids removing polling without measurements, and the rate is one constant
  (`LiveScreenPolling.ConnectedWithInternalListenerIntervalMs`, rendered as `connectedPollingIntervalMs`).
- **Order versions are per order.** There is no tenant-wide order of changes; none is needed, because the screen
  always reads the whole snapshot. A previous Worker or Web running against the migrated schema changes orders without
  raising `ChangeVersion` or announcing them, so stop every old process before a new one starts.
  7bd1bca and stays removed); an invalidation only refreshes the real-order count.
- **The hub send is awaited** (at most 2 seconds) inside the request that recorded the change: a manual print, an
  Approve or a Print Bridge report to Web can take that much longer when a client's connection is slow.
- **Mixed versions.** A previous Worker or Api running against the migrated schema inserts jobs at version 0 and does
  not bump versions, which breaks the ordering; stop every old process before any new one starts
  ([../operations/deployment.md](../operations/deployment.md#live-notifications)).
- **Worker and Api need `Realtime:Internal`** on the same machine as Web (loopback only). Outside Development they
  refuse to start without it unless the environment is declared polling-only. Each process checks only its own
  configuration, so a port or secret that differs from Web's is not caught at startup; it shows as sender warnings
  and refused requests (failure table above).
- **Concurrency evidence.** Version and single-announcement behavior are tested with SQLite, which serializes writers.
  On SQL Server, locking of the serializable creation path is tested for a manual first print
  (`Orders/ManualOrderPrintRaceSqlServerTests.cs`) and for receipts that meet in a deadlock, each announced once
  (`Orders/ReceiptDeadlockSqlServerTests.cs`).
  the channel.

## Tests

- WAS-364, the app: `PrintBridgeNoticeChannelTests.cs` runs Print Bridge's own connection code against the real hub;
  `PrintBridgeNoticeTests.cs` (Wasla.PrintBridge.Tests) runs the real engine with notices under the test's control.
- WAS-364: `PrintBridgeHubTests.cs`: the real Web pipeline with a real .NET SignalR client and, for the wire format, a
  plain WebSocket. Every device of a restaurant hears about its receipts and no other restaurant's does, also on another
  restaurant's host; the exact frames; reprints, Worker receipts through the loopback listener; nothing for duplicates, a
  rolled back creation or status reports; each refusal with the device API's status and code; each revocation closes an
  open connection and only that one, and so does a check that fails; a hanging or failing device send leaves the receipt
  and the screens' notification alone; an open connection leaves `LastSeenAt` alone; polling and claiming with and without a
  connection. **Not proven there:** the databases are SQLite, which serializes writers, so no SQL Server locking or race
  between a revocation and a check is shown; server and client share one process, so no Nginx, TLS, proxy timeout or lost
  network is involved; the client is not Print Bridge and nothing is printed.
- `tests/Wasla.UnitTests/Realtime/PrintJobChangeNotificationTests.cs`: publish after commit, nothing for work that did not
  happen, Pending → Printing → Printed/Failed, reprint versions, retries, concurrent final reports, failing notifier.
- `InternalTenantChangeChannelTests.cs`: configuration validation, message validation, sender timeout, pause and payload.
- `TenantEventsHubTests.cs`: real Web pipeline with two tenants and a real SignalR client: tenant isolation, roles,
  no client-chosen group, Origin, session revocation closes the connection, Worker receipts through the loopback
  listener, the listener's refusals, the `print-state` endpoint.
- `PrintStatusBrowserTests.cs`: headless Chromium, details page (LTR and RTL) and the Live Screen modal, including the
  disconnected fallback and the read on reconnect.
- `Web/OrderWindowBrowserTests.cs`: the side window connects when it opens and disconnects when it closes.
- WAS-399: `order-item-answer.test.js` (when an order is looked at and when not, on a manual clock) and
  `Web/OrderItemRemovalBrowserTests.Answer.cs` (headless Chromium: the answer on the open page and window through the live
  connection alone and through the timer alone, the user's place, an open dialog and history, an ended session).
- `realtime-client.test.js`, `order-print-status.test.js`: the two browser modules.
- WAS-24: `OrderChangeNotificationTests.cs` (ingestion insert, update and unchanged; every lifecycle action; refused
  and failed actions; failing notifier; tenant attribution), `TenantEventsHubTests.cs` (Kitchen and Viewer get order
  changes but never print status, a Cashier gets both, tenant isolation, Worker ingestion through the loopback listener,
  revocation of a Kitchen connection), `InternalTenantChangeChannelTests.cs` (the `OrderChanged` message),
  `live-screen-invalidation.test.js` (coalescing, skipping versions already shown, polling rates, reconnect read,
  dispose, the coordinator's rate switch), `live-screen-handshake.test.js` (the ready message: registered before start,
  awaited again on every reconnect, nothing connected, read or polled faster before it, no leftover timers or handlers
  `OrderChangeNotificationTests.cs` also covers `ChangeVersion` (1 on insert, +1 per change, twenty concurrent raises
  all distinct, never outside a transaction, carried by the snapshot) and `LiveScreenRealtimeBrowserTests.cs` (headless Chromium in English and Arabic: push without polling, one
  announcement per new order through a burst, lifecycle action, disconnected fallback, reconnect, back/forward-cache
- WAS-403: `AutomationSettingsNotificationTests.cs` (each switch announced once, after its commit and to its own tenant;
  nothing for a failed save or one that switches neither setting; a failing notifier), `TenantEventsHubTests.cs` (a save
  through the settings endpoint reaches the tenant's Kitchen screen with the type only, and no other tenant),
  `live-screen-invalidation.test.js` (one read per notice, a burst of saves, the read on reconnect) and
  `LiveScreenRealtimeBrowserTests.cs` (the settings menu of another user's open page follows without polling).
- WAS-204: `live-screen-burst-reads.test.js` (the invalidation driving the real coordinator on a manual clock:
  notifications before a read, during a slow one and around its answer read together, one request at a time, a change
  stored after the read under way was handled read by the follow-up; the store's opening read under way when two
  changes arrive within a second of the connect read, the second coalesced into the read the first scheduled and that
  read run as the opening read's follow-up, showing both; a snapshot endpoint that does not answer for 150 seconds makes
  six reads through the coordinator's timeout and backoff, with or without notifications). The burst check in
  `LiveScreenRealtimeBrowserTests.cs` therefore counts only the reads the invalidation asked for, from its `stats()`
  counters at each read's start; the store's opening read (the first read after the page asked for it), polls and
  retries are not. It counts once all five notifications have arrived, the store's opening read has been asked for,
  every read the page started has been answered and handled (or has failed) and no read is waiting to be asked for, not
  after a quiet period. The store asks for its opening read only once the notification settings have loaded, so it can
  come after the live connection's own read. Without it in that condition,
  `ReadsSettle_OnlyAfterASlowReadAndTheFollowUpQueuedDuringItAreHandled` held the opening read instead of the first
  notification's in full CI, and both notifications were read as its follow-up. That test now holds the settings request until the connection's read is over, so every run has that order,
  checks that reads do not count as settled meanwhile, takes its counts in one evaluation once both opening reads are
  over, and checks that the held request is the read the first notification asked for. It then holds that read with a
  follow-up queued during it, and the follow-up, each for longer than a quiet period, and checks on the page's own clock
  that the reads never count as settled meanwhile. Its waits for the page are on the page's clock: the test process,
  with the test web host in it, can be paused on a loaded CI runner, and a wait timed there reports a page that has
  already done what it waits for as not having done so. Its failure messages list every read (start, end, cause, HTTP
  status or abort), the notifications' arrival times and versions, the test's steps, and the invalidation's counters.
- WAS-25: `RealtimeLoadTests.cs` (lightweight .NET SignalR clients over WebSockets against the real Web pipeline:
  many tabs across tenants and roles under concurrent bursts through the hub and the internal channel, each tab
  receiving exactly its own tenant's streams; reconnect storms; revocation and demotion during a storm; a client that
  stops reading; tabs closed during a burst; sizes bounded and configurable, see
  [../operations/testing.md](../operations/testing.md#realtime-load-tests)), `RealtimeMetricsTests.cs` (every
  instrument, result and reason, the active count back to zero, bounded tags, no secret in tags or logs),
  `RealtimeLifecycleBrowserTests.cs` (headless Chromium: several Live Screen pages of one user with one connection
  each, one announcement per page, closing pages and navigating away releases connections, notification permission
  never requested and settings unchanged in the default, denied and granted states, English and Arabic) and
  `realtime-resilience.test.js` (jitter and its spread over a storm, the attempt label, 100 stop/start cycles, messages
  after stop, 1,000 invalidations against the real coordinator, an invalidation during a read, one announcement through
  reconnects, disposal).
- WAS-103: `InternalRealtimeStartupPolicyTests.cs` (sender hosts built as in Worker `Program.cs`: refused outside
  Development without the channel, started with `Disabled=true` and in Development, every incomplete and invalid
  state refused in Development and Production, each state logged differently),
  `WebInternalListenerStartupTests.cs` (Web hosts built as in Web `Program.cs`: the same incomplete and invalid states
  refused, the listener-off warning for a missing and a disabled listener, the 10- and 30-second rates; both files
  assert an obvious fake secret is absent from every exception and log line), `LiveScreenPollingRenderingTests.cs` (the Live Screen page renders 10 seconds while connected without the listener,
  missing or disabled, and 30 with it, and never the secret), `live-screen-invalidation.test.js` (`pollingRates()` and
  10 seconds while connected without the listener) and `LiveScreenRealtimeBrowserTests.cs` (the other browser tests
  run with the listener on; one checks a connected page without it stays at 10 seconds through a reconnect).

## Source map

| Concern | Location |
|---------|----------|
| Contract | `src/Wasla.Application/Abstractions/Realtime/ITenantChangeNotifier.cs` |
| Version helper, publisher, null notifier | `src/Wasla.Infrastructure/Realtime/TenantChangePublisher.cs` |
| Internal channel (options, message, sender) | `src/Wasla.Infrastructure/Realtime/InternalTenantChanges.cs` |
| Hubs, groups, notifier, origin check, revalidation, listener, registration | `src/Wasla.Web/Realtime/` |
| Device sign-in of the device hub | `src/Wasla.Web/Middleware/PrintBridgeAuthMiddleware.cs`, `src/Wasla.Infrastructure/Services/PrintBridgeAuthService.cs` |
| Metrics (meter `Wasla.Realtime`) | `src/Wasla.Infrastructure/Realtime/RealtimeMetrics.cs` |
| Scale-out decision | [realtime-scale-out.md](realtime-scale-out.md) |
| Print state endpoint | `OrdersController.PrintState` (`GET /orders/{id}/print-state`) |
| Print action | `Areas/Tenant/Views/Orders/_OrderPrintAction.cshtml`, `Models/Orders/OrderPrintActionModel.cs` |
| Order change publishing | `OrderIngestion`, `OrderActionService` |
| Settings change publishing | `TenantOrderSettingsService` |
| Browser | `wwwroot/js/realtime/wasla-realtime.js`, `wwwroot/js/orders/orders-print-status.js`, `wwwroot/js/orders/orders-print.js`, `wwwroot/js/orders/orders-live-realtime.js`, `setIntervalMs` in `orders-live-store.js` |
