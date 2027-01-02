# Platform branch and menu management: decision record (WAS-261)

## Purpose and scope

This record fixes how Wasla Orders lets a restaurant manage its branch and menu on a food platform. It is the decision record for M1 (WAS-260), which covers Trendyol GO only. WAS-262 to WAS-277 implement and verify it.

It owns:

- The M1 scope of the branch lane and the menu lane.
- The roles and the tenant check.
- Desired versus observed state.
- The command lifecycle and the rule for every write.
- The Unknown resolution window and the branch observation interval.
- The connection lock.
- The rules that keep this work apart from order intake.

It does not own:

- Provider configuration, HTTP clients and API routing: [food-platforms.md](food-platforms.md).
- Order polling, its request limiter and its circuit breaker: [../orders/synchronization.md](../orders/synchronization.md).
- The role matrix: [../product/roles-and-permissions.md](../product/roles-and-permissions.md). C6 (WAS-268) updates it.

**Status.** Only these parts of this record are implemented:
- the C2 provider contracts (WAS-266): `IPlatformStoreClient`, `IPlatformMenuClient`, their result classes, the Trendyol GO mock clients and the store and menu request path, described in [food-platforms.md](food-platforms.md#branch-and-menu-capability-was-266);
- the C3 tables (WAS-267): `PlatformTargetStates` and `PlatformCommands` in TenantDb, with their entities `PlatformTargetState` and `PlatformCommand` ([Desired and observed state](#desired-and-observed-state), [Commands](#commands)), added by the TenantDb migration `AddPlatformTargetStatesAndCommands`. The C4 command path below reads and writes them. On 2026-12-01 the migration is not yet applied to any shared environment;
- the policy and the tenant check ([Roles and tenant check](#roles-and-tenant-check)), by C6 (WAS-268), open to every active Orders tenant whose package includes it (Pro and Enterprise, since WAS-430); [roles-and-permissions.md](../product/roles-and-permissions.md#platform-branch-and-menu-management-was-268) describes them as built;
- the command path of C4 (WAS-269): `IPlatformCommandService` (Application) and `PlatformCommandService` (Infrastructure) follow [Rule for every write](#rule-for-every-write) under the [connection lock](#connection-lock), and `IPlatformCommandTakeover` is the takeover of [Transitions](#transitions) for the Worker to call. Implementation choices this record leaves open are listed in [C4 implementation notes](#c4-implementation-notes-was-269);
- the Trendyol GO branch client (A1, WAS-270): the [branch lookup](#branch-lookup), the status write and working hours read for display, described in [food-platforms.md](food-platforms.md#branch-and-menu-capability-was-266);
- the Trendyol GO menu client (B1, WAS-271): the menu read and the product sale status write, described in [food-platforms.md](food-platforms.md#branch-and-menu-capability-was-266). It is tested against fakes only; B3 (WAS-276) is the Stage proof;
- the `PlatformCommandWorker` of C5 (WAS-272), a hosted service of its own that Wasla.Worker runs and that only reads: attempts 2 to 5 of the [Unknown resolution window](#unknown-resolution-window) under a claim on `LockedUntil`, the C4 takeover, and the [branch observation](#branch-observation). `IPlatformTargetObservationRecorder` (Application) records an observation and [drift](#changes-made-outside-wasla) on a target row, for the Worker, the branch card and the menu screen. Its choices are in [C5 implementation notes](#c5-implementation-notes-was-272). It is tested against fakes only;
- the Web branch card of A2 (WAS-273): the entry page `/platform-management` with its sidebar link, the branch status card with manual open and close through `IPlatformCommandService`, and the shared Web command pieces the menu screen uses. Choices this record leaves open are listed in [A2 implementation notes](#a2-implementation-notes-was-273). It is tested against fakes and in a headless browser only; A3 (WAS-275) is the Stage proof;
- the menu screen (B2, WAS-274): the live menu by section with search, each product's sale status as the provider reports it, Put on sale and Take off sale through the C4 command path, the 0 TL warning and the short menu read cache. See [Menu screen (B2, WAS-274)](#menu-screen-b2-was-274). It is tested against fakes only;
- the first slice of M2's product price (WAS-295): one product's selling price on the connection's own Trendyol GO branch, through `IPlatformProductPriceCommandService` and the Worker's verification, with no screen yet. See [Product price (WAS-295)](#product-price-was-295). It is tested against fakes, loopback and SQL Server LocalDB only;
- the Yemeksepeti branch lane (WAS-334): the restaurant's availability read, a close with a reason and a duration, and a reopen, on the same command path, lock, Worker and branch card. See [Yemeksepeti branch lane (WAS-334)](#yemeksepeti-branch-lane-was-334). It is tested against fakes, loopback and the mock only; nothing has been sent to Delivery Hero.

Code references describe `dev` at `395762f7` (2026-11-30) and name existing behaviour that M1 reuses or must stay away from. Provider facts come from the Trendyol GO documentation as read on 2026-11-29 (sources in WAS-260). On 2026-11-30, E1 (WAS-262) verified the branch read and the menu read on the Stage API with one read-only request each. On 2026-12-06 and 2026-12-07, A3 (WAS-275), B3 (WAS-276) and the WAS-280 runs exercised the branch status and product status writes on the Stage seller ([Stage results](#stage-results-a3-b3-was-280)). No write has been verified in production. See [Open evidence](#open-evidence).

**Owner decisions of 2026-11-29** applied here:

- Trendyol GO is the first provider. The branch and menu lanes run in parallel.
- Owner and Manager may use the feature.
- After a timeout the provider state is read back. An unconfirmed result stays `Unknown`. M1 never resends a write automatically.
- Stage acceptance does not depend on a production deploy.
- Research on a timed pause and on writing working hours does not block M1.

## M1 scope

Two lanes share one core: the command model, the lock, the limiter rules and the Worker.

| Lane | Reads | Writes |
|---|---|---|
| Branch | Branch status, and the weekly working hours shown read-only | Open or close the branch manually |
| Menu | The current menu: sections, products, ingredients and modifier groups with their status | Set one product's sale status to `ACTIVE` or `PASSIVE` |

Trendyol GO calls (documentation, 2026-11-29):

| Use | Call | Notes |
|---|---|---|
| Branch read | `GET /integrator/store/meal/suppliers/{supplierId}/stores?page&size` | Paged, `size` at most 50. Returns `workingStatus` and `workingHours` for each store. No single-store GET is documented, so Wasla looks the branch up by the connection's `StoreId` ([Branch lookup](#branch-lookup)) |
| Branch write | `PUT /integrator/store/meal/suppliers/{supplierId}/stores/{storeId}/status` | Status `OPEN` or `CLOSED`. No duration, "until" or reason field |
| Menu read | `GET /integrator/product/meal/suppliers/{supplierId}/stores/{storeId}/products` | No paging documented. Carries `status` on products, sections and ingredients |
| Product write | `PUT /integrator/product/meal/suppliers/{supplierId}/stores/{storeId}/products/{productId}/status` | `ACTIVE` or `PASSIVE`. A concurrent change on the same branch returns 409 on the Turkish page and 400 on the English page |

- **Product ids** come from the menu read (`products[].id`). M1 needs no order data, so `OrderItem`, `IFoodPlatformClient`, the order DTOs and the stored order payload stay unchanged. WAS-260 records why WAS-237 is not needed.
- **No catalog copy.** The menu is read live. A product gets a stored state row only once Wasla changes it.
- **Same routing as orders.** Branch and menu requests use the Trendyol GO named client, its headers and `ITrendyolGoApiRouter`, asked before every request ([food-platforms.md](food-platforms.md#what-provider-code-depends-on)). The webhook pilot's connection therefore talks to the Stage API for branch and menu calls too. A call that bypassed the router would send that connection to the deployment's API.
- **Layers.** Web calls an Application interface that Infrastructure implements (C4, WAS-269). Web never calls a provider client or EF. The provider contracts live in `Wasla.Integrations` (C2, WAS-266).

### Branch lookup

The store list is paged, so finding the connection's branch can take more than one request.

- **Order.** Wasla reads the list with `size=50` from the first page onwards and stops at the page that contains the connection's `StoreId`, or at the last page.
- **Paging format (E1).** E1 (WAS-262) read `page=0&size=50` on Stage: the answer has `restaurants`, `totalPages` and `totalElements`, and no `page`, `size` or `last` field. The branch client (WAS-270) therefore starts at `page=0` and stops at `totalPages`. The Stage supplier has one store on one page, so that `page=0` is the first page is consistent but not proven, and paging beyond one page is unverified (A3).
- **Cap.** A lookup reads at most 20 pages (1,000 stores), the cap package polling uses.
- **Not found.** A lookup that ends without the `StoreId`, because the list ended or the cap was reached, is a failed read with outcome `StoreNotFound`. It never counts as the branch being open or closed, and it is logged as a warning.
- **Limiter.** Every page request takes a permit from the store family limiter.
- **Counting.** However many pages it reads, a lookup is one verification attempt ([Unknown resolution window](#unknown-resolution-window)) or one observation ([Branch observation](#branch-observation)).

## Roles and tenant check

- **Policy.** A new policy, `CanManagePlatformStoreAndMenu`, in `WaslaTenantPolicies` admits Owner and Manager. It covers the branch and menu screens and every branch or product write. Kitchen, Cashier and Viewer are refused.
  - `ManagePlatformConnections` is not reused. It is Owner-only, means connection and credential management, and no controller uses it.
  - Connection and credential management keeps `CanManageTenantSettings`.
- **The package decides.** An active tenant assigned to Wasla Orders may use branch and menu management when its package includes it: Pro and Enterprise, not Starter (owner decision 2027-01-02, WAS-430, [billing.md](../architecture/billing.md#plans-and-packaging)). It replaced the decision of 2026-12-23 that opened the store status screen to every restaurant. A restaurant with Starter closes its store in the platform's own panel, and the page says so.
  - It replaced the rollout gate of WAS-268, a configuration switch with an allowlist of tenant ids. There is no switch left: the package is the only thing that narrows it.
  - The configuration section `Wasla:PlatformManagement` keeps only `MenuRefreshInterval` ([Menu screen](#menu-screen-b2-was-274), "Short cache").
- **Server-side checks.** Every entry point and every Worker round checks:
  - that the tenant is active and assigned to Orders (`IPlatformManagementGate.CheckTenantAsync` over `ITenantProductReader`, read from CentralDb on every call, AGENTS.md 5.5);
  - for using it (every Web entry, `PlatformCommandService`, `PlatformBranchQuery`), that the tenant's package includes it (`CheckUseAsync`, which asks `IPackageGate` after the assignment). The Worker's rounds and the reading of a menu for the [own order page](../orders/own-channel.md) do not ask it: a command sent before a change to Starter is still followed to its end;
  - that the connection belongs to the tenant and is active;
  - that the platform supports the capability.

  Hidden buttons do not replace these checks.
- **Web only.** M1 has no Api endpoint. A later Api endpoint uses the same Application service and policy.
- **Tenant boundary.** A connection or product of another tenant gets the same answer as "not found". Wasla never takes a supplier or store id from a request; it uses the tenant's own connection. A product id from a request is sent only under that connection.

## Desired and observed state

`PlatformTargetState` (C3, WAS-267) holds one row per connection and target. A target is the branch or one product that Wasla has changed.

| Part | Fields | Meaning |
|---|---|---|
| Desired | `DesiredStatus`, `DesiredVersion`, `DesiredByUserId`, `DesiredAt` | What a user last asked for. **Never shown as the provider's state** |
| Observed | `ObservedStatus`, `ObservedAt` | Only a value read from the provider |
| Reconciliation | `InSync`, `Pending`, `Unknown`, `Failed`, `Drifted` | How desired and observed compare |

- The screen leads with the observed state and the time it was read. The desired state appears only as the user's request, next to its command status.
- A result that was not read back from the provider is never shown as success.
- An observed value Wasla does not recognize, such as a `workingStatus` other than open or closed, is shown as unknown and logged. It is never mapped to open or closed.

## Commands

`PlatformCommand` (C3, WAS-267) records one requested change and is its audit trail: who asked, when, for what, what the provider answered and what was read back. It keeps `StoreId` and `SupplierId` snapshots and a unique `IdempotencyKey`. It has no fields for resending.

### Statuses

| Status | Meaning |
|---|---|
| `Pending` | Recorded under the connection lock. Nothing sent yet |
| `Sending` | Committed right before the single write request. From here the write may have reached the provider |
| `Verified` | A provider read showed the target status |
| `Unknown` | The write may have been applied, but no read confirmed it. While a verification read is still due the screens show "Doğrulama bekleniyor" (awaiting verification, WAS-280); after that "Sonuç belirsiz" (result uncertain), with the last observed state |
| `Failed` | The provider did not apply the change. The outcome says why: `Throttled`, `Conflict`, `NotSupported`, `Rejected` or `AuthFailed` |
| `Superseded` | A newer command for the same target replaced it. Its reading stops |
| `Cancelled` | Ended without a provider result: never sent, or its store changed |

`Verified`, `Failed`, `Superseded` and `Cancelled` are final. `Unknown` becomes final when its [window](#unknown-resolution-window) ends. Outcomes are stored as dotted keys, never as provider text.

### Transitions

| From | To | When |
|---|---|---|
| — | `Pending` | The request passed every check under the lock. `DesiredVersion` is incremented in the same transaction |
| `Pending` | `Sending` | Right before the write, once the version and the store snapshot are confirmed |
| `Pending` | `Cancelled` | The store snapshot no longer matches the connection, or the request stopped before sending. Nothing was sent |
| `Sending` | `Verified` | After a 2xx, a timeout, a dropped connection, a 5xx or a 409, the read-back shows the target |
| `Sending` | `Unknown` | After a 2xx, a timeout, a dropped connection or a 5xx, the read-back does not show the target or cannot be read. After a 409, the read-back cannot be read. Also a request that stopped while `Sending`: its write may have left |
| `Sending` | `Failed` | 429 (`Throttled`); 401 or 403 (`AuthFailed`); plain-text 404 (`NotSupported`); 400 or any other 4xx (`Rejected`); 409 with a different state read back (`Conflict`) |
| `Pending`, `Unknown` | `Superseded` | The operator sends a new command for the same target |
| `Unknown` | `Verified` | A read inside the window shows the target |
| `Unknown` | `Cancelled` | The connection's `StoreId` or `SupplierId` changed, or the connection was removed. Nothing is read from or sent to the old store |

**Taking over a stopped request.** A command still `Pending` or `Sending` more than 2 minutes after it was created may belong to a request that stopped. The age is only a trigger, not proof: a request can run longer than usual, for example on a paged [branch lookup](#branch-lookup). The Worker takes such a command over only this way:

1. **Try the lock without waiting.** It tries to take the same [connection lock](#connection-lock) that requests use, with `LockTimeout = 0`. It never waits for the lock.
2. **Lock not taken: no change.** A request may still be working on that connection. The Worker does not touch the command and looks at it again in a later round.
3. **Lock taken: check again under the lock.** The Worker reads the command again and checks both its status and its age.
   - If it is still `Pending` or `Sending` and still more than 2 minutes old, the Worker makes the transition. `Pending` becomes `Cancelled`. `Sending` becomes `Unknown`, and its window starts at that moment.
   - Otherwise it changes nothing.
4. **Release.** The Worker releases the lock at once. It makes no provider call while holding it.

A free lock proves the request has ended: a request records its result before it releases the lock, and the lock is session-owned, so a stopped process cannot leave it held.

No transition sends a second write. Automatic resending is not part of M1; it needs new provider evidence and a new owner decision.

## Rule for every write

The sequence for one branch or product request (C4, WAS-269):

1. **Checks** before anything is written: policy and antiforgery, the Orders assignment, the connection (this tenant's, active) and the platform capability.
2. **Idempotency.** If a command with the request's `IdempotencyKey` exists, return it and stop.
3. **Lock.** Take the [connection lock](#connection-lock). If another request holds it, refuse at once. Nothing is recorded or queued.
4. **Already there?** If the stored observed state already equals the target, read the provider once.
   - If the read shows the target, update the observed state, answer "already open", "already closed", "already active" or "already passive", and create no command.
   - Otherwise, or if the read fails, continue.

   A stored observation alone never skips a write, because it can be minutes old.
5. **Record** in one short transaction:
   - increment `DesiredVersion`;
   - insert the `Pending` command;
   - supersede older `Pending` or `Unknown` commands for the same target.
6. **Send.**
   - Confirm the store snapshot and set `Sending`.
   - Send exactly **one** write with `CancellationToken.None`, so an aborted request does not stop it.
   - The client's `Platform:TrendyolGo:RequestTimeout` bounds the call. It is 15 seconds in every committed appsettings file.
7. **Read back** where the table says so. This read is verification attempt 1 of the [window](#unknown-resolution-window). Record the result, then release the lock.

| Write result | Read-back | Command |
|---|---|---|
| 2xx, timeout, dropped connection, 5xx | Shows the target | `Verified` |
| 2xx, timeout, dropped connection, 5xx | Does not show the target, or fails | `Unknown`; the window starts |
| 409 | Shows the target | `Verified` |
| 409 | Shows another state | `Failed (Conflict)` |
| 409 | Fails | `Unknown`; the window starts |
| 429 | None | `Failed (Throttled)` |
| 401, 403 | None | `Failed (AuthFailed)` |
| Plain-text 404 (branches moved by the Uber Eats migration) | None | `Failed (NotSupported)`. The body is never parsed as JSON |
| 400 or any other 4xx | None | `Failed (Rejected)` |

- Failures are written as `IntegrationError` rows with dotted keys only, never provider text or bodies.
- Do not copy the order-action handling that reports every provider exception as a plain failure (`OrderActionService.cs:161-165`). After a timeout the provider may have applied the change.
- **Step order.** The lock comes before the record, so a refused request leaves no desired version and no command behind.

## Unknown resolution window

A command gets **five verification attempts**, no more.

| Attempt | When | By |
|---|---|---|
| 1 | Right after the write result, inside the request | The request (step 7) |
| 2 | 15 seconds after the command became `Unknown` | `PlatformCommandWorker` |
| 3 | 45 seconds after | `PlatformCommandWorker` |
| 4 | 2 minutes after | `PlatformCommandWorker` |
| 5 | 5 minutes after | `PlatformCommandWorker` |

- **What an attempt is.** One read of the target's state at the provider. For a product it is one menu request. For a branch it is one [branch lookup](#branch-lookup), which may read several store-list pages. Either way it counts as one attempt.
- **Not an attempt.** The check read of step 4 happens before the write and is not one of the five.
- **Timing.** A Worker attempt runs no earlier than its time and normally within a few seconds of it.
- **A failed attempt** counts as one of the five and is not repeated. Failures include a timeout, a 5xx, a 429 and a `StoreNotFound` lookup.
- **The window ends:**
  - after attempt 5, whatever it returned;
  - early, when the command becomes `Verified`, `Superseded` or `Cancelled`;
  - early, when an attempt returns 401, 403 or a plain-text 404. No later attempt can succeed then.
- **During the window** the screens show "Doğrulama bekleniyor" and keep the target's actions disabled while they follow the command ([Following a command under way](#following-a-command-under-way-was-280)).
- **After the window** the command stays `Unknown` and reading stops. The screen shows "Sonuç belirsiz" with the last observed state and its time, and asks the operator to check the platform's seller panel or to press again. A later observation updates the observed state but never turns this command into `Verified`.
- **What `Verified` means.** The provider showed the target status within the window. It does not prove that this command caused it: another change could have produced the same state. The command keeps the time of the read that verified it.

Why these values:

1. **Attempt 2 at 15 seconds.** This equals the client's request timeout. A write that Wasla abandoned at its timeout may still complete at the provider, so it gets one more timeout's worth of time before the next attempt. An earlier attempt would mostly see the old state again.
2. **Growing gaps (15 s, 30 s, 75 s, 3 min).** The provider's delay between a write and a read that shows it is not documented (E4). On Stage it was within 10 seconds ([Stage results](#stage-results-a3-b3-was-280)). Early attempts catch a short delay; later attempts catch a slower one; the cost stays fixed.
3. **Five minutes in total.**
   - An operator who closes a branch under load needs a definite answer within minutes. After five minutes the useful action is to check the panel or press again, not to keep waiting.
   - The longer the window, the more likely a matching read comes from someone else's change in the seller panel rather than from this command.
   - Five minutes is also the [branch observation](#branch-observation) interval, so regular observation continues where the window ends.
4. **Cost.** A command makes at most five verification attempts. A product attempt is one menu request. A branch attempt is usually one store-list page, and more only for a supplier with more than 50 stores. Each uses its own limiter family. Expected use is a few commands an hour per branch.

These values are fixed in code for M1, not configuration. Change them through this record when Stage tests (E1, A3, B3) or Trendyol GO's answers (E4) show a different delay. The Stage runs so far gave no reason to: attempt 2 verified each of the eight commands of the two WAS-280 runs.

## Connection lock

- **One lock per platform connection**, shared by branch and product commands. It is a SQL Server application lock in the tenant database: `sp_getapplock`, session-owned, `LockTimeout = 0`, resource `Wasla.PlatformCommand.{connectionId}`. This is the `OrderActionLock` pattern (`src/Wasla.Infrastructure/Services/OrderActionLock.cs`). Application locks are per database, so per tenant.
- **Why shared.** Trendyol GO answers 409 to concurrent changes on one branch, so a branch change and a product change on the same connection would race at the provider.
- **Held** from before the version and store checks until the result of verification attempt 1 is written. That covers at most three provider operations: the check read of step 4, the write and attempt 1. Each request is bounded by the 15-second timeout, so the hold is about 45 seconds when each branch lookup fits on one page, and longer for a supplier with more than 50 stores. No transaction or row lock stays open during provider calls.
- **A held lock refuses the request at once** with "another operation is running on this branch", localized. Nothing is queued and nothing is recorded. The operator decides whether to try again.
- **Separate from order actions.** Order actions use their own per-order lock (`Wasla.OrderAction.{orderId}`). Branch and menu commands never block order actions, and order actions never block them.
- **Worker reads take no lock.** They never write. A read that overlaps a write can only fail to verify yet. The Worker takes the lock only for the takeover check in [Transitions](#transitions), and then does database work only.
- **SQLite** (single-process unit tests) makes the lock a no-op, so SQLite tests prove nothing about it. The concurrency test runs on SQL Server LocalDB (WAS-269).
- **Code.** `PlatformCommandLock` (`src/Wasla.Infrastructure/PlatformManagement/`) names the resource. It and `OrderActionLock` share one implementation, `TenantApplicationLock`.

### C4 implementation notes (WAS-269)

Choices C4 made where the sections above leave room. Code: `src/Wasla.Infrastructure/PlatformManagement/PlatformCommandService.cs` and `PlatformCommandTakeover.cs`.

- **Idempotency key.** The caller's key for one press is stored as a SHA-256 hash together with the user, the connection, the target and the requested status. The same press finds its command; the same key used for another target records a new one. A request refused as busy first looks for its own key, so a double submit gets the first press's command, never "busy".
- **Already there?** Only a target row of the current store that is `InSync` and whose observed state is the target gets the check read. Any other reconciliation goes straight to the write.
- **Superseding.** A new command supersedes the target's `Pending` commands and its `Unknown` commands whose window is still open (`NextReadAt` set). An `Unknown` command whose window ended is final and keeps its status.
- **Earlier store.** A target row written under an earlier store loses its observed state when a new command for the target is recorded.
- **Before sending** the command is also `Cancelled` when the connection was deactivated (outcome `PlatformCommand.ConnectionInactive`).
- **A write that throws.** An exception the client raises before sending (argument, invalid operation, not supported) makes the command `Cancelled` with outcome `PlatformCommand.NotSent`. Any other exception is read back like a timeout.
- **409 read-back** that returns no status, an unrecognized status or no such product leaves the command `Unknown`, not `Failed (Conflict)`.
- **After the write** a changed store or a removed connection makes the command `Cancelled` without the read-back.
- **Window timing** (`PlatformCommandWindow`). Attempts are due 0 s, 15 s, 45 s, 2 min and 5 min after `UnknownAt`. The request's read-back is attempt 1, so its next read is due at 15 s. A command the takeover makes `Unknown` has made no attempt, so its first read is due at once.
- **Reconciliation** follows the command only while it is the target's latest request: `Verified` gives `InSync`, `Unknown` gives `Unknown`, `Failed` and `Cancelled` give `Failed`.
- **IntegrationError** rows are written for `Failed`, `Unknown` and `NotSent`. `ErrorType` is the outcome key; `ErrorMessage` is a dotted detail key built from the library's classification, such as `PlatformCommand.Write.Unknown.Timeout`.
- **Product ids** are not checked against a stored catalog, because there is none ([M1 scope](#m1-scope)). A product id is sent only under the tenant's own connection, so another tenant's product id gets the answer of an unknown product, `Failed (Rejected)`.

### C5 implementation notes (WAS-272)

Choices C5 made where the sections above leave room. Code: `PlatformCommandWorker.cs`, `PlatformCommandRound.cs`, `PlatformCommandVerifier.cs` and `PlatformTargetObservationRecorder.cs` in `src/Wasla.Infrastructure/PlatformManagement/`.

- **Where it runs.** The hosted service lives in Infrastructure, like `GuidedDemoScheduler`, and only Wasla.Worker registers it (`AddPlatformCommandWorker`). The unit tests run it there; a test reference to the Worker host would put its `appsettings.json` beside Web's in the test output.
- **Rounds.** One every 5 seconds. Each round reads its tenant list from CentralDb: every active Orders tenant (`IPlatformManagementGate.ListTenantsAsync`). With none the round is empty and the worker keeps running, so a new tenant is visited without a restart. Each round asks `CheckTenantAsync` for every listed tenant before it opens the tenant's database, and runs up to four tenants at a time. A failed list read fails the round, which is logged; the next round runs as scheduled. No tenant setting is read.
- **Code shared with C4.** The read of a target (`PlatformTargetReader`) and the way a result reaches the target row (`PlatformCommandTargets`) moved out of `PlatformCommandService`, which uses them as before. Its tests are unchanged.
- **Claim.** A due `Unknown` command is claimed for 2 minutes with one conditional update of `LockedUntil`. A round leaves a command alone while its claim runs and takes it up once the claim expired. An attempt is recorded only while the claim and the attempt count are still as the Worker read them, so a read that outlasted its claim cannot record a second result. Host shutdown during a read records nothing and leaves the claim to expire.
- **Takeover.** Up to 20 candidates per tenant and round go to `IPlatformCommandTakeover`. A command it makes `Unknown` is read in the same round.
- **An attempt without a read.** An inactive connection, or a platform that no longer has a client for the target, is not read. The attempt counts as failed, so the window keeps its times. A connection whose store or supplier changed, or that was removed, makes the command `Cancelled` (`PlatformCommand.StoreChanged`, `PlatformCommand.ConnectionRemoved`) and its target `Failed`, without a read.
- **Late attempts.** Attempt times are counted from `UnknownAt`. An attempt that is overdue, because the Worker was stopped or the tenant was not on Orders, runs at the next round, so several overdue attempts of one command run in consecutive rounds.
- **What an attempt records.** A read that returned a status sets `ReadBackStatus` and `ReadBackAt` and, while the command is the target's latest request, the target's observed state. `LastError` keeps the write's detail. The end of a window is logged as a warning.
- **Observation and drift** (`IPlatformTargetObservationRecorder`):
  - Nothing is recorded for a connection that is gone or whose store changed since the read, for a row of an earlier store, or when a newer observation is already stored.
  - A product is recorded only on its existing row. A branch without a row gets one that holds only the observation: no desired state, `InSync`.
  - While a command of the target is open (`Pending`, `Sending`, or `Unknown` inside its window), only the observation is stored.
  - Otherwise no desired state, or an observation equal to it, gives `InSync`. A different observation gives `Drifted` only for a target that was `InSync` or `Drifted`. `Failed`, `Unknown` and `Pending` stay: the latest request was never confirmed, so a different state is not a change made outside Wasla. `Unrecognized` compares like any other value.
  - The Information log is written when drift starts or its observed status changes. The same drift seen again is logged at Debug.
  - The recorder takes no lock. Each write holds only while the row's desired version, its reconciliation and an older or no observation are as it read them, so a command recorded meanwhile keeps its reconciliation.
- **Branch observation** is scheduled in each Worker process: at a tenant's first round, then every 5 minutes. It has no claim, so two Worker processes would each observe a branch every 5 minutes. A failed observation read is logged as a warning and waits for the next interval.
- **Differs from [Protection of order intake](#protection-of-order-intake).** The Worker's failed reads, verification attempts and observations alike, are logged but not written as `IntegrationError` rows; a failing observation would add a row every 5 minutes. A command still gets the row C4 writes when it becomes `Unknown`. Open for the owner.

## Changes made outside Wasla

- **Drift** is a provider state that differs from the last desired state while no command for that target is open. It comes from a change in the seller panel, or from the platform itself, for example a reopening at the start of working hours (not confirmed; E4).
- **Recorded and shown.** Wasla updates `ObservedStatus` and `ObservedAt`, sets `Reconciliation` to `Drifted`, and logs the connection id, target kind, target id and both statuses at Information level. The screen shows the drift.
- **Wasla never re-applies its earlier request.** Re-imposing it could reopen a branch someone closed on purpose. The operator sends a new command if they want one.
- **Products** are not read on a schedule in M1. Product drift is seen when the menu is read (screen open, refresh, a read-back) and is recorded for products that have a state row.

## Branch observation

- `PlatformCommandWorker` (C5, WAS-272), a hosted service of its own, reads the branch status of each active connection of every active Orders tenant every **5 minutes**: one [branch lookup](#branch-lookup) per connection, usually one store-list page. The same service runs the window's verification attempts.
- **Why 5 minutes.** A branch's open or closed state matters at the scale of minutes. The Trendyol GO store family limit, 40 requests per 10 seconds per process and shared by every tenant, allows about 1,200 lookups in 5 minutes, so one lookup per connection every 5 minutes stays within it while a Worker serves fewer connections than that. The Worker's load at a large tenant count has not been measured. The interval matches the end of the Unknown window.
- **Skipped:** inactive tenants, tenants not assigned to Orders, inactive connections, and connections whose platform has no branch client in the running provider mode (Yemeksepeti in Real mode, [Yemeksepeti branch lane](#yemeksepeti-branch-lane-was-334)).
- **The Worker only reads.** No Worker path sends a write.

### Branch status history (WAS-282)

`PlatformTargetStates` keeps only the last observation. `PlatformBranchStatusPeriods` (TenantDb, migration `AddPlatformBranchStatusPeriods`) keeps the history the [open time report](../orders/reporting.md#open-time-was-282) reads: one row per stretch of equal reads, not one per read.

- **Written by** `PlatformTargetObservationRecorder` after every branch observation it records, so by the Worker's reads and by the branch screen's (`PlatformBranchStatusHistory`). A command's own read-back is not added; the next observation shows its result, at most 5 minutes later.
- **A stretch** has the connection, platform, store, status (`Open`, `Closed` or `Unrecognized`), the weekly working hours of the same reads as text (`BranchWorkingHours`), and the time it is known from and until. An equal read makes it longer. Another status, or changed hours, ends it at that read and starts the next.
- **A pause of more than 7.5 minutes** (one and a half intervals) between two reads is a gap: a new stretch starts and the pause belongs to none. One failed or missed read is already such a pause.
- **One current stretch per connection**, enforced by a filtered unique index. Every write holds only while that stretch is as it was read, so several Workers and screens at once leave one unbroken history.
- **No foreign key** to the connection: a removed connection leaves its history, and the platform stands on the row. A connection made again starts its own.
- **A failed history write** is logged as a warning and changes nothing else: the observation and drift stand.
- **No backfill.** The history starts when a release with it runs. Rows are not deleted by age yet; a branch adds a few a day.

## Screens and live updates

- **No new SignalR notification** in M1 (AGENTS.md section 11, [../architecture/realtime.md](../architecture/realtime.md)). The branch and menu screens read the provider when they open and when the operator refreshes; the menu screen at most once per connection and refresh interval ([Menu screen](#menu-screen-b2-was-274)). A command's result returns to the request that sent it.
- **Timer-based checks only while a command is under way** (owner decision, WAS-280). They read Wasla's database, never the provider ([Following a command under way](#following-a-command-under-way-was-280)).
- **Localized text.** User-facing text goes through `SharedResource` in tr-TR, en-US, ar-SA and ru-RU, including "Doğrulama bekleniyor", "Sonuç belirsiz" and the busy message. No enum name, exception or provider text is shown.

### Following a command under way (WAS-280)

On Stage every write took effect 1 to 8 seconds after the request, while the request's read-back runs at 0.2 to 0.65 seconds. Almost every command therefore became `Unknown` at first, and the Worker's read at 15 seconds verified it (A3, B3 and the WAS-280 run). The owner decided how the screens show that time. Code: `PlatformCommandWindow` (Application), `PlatformCommandBadges`, `PlatformCommandFeedback`, `PlatformCommandFollow`, `PlatformBranchCardPresenter`, `PlatformBranchController`, `PlatformMenuController` and the two scripts (Web), and `IPlatformMenuQuery.ReadStoredProductAsync` (`PlatformMenuQuery`).

- **Awaiting verification.** An `Unknown` command awaits verification while its next verification read (`NextReadAt`) is set and not overdue by more than one minute (`PlatformCommandWindow.ScreenWaitGrace`, which covers the Worker's round and one read).
  - Its badge is "Doğrulama bekleniyor" and its message says the request was sent, the platform does not show the change yet, and the screen updates itself.
  - With the Worker running, this lasts until the window ends, about five minutes after `UnknownAt`. Without a Worker it ends about 75 seconds after `UnknownAt`, because the read due at 15 seconds never runs.
  - After that the command reads "Sonuç belirsiz", as before. Only the screens depend on this; the command does not change.
- **Under way.** A command is under way while it awaits verification, or while its request is still being sent (`Pending` or `Sending`, until the Worker may take it over plus the same minute). A request still being sent keeps its "Doğrulanıyor" badge.
- **Disabled actions.** While the target's latest command is under way, every action of that target, the branch or that product, is disabled (`aria-disabled`, described by the message that says why). Other products stay usable. The server does not refuse a new press: a second tab, or a page whose check has not answered yet, can still send one, and it supersedes the first as before.
- **The checks.** While a command is under way the screen asks Wasla again every five seconds (`PlatformCommandFollow.IntervalSeconds`). It waits while the page is hidden, while a press is out and while a confirmation is open.
  - Branch: `GET .../branch/status?command={id}` answers the card's status region from the stored state (`IPlatformBranchQuery.ReadStoredAsync`).
  - Product: `GET .../menu/product-status?productId=...` answers the same JSON as a press, from the product's stored state (`IPlatformMenuQuery.ReadStoredProductAsync`, no cache).
  - Both have the same policy, tenant and connection checks as the screens, answer `no-store`, and send nothing to the platform. The Worker's verification reads keep the stored command and observation current.
  - Every answer says whether to ask again: the region's `data-branch-follow-url` or the JSON's `inProgress`. A page stops after ten minutes whatever the answers say (`PlatformCommandFollow.MaxMinutes`).
  - A check reads the target's latest command first and its state row second, in two statements. Whatever ends a command writes both in one transaction, and that commit can fall between the two reads. In this order such a check answers the command still under way with the new state: the screen shows the new status with "Doğrulama bekleniyor" until its next check, which shows the result. Read the other way round, the check answered the finished command with the state from before it, and the screen stopped following on the old state.
- **When the result is final** the screen updates itself without a reload. `Verified` shows the new status, which is the Worker's read, with the confirmation message. A failed or cancelled command shows its reason, and a command whose time ran out shows "Sonuç belirsiz". The result is announced once, and the checks stop.
- **Reload.** A page opened or reloaded while a command is under way renders it as under way, with the message, the badge and the disabled actions, and follows it again.
- **Back in the tab, or back online.** A hidden tab checks nothing, and an offline one fails its checks, so its following may run out meanwhile. When the tab becomes visible again or the browser is back online, every branch card and product row that still shows a command under way asks Wasla at once, its time limit starts again, and the screen shows the result if there is one. A shorter outage needs nothing: the next check after it succeeds.

### A2 implementation notes (WAS-273)

Choices the branch card made where the sections above leave room. Code: `src/Wasla.Web/Areas/Tenant/Controllers/PlatformManagementController.cs` and `PlatformBranchController.cs`, `src/Wasla.Web/PlatformManagement/`, `src/Wasla.Infrastructure/PlatformManagement/PlatformBranchQuery.cs`, and the script `wwwroot/js/platform-management/platform-branch.js`.

- **Entry point.** `GET /platform-management` lists the tenant's connections, one section each, and calls no provider. The sidebar links to it as "Store status", the screen's heading, and to the menu entry (B2) as "Menu and products", two links without a group heading below Operations; both links are shown to a user the policy admits in a resolved tenant. Drawing them reads no database, and every endpoint makes the full check. Each connection whose branch Wasla reads gets a branch card, with a working hours card and a "Menu and products" panel; the panel's "Open the product menu" link opens the menu screen (B2). Where they sit is in [Figma first slice](#figma-first-slice-trendyol-go). The branch screen names the platform as the menu screen and the reports do: Trendyol GO. A connection that is inactive, or whose platform has no branch client, is listed under "Other platforms" with its notice instead of a card, and keeps its menu link when its menu opens. The link to the Platform Connections page beside that list is shown only to a user that page's policy admits (`CanManageTenantSettings`, Owner).
- **Reads.** `IPlatformBranchQuery` (Application, Infrastructure `PlatformBranchQuery`) checks the tenant, the connection and the capability like the command service, then reads the branch once through the tenant's own connection. The card reads when the page opens, on Refresh and when the page returns from the back/forward cache. The answer is marked `no-store`.
- **The screen read is recorded.** Every successful read of the card goes to `IPlatformTargetObservationRecorder` ([C5 implementation notes](#c5-implementation-notes-was-272)), and the stored state is read after it, so drift shows on the read that found it. The card does not depend on the recording: when it fails, a warning is logged and the card still shows what the platform showed. A failed provider read records nothing.
- **Time of a screen read.** An observation carries the time its read started. A command verified while a slow read was under way is therefore newer than that read, which cannot undo it or look like drift.
- **Layout.** The card leads with the shown status, a sentence saying what it means for new orders on that platform, and the time it was read; the "Next action" column beside it (below it on a narrow screen) holds the buttons and what pressing them does. The last request follows apart from them, on a quieter surface, so a request is never drawn as the platform's state.
- **Main line.** The status and time of the fresh read, or of the stored observation when a command finished during the read and is newer. When the read fails, the card says why and shows the last stored observation of the current store with its time, marked as earlier; with none, "No status has been read". An unrecognized status reads "Unknown".
- **Last request and badges.** The latest command is told as a trail: the status asked for and when, then the platform's verification (being sent, awaiting verification, verified by the platform, could not be verified, not applied, or ended without a result) with the time Wasla last read the platform for it. The trail appears for the operator's own press, for the command the card follows, for a result that was not verified, for a request that differs from the main line (`data-branch-desired`) and whenever a badge is shown; a verified request that agrees with the platform is not repeated. The requester's name and the read before the request are not shown: the card has no read of them. Badges: Verifying for a `Pending` or `Sending` command, Awaiting verification for an `Unknown` command whose next read is due (WAS-280), Result uncertain for any other `Unknown`, Not supported for `Failed (NotSupported)`, Failed for any other `Failed` or a `Cancelled` command, and Drifted from a target row the recorder marked `Drifted`. A command of an earlier store or supplier is not shown.
- **Buttons.** Open while the main line is not Open, Close while it is not Closed, both while it is unknown. Close asks first in the shared confirmation dialog. A command answer replaces the status region with the recorded result and reads the provider no more. While the latest command is under way the buttons are disabled ([Following a command under way](#following-a-command-under-way-was-280)).
- **Idempotency key.** Every rendered status region carries a new server-generated key (128 random bits). A repeated post of the same form returns its first command; a new press after an answer, "result uncertain" included, is a new command.
- **Busy, not found.** A busy connection answers the card with the busy message. A tenant not on Orders, an unknown connection and another tenant's connection answer 404 without a body.
- **Working hours** are shown read only, Monday first, in their own card; the script moves them there from the card body, which carries them. Today's row (the Turkey local date) is marked "Today" (`aria-current="date"`). A period that ends at midnight and the next day's period from 00:00 show as one shift ending the next day, Sunday into Monday included. A whole day is never joined to the next.

### Menu screen (B2, WAS-274)

Choices B2 made where the sections above leave room. Code: `IPlatformMenuQuery` (Application), `PlatformMenuQuery`, `PlatformMenuReadCache` and `MenuCacheClearingPlatformCommandService` (`src/Wasla.Infrastructure/PlatformManagement/`), `PlatformMenuController` and `wwwroot/js/platform-management/platform-menu.js` (Web).

- **Route.** `GET /platform-management/connections/{connectionId}/menu` shows the screen, and the entry page (A2) links to it from each active connection whose platform offers menu management; `POST .../menu/product-status` sends one press (`productId`, `status` `active` or `passive`, and the server-generated key) and answers JSON. Both carry the policy and the tenant check, and the POST antiforgery ([Roles and tenant check](#roles-and-tenant-check)). An unknown connection, another tenant's connection and a tenant not on Orders get 404 without a body; an invalid press 400; every other answer 200 with its message (the shared mapping of WAS-273). `GET .../menu/product-status?productId=...` is the screen's check while a product's command is under way (WAS-280): it answers the press's JSON from the stored state, 400 for an invalid product id.
- **Sidebar entry.** `GET /platform-management/menu` is the sidebar's "Menu and products", with the same policy and tenant check. It takes no connection from the request: it lists the tenant's own connections (`IPlatformBranchQuery.ListConnectionsAsync`, no provider call) and keeps the active ones whose platform offers menu management, in the platforms' order. None shows a localized empty state and reads no menu; the link to the Platform Connections page in it is shown only to whom that page admits (Owner). One shows that connection's menu on the entry. Several show the first one's menu and a link to each one's menu at its own address (`aria-current` on the one shown); the connection's own address shows the same choice. Refresh stays on the page's own address; a press always posts to the connection's own address. The menu read still checks the connection (the tenant's, active, offering menu management) before any provider call, so a choice made stale by a deactivation shows the connection's notice, not another menu.
- **Yemeksepeti menu (WAS-349).** Yemeksepeti does not offer its menu to Wasla in Türkiye, and restaurants edit it in the Yemeksepeti Partner panel ([yemeksepeti-store-menu.md](yemeksepeti-store-menu.md#answers-from-yemeksepeti-2026-12-24)). For a tenant with an active Yemeksepeti connection whose platform offers no menu management in Wasla, the entry says so in place of the empty state when no menu can be opened, and a short note above a menu shown (the entry's or a connection's own address) says the same. On the entry page, such a connection's "Menu and products" says it, on its branch card or in the list of other platforms, without a link. The Partner panel is named, never linked, and no reason is given. The texts come from the same connection list (`IPlatformBranchQuery.ListConnectionsAsync`): no provider call and no query of their own. A tenant without an active Yemeksepeti connection sees neither text.
- **Statuses shown.** A product's status is the newest provider read's: the menu read of the page, the stored observation when a command was read back or another menu read was recorded after that menu read started (the row then shows its time), or the read a press's answer carries. The screen applies a status from an answer only when that read is at least as new as the one the row shows. An unrecognized status is shown as unknown and offers both actions. The desired state appears only as "Requested: …" next to a command badge.
- **Stored requests.** The badges come from the products' target rows of the connection's current store and their latest commands, read in two queries for the whole menu, never one per product. They are not joined: a command that replaces an open one writes the same two tables in one transaction, and a joined read could deadlock with it. As on the branch card, the latest command gives the badge whatever the row's reconciliation, so an uncertain result stays shown after a later read.
- **Short cache.** A successful menu read is kept in memory for 30 seconds, keyed by tenant and connection, with the store and supplier it was read under; a connection whose store changed gets no entry. Opening the screen within that time shows the cached read, marked as such and with its own time. **Refresh** reads the provider and replaces the entry once the last attempt started at least the refresh interval ago (`Wasla:PlatformManagement:MenuRefreshInterval`, 5 to 30 seconds, default 30). A Refresh before that shows the stored read, marked as a recent read with its own time, and a localized line of its own with the clock time after which the platform is read again; it is not an error and not a 429 (WAS-297). That line is not copied into the product details or the price dialog, which keep the read time. A failed attempt holds every read of the connection, opens included, for the interval: they show the stored read while it lives, else the same failure, with the same line, and send nothing. The Trendyol GO request budget is per process and shared by every tenant, so a user who keeps refreshing, or a stuck tab, sends at most one menu read per connection and interval, also while the provider fails. Every branch or product command on the connection clears the entry, also one that was refused, and a read that was running when an entry was cleared is not stored. Nor is a read that started before the last stored one. The cache lives in one Web process; with more than one instance an entry can outlive a command by at most its 30 seconds ([../architecture/realtime-scale-out.md](../architecture/realtime-scale-out.md)), and each instance reads at most once per interval. A failed read is never stored as a menu. No catalog is stored.
- **One read at a time (WAS-297).** A process sends one menu read per tenant and connection at a time. An open or a Refresh that comes while a read is under way waits for it and shows its result, or its failure. A read whose requests have all left (a page reloaded or closed before the answer) goes on and stores its answer, so a user who keeps reloading sends one read. The first request that gets that answer shows it as a new read, not as a recent one shown again. A read nobody has waited for during a refresh interval is cancelled, whether it is still queued, such as behind the provider's pause after a 429, or already sent. A read is recorded once, by a recording no single request can cancel and that belongs to the read: the first request that gets it, fresh or from the cache, starts it, and every request that gets the read loads the stored rows after it. So a read that ended after its requests had left is recorded too. A read after a command or a store change does not wait for a read that started before it, nor for the interval after a failed attempt. The decision to read and the start of the read are taken together, so two requests cannot both start one. Each request waits with its own cancellation; a request that leaves does not cancel the provider call. Another tenant's read, or another connection's, never waits. No per-user limit was added: with the interval the provider sees at most one menu read per connection and interval, whoever refreshes.
- **Take off sale** asks for confirmation (the shared confirmation dialog, naming the product and its price); **Put on sale** sends at once.
- **The 0 TL warning.** When a product is an option priced exactly 0 of a modifier group whose `Min` is at least 1, and no other option of that group priced exactly 0 is active, the row and the confirmation name the group. A null price or minimum is not 0.
  - The confirmation says that the platform may also take the products that offer the group off sale. That is what Stage did in B3: see [the 0 TL rule](food-platforms.md#branch-and-menu-capability-was-266).
  - The warning only informs; the provider's answer decides.
- **Search and Show** run on the rendered rows and send no request. Search filters by product name in the page's language. Show keeps every product, the products the platform shows off sale, those with a command under way ("Doğrulama bekleniyor"), those whose result stayed uncertain ("Sonuç belirsiz") or those changed outside Wasla; its counts follow every change of a row. The rows shown change only when the operator changes the search or the choice, so a row whose result is being read stays in view. Sections without a shown product are hidden, and the count is announced.
- **Layout.** The screen follows the Figma menu design: a table (product, price, sale status and request, action) with each section's name and count above its rows where the page is wide enough, the price under the name where it is narrower, and one card per product on a phone. It names one platform; tabs for other platforms and the branch name wait for a later phase. The first slice of the Figma design changed it as [below](#figma-first-slice-trendyol-go).
- **The menu read is recorded** through `IPlatformTargetObservationRecorder` and no other way, with the time the read started, as on the branch card ([A2 implementation notes](#a2-implementation-notes-was-273)). A cached menu and a failed read record nothing. When the recording fails, a warning is logged and the screen still shows the read.
- **What is recorded.** Every product of the read that has a target row, together (`RecordProductsAsync`), by the rules of the [C5 implementation notes](#c5-implementation-notes-was-272). A product whose status only repeats gets the time of the read too. Those rows are read once and dated with one update per distinct state, so a long menu that did not change costs a small fixed number of queries. A product whose status or reconciliation changes costs queries of its own.
- **Reads that overlap.** In one process two reads of a connection overlap only across a command or a store change, since a read under way is otherwise waited for; in two Web processes they can overlap at any time. The read that started later counts, whichever ends first. An older read that ends last neither puts its status back nor marks a change made outside Wasla, its own screen shows the newer status of a product with a target row, and it does not replace the newer read in the cache. Each row is written only while it still holds what the decision was made on; otherwise it is read and decided on again. A product without a target row has no stored status, so the older read's screen shows what that read saw, under that read's time.
- **Shared pieces.** Messages, badges and the press key are A2's (WAS-273): `PlatformCommandFeedback`, `PlatformCommandBadges` with `_PlatformCommandBadges`, `PlatformCommandIdempotencyKey`, `PlatformTargetRequestView` and the `PlatformManagement.Command.*` keys.

### Figma first slice (Trendyol GO)

The owner chose the Figma menu and store design on 2026-12-12 and its first slice, the section "İlk geliştirme dilimi · Trendyol GO" on the pages [Menü ve ürünler](https://www.figma.com/design/0oU2DHzIodHJ2tVX1g2UnH/Wasla?node-id=2542-7523) and [Mağaza durumu](https://www.figma.com/design/0oU2DHzIodHJ2tVX1g2UnH/Wasla?node-id=2542-7556): today's Trendyol GO menu and store status in the new layout. Each page's "Hedef deneyim · Çoklu platform" section holds the target design. Five platforms, "Ortak ürünler", price changes and product photos are the target design and later slices. No rule above changes: the same policy, gate, Worker verification, confirmations and 0 TL warning.

- **Store status, wide page.** The platforms list leads, with one row per branch card: the platform, the branch name the platform reported, the status with its read time, the request's badges and today's working hours. The card stands beside it as the selected platform's panel and keeps the branch's one action and its one "Refresh status". The row only repeats the card: the script copies it, as text, after every read, command answer and check. The week sits below the list as a table with its column names (day, platform), and the menu panel below the week.
- **Store status, phone.** The card first, then the week and the menu panel. The list only repeats the card, so it is not shown.
- **Close confirmation.** Its title names the platform and the branch name the platform reported ("Trendyol GO üzerinde Kadıköy siparişe kapatılsın mı?"); without a reported name it names the platform only. Its text says the other platforms' status does not change. Cancel and Escape send nothing.
- **Requests being followed.** Above the menu, closed at first so a phone's first screen reaches the first products. It lists each product whose latest command is being sent, awaits verification or ended uncertain (`PlatformCommandBadges.IsFollowed`), from the stored commands, with its real count. Opened, it shows the platform's name and each request with its badge and what was asked, and links to the product's row. A request that ends while the page is open stays listed with its result, and the count follows: a verified request leaves the count, while the row the operator is looking at stays shown until the search or the choice changes. A request started on the page joins the list.
- **Result uncertain in the menu.** The row says so with the message the check answers, and shows the time of the read its status comes from. Read again, beside the row's action, is a link to the page's fresh read (`?refresh=true`): at most one menu read, as a Refresh, no write. The command that made the result uncertain cleared the cached read, so it reads the platform unless another read did so within the refresh interval. Read again and Refresh carry the page's context in that address: the search, the choice, the product being looked at and where the operator pressed. Once read, the page puts them back, shows that product whatever the search and the choice say until the operator changes them, returns the focus, and removes them from the address. The menu read is the only read the service offers; there is no read of a single product. A new request is the row's own button, with its own rule (take off sale asks first).
- **Density.** The menu rows are denser, and the "Show" choice is a row of chips that scrolls sideways on a phone. Beside the 25rem details panel, the list keeps its table down to 41rem of its own width, with the columns close together, as Figma draws them at 1440 px. The name column is at most 11.5rem wide, so a short name stands close to its price, and the name, price and status line up with the middle of the action button. On a phone the card is tighter; its buttons stay at least 44 px high, and the action and Read again share a line while both fit.
- **Categories.** Each category's heading is a button that opens and closes its products (`aria-expanded`), open at first and each on its own. A category choice beside the search (one category or all) works together with the search and the "Show" choice. Its options and its chosen value are the values only ("Tümü", "Çorbalar"); "Kategori" is the field's accessible name, from a label that is read, not shown. Read again and Refresh keep the chosen category and the closed categories, as they keep the rest of the page's context.
- **Prices.** The platform's selling price shows in its column on a wide screen, under the name on a phone, and in the details. No price reported shows a dash, read as "no price reported". A reported 0 is a price and shows as ₺0,00. On a store moved by the Uber Eats migration Trendyol GO reports 0 when no price is set (`TrendyolGoMenuResponse`); the read does not tell that 0 from a real one, so the screen shows ₺0,00 and does not guess. The 0 TL warning is about modifier options and is unchanged. The Mock menu now passes the demo menu's prices, as the real client passes the selling price.
- **Result uncertain, short in the row.** The row shows the badge and a short sentence. The full message, the one the check answers and the page announces, is in the details, so on a phone it is read by opening the product. Read again stays in the row and in the details.
- **Product details.** A product is chosen from anywhere on its row or card: its name, price or status, or the space between them. Its own controls only do their own work: Put on sale sends, Take off sale asks, Read again reads, and none of them chooses the product or opens the details. Selecting a row's text chooses nothing. By keyboard the name, a button, stays the way in (Enter or Space) and takes the focus to the details; a mouse click beside the list leaves the focus where it was. The details open beside the list from 1200 px up, and as a sheet from the bottom below that (one element, Bootstrap's `offcanvas-xl`). Beside the list they stay in view while the list scrolls, a little below the top edge, and choosing a product far down shows it there without moving the page; a panel taller than the window scrolls inside itself. On this page `body` clips sideways (`overflow-x: clip`) instead of the shared `overflow-x: hidden`, which made `body` a scroll container that never scrolls and so kept `position: sticky` from holding. The panel shows the first followed product, or the first product, when the page opens. The details show the section, the name, the description and the price, then the status read from the platform with its time, the badges and the request, the 0 TL warning and the command's message. They are copied from the row, as text, whenever the row changes, so they never say more than the row. Their actions are the row's, with the same rules: Put on sale sends at once; Take off sale asks first, and from the sheet the sheet closes and the row asks, because the confirmation is a dialog of its own. Escape closes the sheet and returns the focus to the name that opened it.
- **Not in this slice.** The platform tabs and choice, "Ortak ürünler", the platform comparison in the details and the other platforms' columns of the week.

## Product price (WAS-295)

M2's first slice: the server side of changing one existing Trendyol GO product's selling price on the connection's own branch. The second slice adds the "Fiyatı düzenle" dialog to the menu screen's product details ([The price dialog](#the-price-dialog-was-295-second-slice)); there is no Api endpoint. Stage S-P1 (2026-12-13, [WAS-260](https://linear.app/wasla-food/issue/WAS-260)) changed one product 260.00 → 261.00 → 260.00 with this request shape. Code: `IPlatformProductPriceCommandService` (Application), `PlatformCommandService.Price.cs` and `PlatformCommandVerifier.Price.cs` (Infrastructure), `IPlatformProductPriceClient` and `TrendyolGoPriceClient` ([food-platforms.md](food-platforms.md#branch-and-menu-capability-was-266)).

Everything above holds unless this section says otherwise: the policy, the Orders assignment, the connection checks, the idempotency key, the [connection lock](#connection-lock) shared with branch and product status commands, the store snapshot, one write per command sent with `CancellationToken.None`, no automatic resend, the Worker's claim and takeover.

**Target.** A price is its own target kind, `ProductPrice` (3), apart from `Product`: a price command and a sale status command of one product have separate target rows, versions and supersede scopes, so neither stops the other. The screens' status queries read `Store` and `Product` rows only. A price command has no `TargetStatus`; it asks for `TargetPrice`.

**Before anything is recorded,** under the lock, in this order. Each refusal records no new command and sends nothing.
1. **Under way.** The product's latest price command of the current store that is still under way as the screens follow it ([Following a command under way](#following-a-command-under-way-was-280)) answers instead: the same price gets that command (a repeat), another price `TargetCommandUnderWay`. Two queued price writes of one product are never in flight at once, because the order in which the provider applies two queued requests is not documented. This differs from status commands, where a new press supersedes.
2. **An earlier request without a result.** The end of Wasla's verification window is not the end of the provider's request: a queued request can still be applied after the window. When the product's latest price command of the current store is `Unknown` and no longer under way (its window ended, or its reads are overdue), or a stopped `Sending`, its report is read once under the stored `batchRequestId`. This read never writes.
   - Request `COMPLETED`, item `SUCCESS`: the new price goes on. When the fresh menu read of step 4 shows the earlier price, the earlier command becomes `Verified`.
   - Request `COMPLETED`, item `FAILED`: the earlier command becomes `Failed (ItemRejected)` and the new price goes on.
   - Any request not reported `COMPLETED`, whatever its item says (`IN_PROGRESS` with an item `SUCCESS` or `FAILED` included), no item yet, an unrecognized status, or a report that could not be read now (timeout, 5xx, 429, 401, 403): `PreviousRequestUnresolved`. A later request reads the report again.
   - No `batchRequestId` (a timeout, a 5xx, a 409, a 2xx without one, a stopped request), or a report the provider no longer answers for (404 after its four hours, another 4xx, a plain-text 404): `PreviousRequestNeedsReview`. Wasla cannot tell whether that request is still queued; the operator checks the seller panel. Wasla offers no way to clear it ("checked in the panel" is deliberately not built, owner decision of 2026-12-13): every new price of that product stays refused.
3. **Branch.** The connection needs a `StoreId` and a `SupplierId`, and one [branch lookup](#branch-lookup) must find that store (`BranchNotVerified` otherwise, also when the lookup fails). The Trendyol GO client also refuses, before sending, a store id that is not a whole number.
4. **Product and price.** One fresh menu read must list the product (`ProductNotFound`, or `TargetReadFailed` when the read fails). When it already shows the asked price, the answer is `AlreadyInTarget` with that read. The price must be above 0 and at most 999,999.99 with at most two decimals (`PlatformPriceLimits`), stored as `decimal(18,2)`.

**The write and its result.** The provider queues the write, so the request does not read back.

| Write result | Command |
|---|---|
| 2xx with a usable request id | `Unknown`, `ProviderRequestId` set, no attempt made, first verification read due 15 s after `UnknownAt`. No `IntegrationError` row: this is the expected path |
| 2xx without a usable request id; timeout, dropped connection, 5xx, 409, an exception | `Unknown` with no read due: without a request id the result can never be verified ("Sonuç belirsiz"). One `IntegrationError` row |
| 429, 401, 403, plain-text 404, 400 or another 4xx | `Failed`, as for status commands |

**Verified** means all of: the provider's report shows the request `COMPLETED` and the product's item `SUCCESS`, and a menu read made after that report shows `sellingPrice` equal to `TargetPrice`. A 2xx alone, or a menu that shows the price while the report does not show success, is not verification.

**The Worker's attempts** (`PlatformCommandVerifier`, the same queue, claim and recording rules as [C5](#c5-implementation-notes-was-272)):

| Report | Then | Result |
|---|---|---|
| `COMPLETED`, item `SUCCESS` | One menu read | Price shown: `Verified`. Otherwise one attempt; the read price is kept as `ReadBackPrice` |
| `COMPLETED`, item `FAILED` | No menu read | `Failed (ItemRejected)`: the provider refused the item, nothing was applied. A transition `Unknown` → `Failed` that only price commands have |
| Not `COMPLETED` (an item `SUCCESS` or `FAILED` inside `IN_PROGRESS` included), no item yet, a status the client does not recognize, a failed read | No menu read | One attempt. An item's status counts only once the whole request is `COMPLETED`; a final command earlier would let the product's next price go out while this request is still queued |
| 401, 403 or plain-text 404 | — | The window ends; the command stays `Unknown` |
| — (no request id, for example after a takeover) | Nothing is read | The window ends at the first attempt |

**Window.** Four Worker reads, 15 s, 45 s, 2 min and 5 min after `UnknownAt` (`PlatformCommandWindow.NextReadAt(PlatformTargetKind.ProductPrice, …)`). Each costs one report request, and one menu request only after a success. Why:
- **15 s** is the request timeout and the status commands' second read. On Stage S-P1 the report read 10.9 s after each write was `COMPLETED` and `SUCCESS` (reads were 10 s apart, so it finished earlier), and the first menu read after it, 11.6 s after the write, showed the price. With the Worker's 5-second rounds the first read runs at 15–20 s and would have verified both Stage writes. Two runs on one Stage branch are not a duration guarantee.
- **No read at 0 s.** The status commands' read-back right after the write never saw a change on Stage; for a queued price it would cost two requests and hold the connection lock longer.
- **45 s, 2 min, 5 min** are the status window's later reads, so a slow queue is still read and the window ends as theirs does. The report stays readable for four hours, well past the window. A request still queued when the window ends is not given up: a new price of the product waits for it (step 2 above).

**Worker restart.** The request id, `UnknownAt`, `VerificationAttempts` and `NextReadAt` are stored with the write's result in one transaction. A Worker that starts again reads overdue attempts in consecutive rounds from the database ([C5](#c5-implementation-notes-was-272), "Late attempts"); a read interrupted by a stop leaves its claim to expire and is taken up again; an attempt is recorded once. A Worker stopped for more than four hours finds the report gone: those attempts fail and the command stays `Unknown`. A request that stopped after the provider answered but before its result was recorded leaves the command `Sending`; the takeover makes it `Unknown` without a request id, so it is never verified.

**Price and sale status of one product.** Wasla never sends both at once: they share the connection lock, so the second is refused as busy while the first request runs. A status write while a price command awaits verification is allowed; each command is verified on its own field (`sellingPrice` or `status`). How the provider treats a status write while a price request is queued was not tested on Stage.

**Not covered.** That no other branch of the supplier changes (the Stage supplier has one branch, TGO7); when the customer app shows the new price (the Stage branch was closed); a repeated identical request (S-P2); a product used as a modifier option (S-P3); 0, negative and three-decimal prices at the provider (S-P4); stores moved by the Uber Eats migration; production. The role decision for prices (K3) is open: this slice keeps `CanManagePlatformStoreAndMenu` (Owner and Manager).

### The price dialog (WAS-295, second slice)

The menu screen's product details offer "Edit price" when the connection's platform has a price client (`PlatformMenuReadResult.SupportsPrice`). Code: `PlatformMenuController` (`POST .../menu/product-price`, `GET .../menu/product-price?productId=...`), `PlatformPriceInput`, `PlatformPriceFeedback`, the dialog in `PlatformMenu/Index.cshtml` and `platform-menu.js`.

- **Access.** The same policy (`CanManagePlatformStoreAndMenu`), tenant and connection checks as the status press; the POST needs the antiforgery token. Both endpoints are in the WAS-268 access matrix. Another tenant's connection and a tenant not on Orders get 404 without a body.
- **The dialog** names the product, the branch and the price last read from the platform with the time of that read, as text copied from the row. Opening the menu or the dialog makes no branch call: Wasla stores no branch name and the menu read carries none, so the branch reads as the platform and "Bağlı şube" (connected branch). No store or supplier id is on the page. The branch itself is confirmed at the provider when a price is sent (step 3 of [Product price](#product-price-was-295)). From the sheet below xl, the sheet closes first and the focus returns to the product's name when the dialog closes; beside the list it returns to "Edit price".
- **The price as typed** is read on the server in the page's language (`PlatformPriceInput`): only that language's decimal separator, never a group separator, so `1.234` is refused instead of meaning a thousand in one language and one in another. Arabic also takes `٫`, `.` and Arabic-Indic digits. Then `PlatformPriceLimits` decides: above 0, at most 999,999.99, two decimals. A price that fails either is a field error (400) and nothing is recorded.
- **Answers.** An accepted request closes the dialog and shows "Awaiting verification" with "Price requested: … (time)" under the product's name and the full message in the details. The price beside it stays the platform's last read until the platform verifies the new one; the screen then follows the request every five seconds from Wasla's database (`GET .../product-price`, `ReadStoredPriceAsync`) and shows the verified price, the read that verified it. A price the fresh read already shows closes the dialog and says so. Every refusal (busy, branch not confirmed, product not found, read failed, another price under way, an earlier request unresolved or needing review) keeps the dialog open with its reason in an alert; there is no way around it and no "checked in the panel" action. A press without an answer keeps its key, so pressing again returns the same request; the send button stays disabled while a press is out.
- **The "Show" choice** counts a price request under way with "Awaiting verification" and an uncertain one with "Result uncertain". The requests being followed above the menu still list sale status requests only.

## Protection of order intake

| Rule | Why |
|---|---|
| Store and menu calls use their own limiter instances, one per endpoint family (`/store/meal`, `/product/meal`). Each is the existing `TrendyolRequestRateLimiter` at 40 requests per 10 seconds until WAS-239 is answered. A 429 on them defers only their own family | The package limiter is process-wide, and a 429 on it defers all package polling ([request limiter](../orders/synchronization.md#trendyol-go-request-limiter)) |
| Store and menu failures never change `ConsecutiveFailures`, `CircuitOpenUntil` or `SyncLog`. They are written as `IntegrationError` rows with dotted keys | Five sync failures open a connection's circuit for 5 minutes ([circuit breaker](../orders/synchronization.md#fetch-resilience-and-circuit-breaker)) |
| A separate hosted service, `PlatformCommandWorker`. `OrderSyncWorker`, `OrderSyncCycleRunner` and their constants stay unchanged | Branch and menu work must not take the sync cycle's time or tenant slots |
| Branch status is not `IsActive` or Auto Approve, and never changes them (AGENTS.md 5.3). Closing a branch leaves order sync running. Since WAS-343 closing the store on the platform is how a restaurant stops orders: no Wasla switch stops order intake | Orders can still arrive or change while a branch is closed and must be processed |

**Open risk.** If Trendyol GO applies its limit per integrator rather than per endpoint (WAS-239), store and menu calls share a provider-side limit with package polling even though Wasla's limiters are separate. M1's request volume is small, but it has not been measured.

## Store identity

- Each command and each target row keeps the `StoreId` of the request time; the command also keeps the `SupplierId`. This follows what orders do since WAS-241 ([../orders/lifecycle.md](../orders/lifecycle.md#the-store-an-order-was-imported-under-was-241)).
- Before sending and before each window read, the snapshot must match the connection. If the store changed or the connection was removed, the command becomes `Cancelled`. Nothing is sent to or read from the old store.
- Target rows of an earlier store are never shown as the current store's state.

## Stage acceptance and release

- **Stage acceptance** (A3 WAS-275, B3 WAS-276) runs in a non-production local Wasla environment against the Trendyol GO Stage API, with the stage seller only (E1, WAS-262). It does not depend on a production deploy.
- **Polling of the stage seller.** During A3 and B3 the local test tenant's Order Sync setting was off, because the existing deployment might already poll the same stage seller. That setting no longer exists ([no order intake switch](../orders/synchronization.md#no-order-intake-switch), WAS-343): a later Stage test keeps the local tenant from polling the stage seller another way, and the test tenant holds only this connection.
- **Every Stage write needs owner approval.** A write test first records the starting branch status, product status and any working hours it touches. At the end it restores them and reads them again to confirm.
- **Release steps** stay in WAS-260, and each needs owner approval. R0 releases `86f3028d` independently of M1. Since 2026-12-23 there is no gate to open for pilot tenants: the release that carries the change opens branch and menu management to every active Orders tenant at once.
- **Mock tests do not prove the provider contract.** The mock clients keep branch and product state per connection, so a read after a write returns the written value (WAS-266).

## Stage results (A3, B3, WAS-280)

Every provider statement in this section comes from a Stage run recorded on the Linear issue named in its row. The runs used the E1 environment (WAS-262) against the Trendyol GO Stage seller, with one test branch and one test menu, and the owner approved each write. Each run restored the starting state and read it again.

**These are Stage results, not production verification.** Each step ran once or a few times, on one branch and one menu. The mock and loopback tests listed in [food-platforms.md](food-platforms.md#branch-and-menu-capability-was-266) prove Wasla's own handling, not the provider contract.

| Run | When (TSİ) | Wasla build | Worker | Recorded on |
|---|---|---|---|---|
| A3: S-A2 to S-A5 and the restore | 2026-12-06, 16:38–17:03 | `dev` `94e70e25` | Not running | WAS-275 |
| B3 run 1: S-B2, S-B3 and the restore | 2026-12-06, 17:41–17:43 | `dev` `94e70e25` | Not running | WAS-276 |
| B3 run 2: S-B4 to S-B8 and the restores | 2026-12-06, 17:49–18:37 | `dev` `94e70e25` | Not running | WAS-276 |
| WAS-280 run 1: branch open and close, product off and on sale | 2026-12-06, evening (restored at 22:08) | `dev` `efecf5f5` | Running | WAS-280 |
| WAS-280 run 2: the same four writes | 2026-12-07, 10:01–10:04 | `be60bc3f` (draft of #188) | Running | WAS-280 |

### What Stage showed

| # | Finding | Evidence | Source |
|---|---|---|---|
| 1 | **A write that answers 200 takes effect later.** | Branch writes: 1.1–8.1 s after the request (A3) and 1.4–3.0 s (WAS-280 runs, from `lastModifiedDate`). Product writes: within 5.1 s and 2.3 s (B3 run 1), about 2–7 s (B3 run 2), within 3.1 s (WAS-280 run 1) and within 5.0 s and 9.8 s (WAS-280 run 2, bounded by the API polls). The request's read-back ran 0.2–0.65 s after the request and never showed the new status, so every Wasla command that changed a status became `Unknown` first | WAS-275, WAS-276, WAS-280 |
| 2 | **The Worker's first attempt verified every command of the WAS-280 runs.** | With the Worker running, attempt 2, due 15 s after `UnknownAt`, verified each of the eight commands of the two runs 15.6–20.5 s after Wasla recorded it. None needed attempts 3 to 5 | WAS-280 |
| 3 | **Resending the status the target already has answers 200.** | Branch `OPEN` while open (S-A4) and product `ACTIVE` while active (S-B4): 200 both times, and Wasla showed `Verified`. The branch's `lastModifiedDate` did not change (S-A4) | WAS-275, WAS-276 |
| 4 | **A change made in the seller panel appears in the read.** | Branch closed in the panel: `CLOSED` in the read within 1 s (S-A5). Product taken off sale in the panel: `PASSIVE` within 2 s (S-B8). After a Refresh, Wasla showed "Changed outside Wasla" | WAS-275, WAS-276 |
| 5 | **Two product changes on one branch 1.5 s apart were both accepted.** | 200 and 200, both applied, neither 409 nor 400 (S-B5). Wasla's menu page sends one press at a time, so two requests at the same moment were not tested | WAS-276 |
| 6 | **The 0 TL rule is not enforced by a refusal.** | Taking the last active 0 TL option of a required group off sale answered 200, and Stage also took the product that offers the group off sale. Putting the option back on sale put that product back on sale too (S-B6). See [the 0 TL rule](food-platforms.md#branch-and-menu-capability-was-266) | WAS-276 |
| 7 | **An unknown product id answers 404.** | Wasla recorded `Failed (Rejected)` without a read-back (S-B7), so the 404 was not declared as plain text | WAS-276 |
| 8 | **A modifier option's id is a product id,** as B1 inferred. | The test menu's three options were menu products. Wasla set each option's sale status by its id (S-B5, S-B6), and the confirmation showed the 0 TL warning for the 0 TL option (S-B6). This is one menu | WAS-276 |
| 9 | **`lastModifiedDate` is Turkey local time written as if it were UTC.** | A panel close at 17:02:36 TSİ came back as 17:02:36Z. Wasla does not read this field | WAS-275 |
| 10 | **A closed branch stayed closed past the start of its working hours, once.** | Closed since 2026-12-06 22:05:58. It still read `CLOSED` at 10:01:15 on Monday 2026-12-07, and Monday's hours began at 10:00:00. This is one observation, 75 s after the start. It does not answer E4 or E2 TP1 | WAS-280 |
| 11 | **The branch read showed one working-hours list.** | Every read returned one `workingHours` list. Which courier type it belongs to cannot be established. Whether the answer carries a second hours field was not checked on 2026-12-07. That day `lastModifiedDate` changed at 09:00:32 while the status stayed `CLOSED`; the change came from outside Wasla, and the fields read do not show what changed | WAS-280 |
| 12 | **Overdue attempts after Worker downtime verify late.** | The Worker started about four hours after A3 and B3. Four product commands still `Unknown` turned `Verified` on its first read, 3.4–4.1 h after they were created. The A3 restore command read `Closed` because the owner had closed the branch in the panel, and it stays `Unknown`. A late read shows that the current state equals the target, not that the command caused it | WAS-280 |

### Differences from the documentation and from this record

- **What a 200 means.** The documented 200 texts are copied templates (E4 question 1). On Stage a 200 meant the write was accepted and applied seconds later (finding 1), so a read-back right after a 200 is too early. WAS-280 added "Doğrulama bekleniyor" and the screens' following for that time ([Following a command under way](#following-a-command-under-way-was-280)).
- **Concurrent product change.** The Turkish page documents 409 and the English page 400. Stage answered 200 twice for changes 1.5 s apart (finding 5). The classification in [Rule for every write](#rule-for-every-write) is unchanged until E4 answers.
- **The 0 TL rule.** The documentation describes it as a rule a write must keep. Stage accepted the write and changed another product (finding 6). WAS-276 changed the menu screen's warning to say so (#186).
- **Resend.** A3 expected 200 or 400 for the same status sent again. Stage answered 200 (finding 3). Whether resending is safe in general stays E4 question 2. M1 never resends automatically.

### Not covered on Stage

- **The 200 response body.** Wasla does not keep it, and only the read-back counts (A3, B3).
- **`OPEN` outside working hours.** Every branch write was inside the reported hours (A3, WAS-280).
- **The timeout and uncertain-result path, forced.** C4 and C5 prove it with loopback tests (WAS-275, WAS-276).
- **Paging beyond the first store-list page.** The Stage supplier has one store ([Branch lookup](#branch-lookup)).
- **Wasla's 409 and 400 handling against the provider** (finding 5).
- **The screens' hidden-tab pause and their ten-minute limit.** Browser tests cover them (WAS-280).
- **Branches moved by the Uber Eats migration.**
- **Production.**

## Yemeksepeti branch lane (WAS-334)

The branch lane for Yemeksepeti restaurants, through the Delivery Hero POS middleware's availability calls. The contract research is WAS-284 (comment of 2026-12-22) and `docs/integrations/yemeksepeti-store-menu.md`; the client is described in [food-platforms.md](food-platforms.md#branch-and-menu-capability-was-266). Everything above holds unless this section says otherwise: the policy, the Orders assignment, the connection checks, the idempotency key, the [connection lock](#connection-lock), the store snapshot, one write per command sent with `CancellationToken.None`, the read-back, the [Unknown window](#unknown-resolution-window), the Worker's verification and its 5-minute [branch observation](#branch-observation), drift, and no automatic resend.

**Identity.** The middleware addresses a restaurant by chain code and Remote ID. The chain code is the connection's `SupplierId`, the Remote ID its `StoreId`, so the store snapshot of every command and target row covers both: a command whose chain or Remote ID changed is cancelled, as for a Trendyol GO store change.

- A connection without a chain code is "not configured": the card says the Wasla team adds it, and nothing is sent. The restaurant's connection form does not show the field for Yemeksepeti; the operator flow of WAS-328 sets it.
- Setting or changing the chain code later changes the store identity of [order actions](../orders/lifecycle.md#the-store-an-order-was-imported-under-was-241) too: open orders imported before the change are refused until they end, as after any store change.

**Close takes a reason and a duration.** The platform's read lists the reasons, states and minutes a close may use, and whether the restaurant may change the state at all (`changeable`).

- A close needs a reason and a duration (`PlatformBranchCommandRequest.Closing`). Without them the request is `InvalidRequest` and nothing is recorded or sent. An open takes neither; a closing with an open is `InvalidRequest`.
- The service checks only their shape. The client checks them against the fresh read it makes before the write, and sends nothing when the read does not offer them or the state is not changeable: the command becomes `Cancelled` (`PlatformCommand.NotSent`).
- The reason and duration are sent, not stored: the command records `TargetStatus` `Closed` as for every platform. Storing them needs a TenantDb column, an owner decision. The card shows the reason and end of a closure from the platform's read.
- **Verified** means a read shows the store closed (or open); the reason is not compared.
- **A timed close ends by itself.** When a closure for a number of minutes, or for the rest of the day, ends, the platform opens the store again. The next observation records it as a change made outside Wasla ([Changes made outside Wasla](#changes-made-outside-wasla) names changes "from the platform itself"), and Wasla never re-applies the close.

**The card** (`PlatformBranchCardPresenter`, `_BranchStatus.cshtml`, `PlatformBranchClosingForm`, `platform-branch.js`).

- Under a closed status it shows the closure's reason ("Neden: Mutfak çok yoğun") and, for a timed closure, when it opens again, both from the read of that response only.
- Close offers two choices beside the button, the reason and "Ne kadar süre", with exactly the values the read offered: "Siz yeniden açana kadar" (`CLOSED`), "Gün sonuna kadar" (`CLOSED_TODAY`) and one entry per offered number of minutes (`CLOSED_UNTIL`). A reason Wasla has no name for is not offered. The confirmation names the chosen reason and duration, and exactly those are sent: a read that replaces the card while the dialog is open changes only the form's key and state. When the new card no longer offers them, the dialog says so and nothing is sent. A refresh keeps the choice the operator made on the card. The form posts `closeReason` and `closeDuration`; a close without them, or with values that do not parse, is 400 and records nothing.
- A state the platform does not let the restaurant change (for example a closure Yemeksepeti made, `UNREACHABLE`) offers no action and says so.
- Close is offered only with a fresh read: the status region a command answer or a follow-up check renders reads no provider, so it says to press Refresh status before closing. Open needs no read.
- Yemeksepeti reports no working hours (WAS-337), so the hours card shows none. It has no menu lane: Catalog Import and Item Availability are not used in Türkiye (Yemeksepeti, 2026-12-24; WAS-336 cancelled).

**Release prerequisites** (none met on 2026-12-24, each needs the owner): Delivery Hero enables the availability calls for Wasla's integration; the first pilot restaurant's connection gets its chain code; the production host of these calls is confirmed (WAS-333); Real mode registers `YemeksepetiStoreClient` again. A test restaurant cannot be used: Yemeksepeti keeps it hidden from customers, and its status cannot be changed ([answer of 2026-12-24](yemeksepeti-store-menu.md#answers-from-yemeksepeti-2026-12-24)). Since 2026-12-23 `AddWaslaIntegrations` leaves it out of Real mode, so that opening the screens to every restaurant sends Delivery Hero no availability call; until then a Yemeksepeti connection is listed under "Other platforms" in Real mode and the Worker skips it. Mock mode keeps its mock client. The first real read, and the first close and reopen on the first pilot restaurant, need the owner's approval.

## Not in M1

- A timed pause (E2, WAS-263). The status call has no duration field.
- Writing working hours (E3, WAS-264).
- Price updates and cross-platform product mapping (M2). M2's first slice, one Trendyol GO product's price without a screen, is in [Product price (WAS-295)](#product-price-was-295).
- Writing the status of categories, ingredients or modifiers. They are read only.
- Delivery settings. The documented delivery-time call is for sellers with their own couriers, which Wasla does not support.
- Other platforms. Yemeksepeti has the branch lane only ([WAS-334](#yemeksepeti-branch-lane-was-334)); its product sale status is not offered in Türkiye (WAS-336, cancelled), and its opening hours wait for a usable call (WAS-337).
- Central Admin write access. Central Admin stays read-only ([../operations/tenant-operations-center.md](../operations/tenant-operations-center.md)).
- Api endpoints and new SignalR notifications. Timer-based screen checks exist only while a command is under way, and they read Wasla's database (WAS-280).
- Automatic resending.

## Open evidence

These questions block nothing in M1 except where the table says so. Until each is answered, M1 behaves as the last column says. The Stage column is evidence from one Stage seller ([Stage results](#stage-results-a3-b3-was-280)); it is not a provider answer and not production verification.

| Question | Where | On Stage so far | M1 behaviour until then |
|---|---|---|---|
| Read access from the local environment: is the `StoreId` in the store list; which `workingStatus` values, `workingHours` format and paging appear; how large is the menu, how long does it take, which status fields does it carry, is it paged? | E1, WAS-262 | Read for one branch and one menu (WAS-262). Paging beyond one page is unverified | Blocks A3 and B3 only |
| Does a `CLOSED` branch stay closed, or does the platform reopen it at the next working-hours start? | E4 WAS-265, A3 | Stayed closed once, 75 s past the start of Monday's hours (finding 10, WAS-280). Not settled | Shown as drift, never re-imposed |
| What happens to `OPEN` outside working hours? | E4, A3 | Not tested | The read-back decides |
| Which `workingStatus` values exist besides open and closed? | E1, E4 | Only `OPEN` and `CLOSED` were read (WAS-275, WAS-280) | Unrecognized values are shown as unknown and logged |
| How soon does a read show a write? | E4, A3, B3 | Within 10 s of a 200 (finding 1) | The Unknown window |
| Does a change in the seller panel appear in the read? | A3, B3 | Yes, within 1–2 s (finding 4) | Drift detection depends on it. Until shown, no drift is not proof of no change |
| What does a 200 response body contain? | E4 | Not kept | Ignored; only the read-back counts |
| Concurrent product change: 409 (Turkish page) or 400 (English page)? | E4, B3 | Two changes 1.5 s apart: 200 and 200 (finding 5) | 409 reads back; 400 is `Failed (Rejected)` |
| Do paths with different `{storeId}` count as one endpoint, and is the limit per integrator? | WAS-239, E4 | Not measured | Separate Wasla families at 40 per 10 seconds |
| Does the Uber Eats migration affect the store-level status call? (The supplier-level working-status call returns a plain-text 404 for migrated stores.) | E4 | Not tested | A plain-text 404 is `Failed (NotSupported)` |
| A timed pause | E2, WAS-263 | Not tested | Not offered |
| Writing working hours | E3, WAS-264 | Not tested. Wasla has no client for it | Not offered |

### What E2, E3 and E4 would unlock

On 2026-12-07, E2, E3 and E4 are in Backlog: no Stage run or provider answer exists for them yet. None blocks M1 (WAS-260).

| Evidence | What it collects | What it would unlock |
|---|---|---|
| E2, WAS-263 | Whether a branch closed before its shift stays closed (TP1), how a timed close set in the seller panel reads (TP2), what `OPEN` outside working hours does (TP3), and whether a timed close is planned (TP4, an E4 question). TP1 to TP3 need Stage writes or seller panel actions with owner approval | A **timed pause**. The status call has no duration, so it would be a reopen that Wasla schedules, and the branch stays closed if that reopen does not run |
| E3, WAS-264 | How the documented working-hours `PUT` treats a whole week, a shift past midnight, several shifts, invalid ranges, the delay until the read shows it, and the status when the new hours exclude the current time (WH1 to WH6, Stage writes the owner makes by hand), and migrated branches (WH7, an E4 question) | **Writing working hours.** M1 shows them read-only |
| E4, WAS-265 | Written answers from Trendyol GO: what a 200 means, whether resending is safe, the scope of the request limit, 409 or 400, a timed close, Uber Eats migrated branches, store and menu webhook events | **Automatic resend**, which WAS-260 allows in a later milestone only if E4 and Stage evidence show it is safe. E4 also settles the 409/400 classification and, with WAS-239, the limiter scope |

## Related docs

- [food-platforms.md](food-platforms.md)
- [trendyol-go-meal-webhook-stage-pilot.md](trendyol-go-meal-webhook-stage-pilot.md)
- [../orders/synchronization.md](../orders/synchronization.md)
- [../product/roles-and-permissions.md](../product/roles-and-permissions.md)
- [../architecture/realtime.md](../architecture/realtime.md)
- [../operations/testing.md](../operations/testing.md)
- [../operations/observability.md](../operations/observability.md#platform-branch-and-menu-commands)
