# Order synchronization

## Purpose and scope

This document describes how Wasla pulls platform orders into each tenant database and how the Worker orchestrates that work.

It owns:

- Worker cycle timing and tenant parallelism
- Per-connection eligibility, circuit breaker, and sync logging
- Provider fetch windows and pagination (Trendyol GO, Yemeksepeti)
- Order upsert idempotency and the unchanged-order short circuit

It does not own order lifecycle transitions after sync (see [lifecycle.md](lifecycle.md)), Print Bridge printing, or tenancy/connection-string resolution (see [../architecture/tenancy.md](../architecture/tenancy.md)).

This document describes committed source, not uncommitted working-tree changes. Pagination caps, the unchanged-order short circuit, quieter Worker cycle logs and host-cancellation handling are committed on `dev`.

## Architecture overview

```text
OrderSyncWorker (Wasla.Worker)
  → load active tenants from CentralDb
  → OrderSyncCycleRunner
      Phase 1, every tenant (max 5 at a time):
      → IOrderSyncService.SyncTenantWithResultAsync
          → for each due PlatformConnection: the current window, ending now
              → IFoodPlatformClient.FetchOrdersAsync (every page; each Trendyol GO request waits for the shared limiter)
              → upsert by Platform + ExternalOrderId (idempotency key)
              → move the checkpoint to now, unless the window was a hot window ahead of a history gap
      Phase 2, tenants whose history is behind, round-robin, ≤ 12 rounds, ≤ 30 s:
      → IOrderSyncService.BackfillTenantAsync: the oldest missing window per behind connection
          → fetch every page, upsert, move the checkpoint to the window end
```

Each tenant has at most one connection per platform. `StoreId` is provider configuration for that location. `Platform + ExternalOrderId` above is order idempotency, not connection identity. See [../architecture/tenancy.md](../architecture/tenancy.md).

Primary sources:

- `src/Wasla.Worker/Jobs/OrderSyncWorker.cs`
- `src/Wasla.Infrastructure/Sync/OrderSyncService.cs` (the polling pass: windows, checkpoints, connection health)
- `src/Wasla.Infrastructure/Sync/OrderIngestion.cs` (what happens to one observed order; see [Shared ingestion](#shared-ingestion-was-18))
- `src/Wasla.Infrastructure/Sync/OrderFetchWindowPlanner.cs`
- `src/Wasla.Infrastructure/Sync/OrderSyncCycleRunner.cs`
- `src/Wasla.Integrations/Platform/TrendyolGo/TrendyolGoFoodPlatformClient.cs`
- `src/Wasla.Integrations/Platform/TrendyolGo/TrendyolRequestRateLimiter.cs`
- `src/Wasla.Integrations/Platform/Yemeksepeti/YemeksepetiFoodPlatformClient.cs`

## Webhooks and polling

The WAS-17 decision for Trendyol GO is webhook first, with polling as the safety net that reconciles what webhooks miss. That webhook path is built (WAS-175, [design and state](../integrations/provider-webhooks.md#trendyol-go-meal-webhook-for-every-restaurant-was-175)) and off by default; nothing is registered in production yet, so polling is the ingestion path for every Trendyol GO connection today. Yemeksepeti orders are pushed by the Delivery Hero middleware to Wasla.Api (WAS-306, [yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md)); its fetch returns nothing.

The evidence and the open provider questions are in [../integrations/provider-webhooks.md](../integrations/provider-webhooks.md). It explains why the Trendyol GO webhook (3 retries, no events for `Picking` or `Invoiced`, no documented ordering) does not allow polling to be removed.

Polling is a safety net only if it sees every change, so it must:

- Ask for every provider status, including the terminal ones (delivered, cancelled, seller-cancelled).
- Resume from the last point it fully processed after any outage, instead of a fixed lookback.
- Tolerate overlapping and repeated results without duplicating orders or side effects.

For Trendyol GO this is described in [Checkpoint and outage recovery](#checkpoint-and-outage-recovery). Yemeksepeti is pushed, not polled ([yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md)).

A webhook event leads to a **targeted reconciliation** (`OrderSyncService.ReconcileConnectionAsync`): one connection's window from just before the event to now, at most one fetch window, ingested through the shared path. It never moves the checkpoint, the last attempt or the failure counters, and it does not replace the polling pass. Such reads start at most 10 times in any 10 seconds, so a burst of events leaves polling at least 30 of its 40 requests.

Polling and webhook events write through one path ([Shared ingestion](#shared-ingestion-was-18)). How a Trendyol GO event finds its restaurant is in [the WAS-175 design](../integrations/provider-webhooks.md#trendyol-go-meal-webhook-for-every-restaurant-was-175).

## Worker cycle

| Constant | Value | Source |
|----------|-------|--------|
| Cycle interval | 15 seconds | `OrderSyncSchedule.WorkerCycleSeconds` (Application), used by `OrderSyncWorker.CycleIntervalSeconds` and by the Live Screen's stale threshold ([live-screen.md](live-screen.md#platform-connection-status-header)) |
| Catastrophic cycle backoff | 30 seconds | `OrderSyncWorker.CatastrophicFailureBackoffSeconds` |
| Max parallel tenants | 5 | `OrderSyncWorker.MaxParallelTenants` |
| History recovery per cycle | at most 12 rounds of one window per behind connection | `OrderFetchWindowPlanner.MaxRecoveryWindowsPerCycle` |
| History recovery time budget | 30 seconds (no new round or turn starts after it) | `OrderSyncCycleRunner.BackfillBudget` |

Behavior:

- The Worker process stays running. Web does not start or stop Worker OS processes.
- Each cycle loads **active** tenants assigned to Wasla Orders from CentralDb (`IsActive` and `Product` Orders, `OrdersTenantQueries.ActiveOrdersTenants`, WAS-235). `OrderSyncService` reads the assignment again before each tenant pass and each connection pass. A tenant that has left Orders is skipped there with `WasNotOrdersTenant = true`, without a provider call or a tenant database opened. A pass that has already started its connection still finishes it; stopping in-flight work is the cutover's job (WAS-240).
- `OrderSyncCycleRunner` runs the cycle in two phases. Phase 1 is every tenant's current pass, up to five tenants at a time, so every eligible tenant gets its current-window check before any history recovery starts. Phase 2 is history recovery ([Current window first, then history](#current-window-first-then-history)) for tenants whose current pass reported a history gap: round-robin, one window per behind connection per turn, at most 12 rounds and only within the 30-second budget, starting from a different tenant each cycle. A tenant whose turn fails stops for this cycle. One tenant’s exception does not stop the others.
- The next cycle starts after both phases, as before (15 seconds after the previous start, or at once if the cycle took longer).
- Development uses `WorkerConsole` for cycle/tenant summaries. Non-Development logs cycle start at Debug and cycle completion at Debug (Warning if any connection failed).
- Per-tenant sync starts a `Activity("Wasla.OrderSync")` and scopes `TraceId` / `TenantId` into logs.
- After each tenant's sync, the cycle also reads that tenant's open guided-demo practice orders (`IGuidedDemoDeliverySimulator.AdvanceDueAndPlanAsync`: one small read, plus an update only when a stage is due) and hands the next practice deadline to `GuidedDemoScheduler`. That second hosted service in the Worker moves a practice order at its deadline between cycles. It touches only `GuidedDemoSessions` and changes none of the constants above: provider calls, webhooks and real orders keep this cycle's cadence. See [../product/onboarding.md](../product/onboarding.md#what-is-left-of-the-guided-setup).

## No order intake switch

Order intake is not a setting (WAS-343, owner decision of 2026-12-23). A connected platform always delivers its orders: the Worker syncs every active connection of every active Orders tenant, whatever the tenant's settings row holds, and neither the Trendyol GO webhook nor the Yemeksepeti dispatch refuses an order because of a setting. A restaurant that does not want orders closes its store on the platform: from Store status where Wasla can close that platform's store ([../integrations/platform-store-management.md](../integrations/platform-store-management.md); the screen is part of Pro and Enterprise), otherwise from the platform's own panel. Order settings and each connection's page show a row that says so, where the two switches used to be. Nothing replaces them in Central Admin.

The tenant migration `RemoveTenantOrderIntakeSetting` drops the former setting's column and makes every platform connection active, because no screen can turn one on again. `PlatformConnection.IsActive` stays as internal state ([eligibility](#platform-connection-eligibility)): an inactive connection is not polled and refuses new pushed orders, but status updates for orders Wasla already has from it are applied (the Yemeksepeti status callback, and the Trendyol GO webhook's documented cancellation).

Auto Approve and automatic receipt creation remain separate settings.

## Platform connection eligibility

For each tenant, connections are loaded from TenantDb.

A connection is synced when all of the following hold:

- `IsActive`
- Circuit is not open (`CircuitOpenUntil` null or in the past)
- Due by interval (`LastSyncAttempt` null, or older than `SyncIntervalSeconds`)

Skipped connections (inactive, circuit open, or not due) are logged; they do not fail the tenant cycle.

## Fetch resilience and circuit breaker

Each fetch window uses a Polly pipeline in `OrderSyncService` (a retry fetches the whole window again from page 0, and every request of it takes a new limiter permit):

| Setting | Value |
|---------|-------|
| Max retry attempts | 3 |
| Retry delay | 2 seconds, exponential, with jitter |
| Handled exceptions | `HttpRequestException` except HTTP 429, `TimeoutException`, `TimeoutRejectedException` |
| Whole-fetch timeout | 15 seconds for clients without a fetch window (Yemeksepeti, mocks). None for Trendyol GO: it may queue for the shared request limiter, and each of its HTTP requests keeps the `HttpClient` timeout (`Platform:TrendyolGo:RequestTimeout`, default 15 seconds) |

HTTP 429 is not retried by Polly: the Trendyol GO client has already retried that page (see [HTTP 429](#http-429)).

On failure (after the pipeline / upsert path throws):

- Everything the failed attempt left unsaved in the tenant pass's change tracker is discarded first: an order graph whose insert failed, an update's scalar changes and new items after its transaction rolled back, an unsaved checkpoint or counter change. Order, item and option entities are detached; the connection returns to its stored values. A failed order is therefore never stored by the failure report or by a later connection in the same pass, and its new-order side effects (auto-approve, receipt) run once, when a later attempt inserts it.
- The failure report is saved through a **new context for the same tenant**, which can write only these rows:
  - `ConsecutiveFailures` increments
  - When `ConsecutiveFailures >= 5`, `CircuitOpenUntil` is set to **UTC now + 5 minutes**
  - A `SyncLog` with `Failed` status and an `IntegrationError` row are persisted (sanitized exception message and type; no payloads, credentials or customer data)
- If saving the report itself fails, that exception reaches the Worker's per-tenant handler; the failed order changes were already discarded and are not stored.
- The checkpoint stays at the end of the last window that completed (see [Failure and checkpoint rules](#failure-and-checkpoint-rules))
- The failure is logged; other connections and tenants continue

On success, consecutive failures and circuit open state are cleared. The checkpoint is at the end of the last completed window that started at it (a hot window ahead of a history gap does not move it).

### Host cancellation

If `OperationCanceledException` is thrown because the Worker cancellation token is requested (host shutdown), the connection failure path is **not** taken: the exception is rethrown and is **not** persisted as a sync failure / circuit open.

## Checkpoint and outage recovery

Source: `OrderFetchWindowPlanner` and `OrderSyncService.SyncConnectionAsync`.

The checkpoint is the existing `PlatformConnection.LastSuccessfulSync` column. Everything the provider reports as modified before the checkpoint has been fetched and persisted. It is the end of the last completed fetch window that started at the checkpoint, which is the moment that window was planned, not the moment the run finished. It is saved as soon as each window completes. The tenant Platform connections page and the Central Admin tenant view show this value as the last successful sync, so after an outage it shows how far history has been recovered. No schema change was needed.

| Setting | Value | Source |
|---------|-------|--------|
| Overlap before the checkpoint | 5 minutes | `OrderFetchWindowPlanner.CheckpointOverlap` |
| Lookback without a checkpoint | 1 hour | `OrderFetchWindowPlanner.InitialLookback` |
| Window length (Trendyol GO) | 1 hour | `TrendyolGoFoodPlatformClient.FetchWindowLength` |
| Recovery workload cap | 12 windows per connection per Worker cycle | `OrderFetchWindowPlanner.MaxRecoveryWindowsPerCycle` |

The recovery workload cap bounds how much history one connection recovers per cycle. It is **not** rate-limit protection: each window can take up to 20 page requests, so 12 windows can be 240 requests. The request rate is governed only by the [request limiter](#trendyol-go-request-limiter).

### Current window first, then history

Current pass (phase 1) of a connection:

1. A connection that has never completed a sync uses `[now − 1 hour, now]` and moves the checkpoint to now. Connecting a store does not import older history.
2. When `[checkpoint − 5 minutes, now]` fits one window (the checkpoint is at most 55 minutes old, so it already lies inside the window ending now), that window is fetched and the checkpoint moves to now. A checkpoint later than now counts as now. A client without a maximum window (Yemeksepeti and the mock clients) always takes this path with a single fetch.
3. Otherwise the history is behind (an outage). The **hot window** `[now − 1 hour, now]` is fetched and persisted first, so new and recently changed orders keep arriving. The checkpoint does **not** move: the gap before the hot window is still unprocessed. The connection reports `BackfillPending`.
4. If the hot window fails, the connection does no history recovery this cycle, and the checkpoint does not move.

The current pass stores its `now` as `LastSyncAttempt`, and a window that covers everything since the checkpoint ends at that same instant. A windowed connection is therefore **behind** exactly while `LastSuccessfulSync < LastSyncAttempt` (`OrderSyncService.IsHistoryBehind`).

Backfill turn (phase 2), for a connection that is active, has its circuit closed, succeeded on its last attempt (`ConsecutiveFailures = 0`) and is behind:

1. The oldest missing window `[checkpoint − 5 minutes, checkpoint + 55 minutes]` (at most one hour, never past now) is fetched, every order is upserted, and the checkpoint moves to its end and is saved.
2. Each turn re-reads the 5-minute overlap, so the checkpoint advances 55 minutes per turn. Windows move strictly oldest first and never skip time.
3. Turns continue until the connection is no longer behind. The last turn is `[checkpoint − 5 minutes, now]`: it reaches the hot window's end (or later), so the checkpoint becomes current **in the same cycle** ("Order history recovered"), and the next current pass is an ordinary one-window pass. The checkpoint never jumps to the hot window's end on the strength of the hot window alone: the last turn fetches the part history shares with the hot window again, and idempotent upserts absorb it.
4. If the budget or the 12-round cap ends recovery first, or a turn fails, the checkpoint stays at the end of the last completed historical window and the connection stays behind. The next cycle continues from there.

With the defaults, one cycle recovers at most 12 × 55 minutes = 11 hours of history per connection, if the 30-second budget and the request limiter allow. Recovery time therefore depends on pages per window, the request limiter, the 12-window cap, the 30-second phase budget and the Worker schedule (see [Capacity model](#capacity-model)).

The overlap covers clock skew between Wasla and Trendyol GO, a provider that indexes a change a little late, and the boundary instant, because the documentation does not say whether the date bounds are inclusive. Results that the overlap fetches again are idempotent (see [Overlap and repeated results](#overlap-and-repeated-results)).

### Failure and checkpoint rules

- A window fails when a page fails after retries, a response is malformed (invalid JSON or pagination metadata), the page cap is reached while more pages remain, HTTP 429 persists after the client's retries, a repeated package conflicts, or an order cannot be persisted. The checkpoint does not move past it, and that connection's recovery stops for this cycle.
- Earlier completed windows stay stored, and their checkpoint is already saved. The next attempt starts 5 minutes before it.
- Orders of a successful hot window stay stored even if a later historical window fails.
- Orders of the failing window that were saved before the failure are fetched again by the next attempt and update idempotently. The order whose save failed is not stored at all (an update stays at its previous state), so the next attempt inserts or updates it normally.
- **An order whose values the database refuses** (a text longer than its column, an amount out of range, a constraint; `OrderIngestion.RefusedValueReason`) does not keep the other orders of its fetch out. Its changes are dropped, it uses up no number, and the remaining orders are stored; the window fails after the last one. Because the checkpoint stays, the next attempts meet the same order again, and new orders keep coming in with each of them. After five failed attempts the circuit opens for 5 minutes at a time, as for any failing connection. Each refused order is logged as an error with its ids and the reason (the SQL error number, never the database's text, which can quote a customer's data). The sync log and the integration error hold the number of refused orders and the first reason. The targeted reconciliation of a webhook event does the same and then fails, so the event's attempt still counts as failed.
- Every other failure while saving (a timeout, a deadlock, a lost connection, an unknown error) ends the window at that order.
- Host cancellation, including while waiting for the request limiter or a 429 delay, records no failure and leaves the checkpoint at the last value already saved, which is never past unprocessed data.
- A connection's checkpoint, credentials and orders live in its tenant database. One tenant's failure or recovery does not change another tenant's window.
- No tenant change is held unsaved while a request waits: the attempt time is saved before the first provider call, a window is fetched completely (and throttled) before anything from it is written, and no transaction is open during a provider call.

### Trendyol GO request limiter

Source: `TrendyolRequestRateLimiter`, registered as a **singleton** in Real mode. Every Trendyol GO client instance (typed HTTP clients are transient) and every tenant in the Worker process share one budget. The client cannot be built without it.

- **Budget:** at most **40 requests in any rolling 10 seconds** (`DefaultPermitLimit`, `DefaultWindow`).
- **Algorithm:** a rolling log of grant times. A request starts at once while fewer than 40 started in the last 10 seconds, so a low-volume request never waits. Otherwise it waits asynchronously until the oldest grant leaves the window. Waiters are served one at a time, in arrival order.
- **What counts:** every HTTP attempt to the packages endpoint takes one permit before it is sent. That includes every page of a window, every 429 retry and every page of a Polly whole-window retry. Order actions (accept, invoice, reject) and Yemeksepeti are not limited by it.
- **Waiting:** `Task.Delay` on the injected `TimeProvider`, cancelled by the Worker's stopping token. No thread is blocked and no database transaction is open while waiting.
- **Scope:** one process. Several Worker instances would each have their own 40, which could exceed a global quota. They need a distributed limiter (see [Known gaps](#known-gaps)).
- **Store and menu calls** (WAS-266) never use this instance. They have their own instances of the same class, one for `/store/meal` and one for `/product/meal`, each at 40 per 10 seconds, so a 429 on them never pauses package polling, and a 429 here never pauses them ([food-platforms.md](../integrations/food-platforms.md#branch-and-menu-capability-was-266)).

### HTTP 429

When a page request answers 429 Too Many Requests, the Trendyol GO client:

1. Reads `Retry-After` as seconds or as an HTTP date, whichever .NET parsed. The wait is that value, at least 0 and at most **60 seconds** (`MaxThrottleDelay`). Without a usable header it waits **10 seconds** (`DefaultThrottleDelay`).
2. Pauses **every** Trendyol GO package request in the process until then (`TrendyolRequestRateLimiter.Defer`), because the quota may be shared.
3. Takes a new permit and retries the **same page** of the same window.
4. Gives up after **2 retries** (3 attempts per page, `MaxThrottledRetries`). The window then fails with HTTP 429: the checkpoint does not move and nothing of the window is recorded as successful. Polly does not retry a 429 again.

The warning `Provider throttled the request; retrying the same page` carries the page, attempt, delay and its source (`retry-after` or `fallback`), never the response body or headers.

### Capacity model

Assumptions until Trendyol GO confirms the scope of its limit in writing:

- The Authorization page documents 50 requests per 10 seconds to the same endpoint. It does not say whether that is per supplier, per integrator or per source IP.
- The Worker therefore shares one conservative budget of 40 per 10 seconds (4 requests per second) across all Trendyol GO tenants in the process.
- Stage load testing cannot settle the scope: it needs written provider confirmation.

| Tenants (one Trendyol GO connection, one page per current window) | Requests per pass | Quota time for one pass |
|---|---|---|
| 20 | 20 | Immediate (within the first 40) |
| 300 | 300 | The 300th request starts after 70 seconds (40 at once, then 40 every 10 seconds); about 75 seconds at a steady 4 per second, plus response times |

- With 20 tenants the current pass of every tenant fits one burst, and phase 2 can use the rest of each 10-second window for history recovery.
- With 300 tenants a complete polling pass takes over a minute of quota alone. If the quota is global, polling cannot be the primary real-time path for 300 tenants.
- **Webhooks are the intended primary real-time path.** Polling is the reconciliation, outage-recovery and webhook safety net.
- More Worker instances do not increase a global external quota. They need a distributed limiter, and tenant leases so two Workers do not poll the same tenant.
- Recovery duration depends on pages per window, the request limiter, the 12-window cap, the 30-second phase budget and the Worker schedule.

### Trendyol GO request

Source: `TrendyolGoFoodPlatformClient`. Official reference: "Sipariş Paketlerini Çekme" in the Trendyol GO Yemek documentation (developers.tgoapps.com), checked 2026-10-06.

`GET /integrator/order/meal/suppliers/{supplierId}/packages`, one request per page of a window:

| Parameter | Value |
|-----------|-------|
| `packageStatuses` | `Created,Picking,Invoiced,Cancelled,UnSupplied,Shipped,Delivered`: every value the documentation lists, with its casing |
| `size` | 50 (`FetchPageSize`, the documented maximum) |
| `page` | 0, 1, 2, … |
| `storeId` | The connection's `StoreId`, when set |
| `packageModificationStartDate` | Window start, Unix epoch milliseconds |
| `packageModificationEndDate` | Window end, Unix epoch milliseconds |

Package times: `packageCreationDate` becomes the order's `CreatedAtPlatform` (its order time) and `packageModificationDate` its `PlatformModifiedAt`, both epoch milliseconds in UTC. The documentation shows them only in the sample response, without a prose definition; a missing or non-positive value stays null. The partner panel's "Sipariş Tamamlandı" time is a different event and is not used.

`DefaultOrderStatusMapper` maps the terminal statuses: `Delivered` → Delivered, `Cancelled` → Cancelled, `UnSupplied` (seller cancellation or rejection) → Cancelled.

The documentation does not state a maximum date range, how far back packages can be queried, whether the bounds are inclusive, or the sort order. Its "Servis Limitleri" page says limits will be published later. The one-hour window is therefore the span this client has always queried, not a documented limit. The Authorization page documents at most 50 requests to the same endpoint in 10 seconds (HTTP 429 above that); the [request limiter](#trendyol-go-request-limiter) keeps the whole process at 40. These points are part of the Stage validation and are not yet proven against the real API.

### Pagination hard cap

Page indexes start at **0**. Only Trendyol GO pages: since WAS-306 Yemeksepeti orders are pushed to Wasla.Api, and its fetch returns nothing ([yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md)).

| Setting | Trendyol GO |
|---------|-------------|
| Page size | 50 (`FetchPageSize`) |
| Hard page cap | 20 pages per window (`MaxFetchPages`) |
| Most results per fetch | 1000 packages per window |

Rules:

- Malformed pagination metadata (negative page/total, echoed page not advancing, empty page while more pages claimed) **fails the sync** for that connection.
- If the provider still claims more pages when the hard cap is reached, sync **fails** (`page cap reached while more pages were reported`) and the checkpoint does not move past that window. A truncated window is never stored as complete.
- Successful completion within the cap returns the collected results.

## Fetch-level duplicate handling

While a paginated fetch is collecting results, the Trendyol GO client keys nonblank package ids (`ExternalOrderId` from the package).

Signature compared for a repeated id: provider status (`ExternalStatus`), total (invariant-culture string), customer note (`CustomerNote`), and item count (`Items.Count`).

| Repeated nonblank id | Behavior |
| --- | --- |
| Same signature | Keep one result. Do not add a second copy. |
| Different signature | Fail that connection's fetch. Do not pick one snapshot silently. |

A blank id is not entered in that map, so blank ids are not collapsed together. This dedupe is inside one provider fetch (one Trendyol GO window). It is not database idempotency: the same package returned by two windows or two runs is handled by the upsert (see [Overlap and repeated results](#overlap-and-repeated-results)).

## After the fetch

Each fetched order goes to `OrderIngestion.IngestPackageAsync` with the tenant's database and the connection it was fetched for.

The orders of one fetch are stored oldest first by the platform's order time, not in the provider's list order (`OrderIngestion.OldestFirst`, for polling and for the targeted reconciliation of a webhook event). A provider may list the newest first, and the older order must get the lower [own number](lifecycle.md#waslas-own-order-number-was-358). Equal times keep the provider's order, so two observations of one package are applied as listed. An order without a plausible time comes last, because the time Wasla stores it stands in for its order time. The order holds within one fetch only: after an outage the hot window is stored before the history behind it.

- An order whose `ExternalOrderId` is missing or blank is skipped. It is not inserted.
- An order whose own platform, store or supplier contradicts the connection is refused (see [Ownership of fetched orders](#ownership-of-fetched-orders)).
- Every other order is upserted by `Platform` + `ExternalOrderId` (`IdempotencyKey`). That database rule is separate from the page-level duplicate check above.

## Shared ingestion (WAS-18)

Source: `src/Wasla.Infrastructure/Sync/OrderIngestion.cs`.

`OrderSyncService` is the polling caller. It owns the provider fetch, the windows, the checkpoint, the failure counters and the circuit. `OrderIngestion` owns what happens to one observed order: provider observation → normalization (plausible provider times, the status mapper) → tenant/store validation → idempotent order write → guarded lifecycle transition with its side effects (auto-approve, the provider-accepted receipt, the live notification). It writes only to the tenant database it is given, so an order stays in the tenant whose connection fetched it.

Two kinds of observation:

| Observation | Entry point | Unknown order | Stored order |
| --- | --- | --- | --- |
| Full package (polling, and the reads webhook events ask for) | `IngestPackageAsync` | Inserted | Every field, items and options compared, then updated through the locked re-read and the status merge |
| Status only (Yemeksepeti's status updates and Trendyol GO's webhook `cancelled`) | `ApplyStatusObservationAsync` | **Not created**; polling imports the full order | Only the status moves, through the same lock, merge, milestones, change version, notification and receipt rule. Items, customer, money and time fields are never touched; the provider status text is stored only when the merge moves the order on |

The status-only path takes a Wasla `OrderStatus` that a provider adapter derives from a verified provider contract. It does not interpret webhook event names. The Trendyol GO webhook applies only a cancellation event's own documented `status`, for an order Wasla has stored: `Cancelled`, and `UnSupplied` only while the connection is inactive (otherwise the package is read). No other Trendyol GO event is mapped.

### Ownership of fetched orders

The documented Trendyol GO package carries `supplierId` and `storeId`. The client reads them as text (`ExternalOrderDto.ProviderSupplierId`, `ProviderStoreId`); any other JSON shape reads as null, so a type change cannot fail the page. In the stored raw payload a value goes back as a number only when it is a valid JSON number; a string such as `"00123"` stays a string. Ingestion refuses an order when:

- its platform differs from the connection's;
- it reports a store and the connection's `StoreId` differs (trimmed and exact, except that two all-digit values compare as numbers: a JSON number `123` matches a store typed in as `00123`);
- it reports a supplier and the connection's `SupplierId` is set and differs. A connection without `SupplierId` polls with its `StoreId` as the supplier id; its supplier is not compared.

A missing optional identifier is not a mismatch. A refused order is not written, counts as skipped, and is logged with the field and the identifiers (no customer data). The window still completes and the checkpoint moves: the order is not this tenant's.

This guards orders fetched with the tenant's own credentials. Which tenant a webhook event belongs to is decided before anything is read ([design](../integrations/provider-webhooks.md#trendyol-go-meal-webhook-for-every-restaurant-was-175)).

`PlatformConnectionService.UpdateAsync` refuses an edit that blanks `StoreId` (`Validation.StoreIdRequired`), like create; the Web edit form already required it.

## Order upsert

Idempotency key: SHA-256 of `Platform:ExternalOrderId` (Base64), stored as `Order.IdempotencyKey`.

Rules:

- Preserve parent `Order` row, `Id`, and `CreatedAt`.
- New orders are inserted with what they still owe (a pending automatic approval, a pending first receipt); then the auto-approve and receipt services run for them (never for an order over one hour old, see [Age limit for automation](#age-limit-for-automation-was-345); see also [New-order automation after a stop](#new-order-automation-after-a-stop-was-178)).
- Real updates replace child `OrderItems` / `OrderItemOptions` via `ExecuteDeleteAsync` then reinsert, update scalars, set `UpdatedAt`, and rewrite `RawPayloadJson`.
- Milestones (`AcceptedAt`, `ReadyAt`, `OnTheWayAt`, `DeliveredAt`, `CancelledAt`) get the sync time, with the source `ObservedBySync`, only from a live window (a current-pass window from the checkpoint, at most `MilestoneObservationLimit` long); recovery leaves them null ([lifecycle.md](lifecycle.md#milestone-times)).
- How an order ended (WAS-200, see [lifecycle.md](lifecycle.md#how-an-order-ended-was-200)): only the write that makes an order `Cancelled` records an origin, and only from a provider status with a documented meaning (Trendyol GO `UnSupplied`, `Cancelled`). Otherwise it stays unknown. That write also stores a documented Trendyol GO Meal `cancelInfo.reasonCode`, from the package or from the webhook payload. A missing or unusable code stores no reason and changes nothing else. An order already `Cancelled` keeps what it has.
- Order times (WAS-125, see [lifecycle.md](lifecycle.md#order-times-was-125)): `ReceivedAt` is set on insert only. The provider's creation and modification times are stored only when plausible; a payload without them keeps the stored values, and a changed modification time alone is an update.
- Insert and update write each item's and option's zero-based position in the provider's list as `Sequence` (WAS-44). The mappers keep the provider's order: Trendyol GO `lines`, Yemeksepeti `basket`; neither payload has an explicit position field. Screens and receipts order by it (see [../frontend/design-system.md](../frontend/design-system.md#tables-and-sorting)). The short circuit below compares items, and each item's options, in order. A payload that only reorders the same lines, or one line's options, is therefore an update: the new positions are stored, the order's `ChangeVersion` moves on once and one live notification is sent, like any other visible change. Item ids and payload noise alone are still unchanged. Rows stored before `Sequence` existed are compared in their fallback order (stored time, then Id). On the first poll after the migration, an order the provider still returns is rewritten once if that fallback differs from the provider's order.
- An order whose customer data was removed (WAS-369, [lifecycle.md](lifecycle.md#customer-data-is-removed-30-days-after-the-end-was-369)) never gets it back: the payload is compared and stored without the customer, the raw message and the item notes.
- Provider internal status is **merged** with local progress so stale provider statuses cannot undo operator progress (see `MergeInternalStatusForSync`). The merge starts from the status read inside the update transaction after the order row is locked, so a status an operator action or another Worker committed after sync's first read is kept (WAS-123, see [lifecycle.md](./lifecycle.md#child-replace-on-real-updates)).
- Missing `ExternalOrderId` skips the order (counted as skipped).

### Concurrent first observations

Two callers can both read that a package has no order and both insert it: two Worker passes, or a webhook event's read next to a polling pass.

- The insert has its own transaction, never one the caller opened: it takes the restaurant's next own number ([lifecycle.md](lifecycle.md#waslas-own-order-number-was-358)), then runs `SaveChanges`. The second insert waits for the first one's number lock until that transaction ends, and SQL Server reports the duplicate key only if the first one committed, so a refused insert means the winner's order is committed and readable.
- Only a duplicate key on the order identity indexes (`IX_Orders_IdempotencyKey`, `IX_Orders_Platform_ExternalOrderId`; SQL Server 2601/2627) counts. A clash on `IX_Orders_WaslaOrderNumber` does not: it fails the insert like any other error. The transaction is rolled back, which gives the refused order's number back; the refused graph is detached, and the context is checked to have no open transaction.
- The loser reads the winner's order and applies its observation like a repeated one: unchanged, or through the locked update and the status merge.
- Auto-approve, the provider-accepted receipt and the new order's live notification run only after a successful insert. The winner runs them once and the loser never does. The loser's connection pass succeeds: no failure counter, no `IntegrationError`, no circuit.
- Any other database error still fails the connection, and the checkpoint does not move.

Before WAS-18 the loser's insert failed that connection's pass and counted towards its circuit (five failures pause polling for five minutes).

A process that stops after the insert commits and before the side effects run leaves them stored on the order; the next pass runs them ([New-order automation after a stop](#new-order-automation-after-a-stop-was-178)).

### New-order automation after a stop (WAS-178)

What a new order still owes is written with it in the insert's own transaction, so a Worker that stops after the commit (a crash, a deploy, `systemctl stop`) loses none of it. Three `Orders` columns hold it:

| Column | Meaning | Written | Cleared |
| --- | --- | --- | --- |
| `AutoApproveState` (`tinyint`, null) | `Due` (1), `Calling` (2) or `Unconfirmed` (3); null when no automatic approval is pending | `Due` with the insert, for a Live tenant with Auto Approve on and a New order within the [age limit](#age-limit-for-automation-was-345); `Calling` right before the provider call; `Unconfirmed` when the call's result is unknown | By every write that moves the order out of New (sync merge, `CommitTransitionAsync`); a `Due` one also when the settings no longer allow it, a check refuses the call before it is made, the recovery finds the order past the age limit, or the operator's Approve or Reject is about to call the provider |
| `AutoApproveCallStartedAt` (`datetime2`, null) | When the provider accept call started | With `Calling` | With the state |
| `FirstReceiptDue` (`bit`, default 0) | The first automatic receipt is owed once the order is accepted | With the insert (Live tenant, automatic receipts on, the order within the age limit, and accepted already or `Due`), in the sync transaction that accepts the order, unless that acceptance is late, or with Wasla's own acceptance, the operator's or the automatic one, when automatic receipts are on (WAS-401) | In the transaction that creates the first receipt or finds one; when the settings no longer allow it; when the acceptance is late; when the order ends or moves past preparation first |

- **Decided at arrival.** The settings are read right before the insert. An order that arrives while an automation is off owes nothing, so turning it on never replays it. Before acting, the services read the settings again and end a pending item the settings no longer allow; they never decide anew to act. The automatic approval also asks the business's package (WAS-430): with Starter the pending approval ends without a provider call and the order waits for a person, whatever the saved setting says ([../architecture/billing.md](../architecture/billing.md#current-behavior)).
- **One path for the normal flow and the recovery.** Right after the insert or the acceptance, ingestion calls `OrderAutoApproveService` and `OrderReceiptCreationService` as before. After each tenant sync pass that ran its connections (the tenant on Orders, a connection due), `OrderIngestion.RecoverPendingAutomationAsync` reads up to 50 orders with a `Due` or `Calling` approval and up to 50 accepted or ended orders with a pending receipt, through two filtered indexes, and calls the same services. It runs after the connection passes, so a provider status fetched in the pass has already settled what it can. A pass that reads no connection (none is active, or none is due) recovers only the orders of the restaurant's own channel (WAS-413), which wait for no provider status; platform orders wait for a pass that reads their connection, as before.
- **The provider accept is never repeated.** `OrderActionService.TryAutoApproveAsync` takes the order's claim ([lifecycle.md](lifecycle.md#concurrent-actions-was-104)), checks that the order is still New and `Due`, the connection, the client and the order's store ([WAS-241](lifecycle.md#the-store-an-order-was-imported-under-was-241)), and commits `Calling` on its own before the call. A stop before that commit leaves `Due`, which is safe to run again; a stop after it leaves `Calling`, which is never called again. A recovery that finds `Calling` while the claim is held leaves it alone: the call is still running. With the claim free, the process that started the call has ended, and the order becomes `Unconfirmed` without a call.
- **The call's result.** Success commits New → Preparing and clears the state in one statement. A failure raised before any request was sent (`NotSupportedException`, `ArgumentException`, `InvalidOperationException`, for example the unsupported Yemeksepeti accept or missing configuration) ends the approval; the order stays New, as before. Everything else is unknown and makes the order `Unconfirmed`: a timeout, a network failure and every HTTP response, because no provider contract in this repository states that a refused accept was not applied. Once the call has started, neither the request nor a host stop cancels it or its write.
- **Unconfirmed.** Wasla sends nothing more for the order. The recovery does not read it, and the operator's Approve and Reject are refused with `Orders.AutoApproveUnconfirmed` before any provider call. Marking it raises `ChangeVersion` and publishes `OrderChanged`, so the Live Screen card, the order detail and the Orders table show a note to check the order on the platform's panel instead of Approve and Reject. Only a provider status observed by sync settles it: an acceptance (Trendyol GO `Picking`) moves the order to Preparing and owes the first automatic receipt under the usual receipt settings; a cancellation ends it. Neither sends another accept. A provider status that still shows the order as new proves nothing (a request that timed out may still be applied), so it changes nothing.
- **The operator decides first.** An operator's Approve or Reject on an order whose approval is still `Due` (for example while the Worker is stopped) ends that approval once the action has passed its checks, under the order's claim and before its provider call, whatever the call's outcome. A failed accept or reject (a timeout, an HTTP error) is therefore never followed by an automatic accept. If that write fails, the provider is not called. A failed action leaves `FirstReceiptDue` as it is: the receipt follows a later acceptance. The operator's own new attempt is unchanged.
- **The first automatic receipt.** Every automatic receipt on acceptance goes through `ReceiptPrintJobService.TryCreateAutomaticFirstReceiptJobAsync`: after the operator's Approve, after an automatic approval, on a provider acceptance seen by sync, and in the recovery. It creates the receipt only while the order has no receipt job in any status (Pending, Printing, Printed, Failed or Cancelled) and has not ended (WAS-341), decided in the serializable transaction that inserts it, and the same transaction clears `FirstReceiptDue`. The recovery creates it only while the order is in preparation; an order that has moved on gets no late receipt. Manual printing and reprinting are unchanged.
- **Receipts created at the same moment (WAS-401).** Two receipts, of one order or of different orders, can lock the same gap in the index of `PrintJobs`, more likely while a restaurant has few of them, and SQL Server then ends one transaction as a deadlock victim. That receipt is tried again from the start, at most five times in all with a short random pause between (`ReceiptPrintJobService.MaxDeadlockAttempts`), and decides anew: it is created, or the order's other receipt is found. Reprints do the same. Any other database error is not tried again and is never taken for a receipt that exists. When the automatic receipt cannot be created, or Web stops between the approval and the receipt, `FirstReceiptDue` keeps it owed and the recovery creates it on a later pass, within the [age limit](#age-limit-for-automation-was-345). Nothing on the screens tells that an automatic receipt is owed but not created yet. A person whose print cannot be stored reads that nothing was queued.
- **A host stop** during the effects right after the insert ends the pass instead of being logged as a failed auto-approve; what the order owes stays on it for the recovery.

**Rollout and rollback.** The tenant migration `AddOrderAutomationState` adds the three columns and the filtered indexes `IX_Orders_AutoApproveState` and `IX_Orders_FirstReceiptDue`. It writes no pending work for existing orders, so nothing stored before it is approved or printed afterwards. A release older than the migration refuses to start once it is applied (the migration gate). Migrating it down drops the columns with every pending approval and receipt, and an `Unconfirmed` order shows Approve and Reject again: check those orders on the provider's panel first.

**Tests.** `OrderAutomationRecoveryTests` (SQLite: a stop after the insert commit and a host stop, Setup, WAS-241, settings turned off, unknown and refused results, an operator's Approve that times out and Reject that fails with HTTP 500 followed by the recovery, a stop between the operator's approval and its receipt with everything that ends that receipt (WAS-401), settlement by the provider's status, the receipt rules, the read models), `OrderAutomationRecoverySqlServerTests` ([../operations/testing.md](../operations/testing.md#sql-server-concurrency-tests)) and `OrderAutoApproveUnconfirmedBrowserTests` (the note on the Live Screen, in the detail and the Orders table, in Arabic, and a card changing as the order changes).

### Age limit for automation (WAS-345)

Wasla approves an order or prints its first receipt without a person only while the order is at most one hour old (`OrderIngestion.AutomationAgeLimit`, owner's decision of 2026-12-25). After a long gap (a Worker outage, or a connection that was inactive) the first passes still import every old order; an older one is stored and shown like any other, with its real order time and no extra note, and the operator decides. Approve, Reject and manual printing work on it as usual. An order exactly one hour old is still automated.

- **How the age is measured.** From the provider's order time (`CreatedAtPlatform`), or from the import time when the provider sent none. A Yemeksepeti order is pushed when the restaurant has to act on it and may have been placed long before, so its age counts from its arrival in Wasla (`ReceivedAt`): a freshly pushed order is always automated, and only one that stayed unfinished past the limit is not.
- **A new order past the limit** owes nothing: no `Due`, no `FirstReceiptDue`, no provider call and no receipt, whatever its status is when it arrives.
- **An acceptance seen by synchronization** on an order past the limit owes no receipt, and ends one the order was stored with, unless it was seen live (a window within `MilestoneObservationLimit`, as for the [milestones](lifecycle.md#milestone-times)). One seen live has just happened, for example on the platform's own panel, so its receipt is created whatever the order's age.
- **The operator's Approve** creates the automatic receipt whatever the order's age, under the usual receipt settings. One left to the recovery counts from the approval.
- **The recovery** ends a `Due` approval past the limit without calling the provider; the order stays New and keeps `FirstReceiptDue` for a later acceptance. It ends a pending receipt when the acceptance (`AcceptedAt`) is over an hour old, or, when that time is unknown, the order is. A `Calling` approval is still resolved to `Unconfirmed`, whatever its age.
- **Why at most one hour.** The recovery runs before backfill, so after a gap longer than the current window (one hour) Wasla does not yet know what happened to an order whose approval was `Due`. A limit no longer than that window means such an approval is always past it. Keep it so when changing either value.

**Tests.** `OrderAutomationAgeTests` (SQLite, a provider answering by time window): a long gap with an order still `Created`, one still `Picking`, one whose approval was `Due` and one accepted during the gap, next to a fresh order that is approved and printed; orders just below, at and just above the limit; a missing provider time; the recovery; an acceptance seen live and not; the operator's Approve and manual print; Yemeksepeti counted from arrival; a pre-order approved and printed at once.

### Unchanged-order short circuit

Source: `OrderIngestion.IsSemanticallyUnchanged`.

Before opening a mutation transaction:

1. Load persisted item snapshots.
2. Semantically compare parent fields and items/options to the inbound external order (including mapped internal status). Optional fields that the order does not state, such as the fulfillment mode, the short code, or the [pre-order, time, door code, VAT, discount and unavailable-item fields](lifecycle.md#pre-orders-requested-time-door-code-vat-discount-and-unavailable-items), are not compared. The [courier's expected arrival](lifecycle.md#the-platform-couriers-expected-arrival-was-357) is a change only from a minute on.
3. If unchanged: return immediately with `Unchanged = true`.

For an unchanged order the sync path does **not**:

- Begin a DB transaction for that order
- Delete/reinsert children
- Call `SaveChanges` for that order
- Change `UpdatedAt`
- Rewrite `RawPayloadJson`

Real changes still use the existing update path above.

This is **not** first-page-only fetch, and **not** always-rewrite-on-every-sync.

### Overlap and repeated results

The checkpoint overlap, the hot window and the history windows that cover the same time, a retried window and an attempt that follows a failure all return packages Wasla has already stored. None of them creates a second order or repeats a side effect:

- The upsert finds the existing row by `IdempotencyKey`. No second `Order` row is inserted, also when two callers insert at the same moment ([Concurrent first observations](#concurrent-first-observations)).
- A repeated result with no change takes the unchanged short circuit: nothing is written.
- An automatic approval is pending only on an order whose insert stored it. The provider-accepted receipt is owed only when a New or inserted order's merged status reaches preparation (`Preparing`; acceptance starts preparation, WAS-185), and is created only while the order has no receipt at all. A repeated result triggers neither, so recovery overlap alone prints no extra receipt.
- The status merge keeps a terminal (`Delivered`, `Cancelled`, `Failed`) or further-progressed status when older provider data arrives. One exception (WAS-319): a cancellation wins over a Yemeksepeti delivery only Wasla recorded ([lifecycle.md](lifecycle.md#sync-status-merge)). This is the same `MergeInternalStatusForSync` rule used for every sync; the client has no status rules of its own. An order the restaurant closed as `Failed` because its package came back undelivered takes a later `Cancelled` or `Delivered` from the platform (WAS-373). When the status of an order with a [courier delivery](lifecycle.md#courier-deliveries-was-373) changes, the delivery follows in the same transaction.

`PlatformStatus` is the raw provider string and is still overwritten by the provider's latest value on a real update, even when the merge keeps the internal status.

## Logging notes

- Verbose per-connection start/complete details are Debug-level in production-oriented paths.
- Provider HTTP failures log status code and timing **without response bodies** (see platform clients).
- Do not log decrypted credentials, connection strings, or tokens.

Safe diagnostics for polling and recovery. These fields may be logged: tenant and connection ids, platform, `StoreId`, window boundaries, checkpoint, page and order counts, elapsed time, external order ids (at most ten per window, Debug), and the exception type. Credentials, the `Authorization` header, the executor e-mail, customer names, phones and addresses, and provider payloads or response bodies are never logged.

| Level | Message | Fields |
|-------|---------|--------|
| Information | `Order history is behind; fetching the current window first` (each current pass while a gap remains) | `TenantId`, `ConnectionId`, `Platform`, `CheckpointUtc`, `CurrentWindowStartUtc`, `CurrentWindowEndUtc` |
| Information | `Order history recovered` (a backfill turn closed the gap) | `TenantId`, `ConnectionId`, `Platform`, `CheckpointUtc` |
| Information | `New order is too old for automation: no automatic approval or receipt` (only when it would have owed one) | `TenantId`, `OrderId`, `ExternalOrderId`, `Platform`, `Status`, `CreatedAtPlatformUtc` |
| Information | `Order was accepted on the platform during a gap and is too old for an automatic receipt` | `TenantId`, `OrderId`, `Platform`, `CreatedAtPlatformUtc` |
| Information | `Pending automatic approval dropped: the order is too old for automation and stays New`, `Pending automatic receipt dropped: the acceptance is too old for automation` (recovery) | `TenantId`, `OrderId`, `Platform` |
| Warning | `Provider throttled the request; retrying the same page` (client, HTTP 429) | `StatusCode`, `Page`, `Attempt`, `RetryDelayMs`, `RetryDelaySource` |
| Error | `Platform connection sync failed` | Adds `Pass` (`Current` or `Backfill`), `WindowStartUtc`, `WindowEndUtc` (the failing window; empty when the failure was outside a window) and `CheckpointUtc` (the next run starts five minutes before it) |
| Warning | `Provider pagination failed` (client) | `Reason`, `PagesFetched`, `OrdersFetched`, `ReportedTotalPages` |
| Warning | `Unknown Trendyol status '{ExternalStatus}', defaulting to New`, written twice for each such package: by the Trendyol GO client (category `TrendyolGoFoodPlatformClient`) and by ingestion (`DefaultOrderStatusMapper`). Both decide "unknown" from the same list, `TrendyolGoPackageStatus`. Before WAS-232 the client's warning was also written under `DefaultOrderStatusMapper`. The Worker and Api log line (`WaslaLogOutput`) does not show the category, so the console, journal and file output is unchanged; no `Wasla.*` minimum level override exists. | `ExternalStatus` (trimmed) |
| Warning | `Provider order refused: its {Field} does not match the connection it was fetched for` | `Field` (`platform`, `store` or `supplier`), `TenantId`, `ConnectionId`, `Platform`, connection and provider `StoreId` / `SupplierId`, `ExternalOrderId` |
| Information | `Order was stored by a concurrent sync; this observation is applied to it` | `TenantId`, `OrderId`, `ExternalOrderId`, `Platform` |
| Debug | `Provider returned {OrderCount} orders` and `Provider fetch completed` | Window boundaries, pages, counts, elapsed time |

See also [../operations/observability.md](../operations/observability.md#order-sync-recovery-diagnostics).

## Known gaps

- The Trendyol GO webhook is off and not registered in production yet; polling is the ingestion path for every connection (see [Webhooks and polling](#webhooks-and-polling)).
- An automatic accept whose result is unknown waits for a provider status (WAS-178). No provider client reads one order's status, so an order the provider no longer returns in the current window stays `Unconfirmed` in Wasla until the operator handles it on the provider's panel and a later status reaches Wasla; Wasla offers no way to settle it by hand.
- The operator's Approve and Reject do not record their provider call before making it: a process that stops between that call and its local write still leaves the order New without a trace (WAS-104).
- Trendyol GO's maximum date range, retention, bound inclusivity, sort order and the scope of its 50-requests-per-10-seconds limit are undocumented and not yet verified against the Stage API. The scope needs written confirmation from Trendyol GO.
- The request limiter and the cycle scheduling are per Worker process. Running several Worker instances needs a distributed request limiter and tenant leases; neither exists. For 300+ tenants, webhooks (not polling) must carry real-time orders.
- A historical window that always fails (for example more than 1,000 packages in one hour, beyond the page cap) is retried every cycle and stops recovery for that connection until it is handled. The Error log names the window.
- No OpenTelemetry exporter or metrics for sync throughput (see [../operations/observability.md](../operations/observability.md)).

## Related docs

- [../integrations/food-platforms.md](../integrations/food-platforms.md)
- [../operations/observability.md](../operations/observability.md)
- [../operations/local-development.md](../operations/local-development.md)
