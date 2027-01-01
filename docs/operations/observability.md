# Observability

## Purpose and scope

This document describes what Wasla currently logs and exposes for operations diagnosis: trace ids, tenant context, request completion logging, health endpoints, Worker cycle noise, and provider failure log shape.

Much of the HTTP diagnostics / health wiring is in `src/Wasla.Infrastructure/Diagnostics/`, Web `ErrorController` / exception handling and the API/Worker `Program.cs` files. Documented behavior matches that source.

It does **not** describe a full APM product.

## Current capabilities

### Trace identity

- Prefer W3C `Activity.Current.TraceId` when a non-empty activity exists.
- Fallback: `HttpContext.TraceIdentifier`.
- Response header: **`X-Trace-Id`** (`RequestDiagnosticsMiddleware.TraceHeaderName`).
- Production Web `/error` page shows the trace id for support correlation.

Sources: `RequestLogState`, `RequestDiagnosticsMiddleware`, `Wasla.Web/Controllers/ErrorController.cs`.

### Tenant diagnostic context

After successful tenant resolution, middleware calls `TenantDiagnosticContext.Apply`:

- Sets Activity tag `tenant.id`
- Sets `TenantId` on the request log state
- Begins an `ILogger` scope with `TenantId`

Sources: Web/API `TenantResolutionMiddleware`, `TenantDiagnosticContext`.

Worker per-tenant sync scopes `TraceId` and `TenantId` around `Activity("Wasla.OrderSync")`.

### Request completion logging

| Host | Behavior |
|------|----------|
| **Web** | `RequestDiagnosticsMiddleware` logs completion by default (`RequestDiagnosticsOptions.LogRequestCompletion` default `true`). Path only (no query string in the template). 5xx → Warning; selected noisy paths → Debug. |
| **API** | Serilog request logging enabled with `IncludeQueryInRequestPath = false`. Middleware completion logging is **disabled** (`LogRequestCompletion = false`) to avoid double lines. Template includes `TraceId` and `TenantId`. Web's check of the Yemeksepeti webhook address, once a minute, is logged at Debug below 500 (WAS-344). |

### Serilog file sinks

| Process | Rolling file |
|---------|--------------|
| API | `logs/wasla-api-.log` |
| Worker | `logs/wasla-worker-.log` |

Shared console/file template includes `TraceId` and `TenantId` placeholders (`WaslaLogOutput.Template`).

### Health endpoints (Web and API)

Mapped by `WaslaHealthCheckExtensions`:

| Path | Meaning |
|------|---------|
| `/health/live` | Process liveness only (no dependency checks) |
| `/health/ready` | Readiness checks tagged `ready` |

Registered ready check: **`central-db`** (`CentralDatabaseHealthCheck`).

### Worker cycle logging

Quieter non-Development behavior:

- Cycle start → Debug
- Cycle completion → Debug, or Warning if any connection failed
- Development still uses `WorkerConsole` summaries

### Refund requests (WAS-379)

`OrderRefundWorker` and `OrderRefundAnswerService` log ids, counts, results and exception types only, never an amount, a note or a product.

| Level | Message | Meaning |
| --- | --- | --- |
| Information | `Refund requests are not read (OrderRefunds:Enabled is off).` or `Refund requests are read.` | At start (WAS-379) |
| Information | `Refund requests recorded.` with `TenantId`, `ConnectionId`, `New`, `Changed`, `OtherStore`; Warning when `OtherStore` is not 0 | A round that changed something |
| Warning | `Refund requests of a connection could not be handled`, `Refund requests of one tenant could not be handled` | Ids and the exception type; the next round tries again |
| Information | `Refund request answered from Wasla.` with `TenantId`, `RequestId`, `Accepted`, `Rejected`, `Outcome` | Wasla.Web: every answer a person sent, also a refused one |
| Warning | `A refund answer could not be sent`, `A refund request could not be read for its answer` | Wasla.Web: ids and the exception type |

### Removal of order customer data (WAS-369)

`OrderCustomerDataWorker` logs tenant and order ids, counts, exception types and SQL Server error numbers only, never a customer's data or an exception's text.

| Level | Message | Meaning |
| --- | --- | --- |
| Information | `Order customer data removal is off (OrderCustomerDataRemoval:Enabled); nothing is removed.` | At start, the default |
| Information | `Order customer data removal is on.` with `PeriodDays`, `NextRunUtc` | At start and after each run |
| Information | `Order customer data removed.` with `TenantId`, `Orders`, `Receipts`, `Notices`, `Finished` | One tenant that had something due |
| Information, or Warning with problems | `Order customer data removal finished.` with the totals and `TenantsWithProblems` | Once a night. A backlog that did not fit into the run's two hours counts as a problem and goes on the next night |
| Error | `The customer data of an order could not be removed` with `OrderId`, `ExceptionType`, `SqlErrorNumber` | That order stays whole; the next run tries again. A tenant's pass stops after 20 of them |
| Error | `Order customer data was not handled for a tenant` | Its database could not be used. Error 207 or 208: it misses this version's migration (`migrate-tenant`, for an inactive tenant with `--include-inactive`) |

### Sync failure vs host cancellation

When the Worker stopping token cancels work, `OrderSyncService` rethrows `OperationCanceledException` and does **not** persist that as a connection sync failure / circuit open.

### Provider failure logs

Trendyol GO / Yemeksepeti real clients log provider failures with provider name, operation, status code, and elapsed ms. They do **not** log response bodies.

### Order sync recovery diagnostics

Trendyol GO polling resumes from a per-connection checkpoint, `PlatformConnections.LastSuccessfulSync` in the tenant database (see [../orders/synchronization.md](../orders/synchronization.md#checkpoint-and-outage-recovery)). To tell whether a connection is current, catching up or stuck:

| Observation | Meaning |
|-------------|---------|
| `LastSuccessfulSync` within about one sync interval of now | Current. |
| Information `Order history is behind; fetching the current window first`, `SyncLogs` rows with `Success`, checkpoint moving forward by up to 11 hours per cycle, then `Order history recovered` with `LastSuccessfulSync` back at the current boundary in that same cycle | Catching up after an outage. New orders keep arriving through the current (hot) window; older changes appear as history recovery reaches them. |
| Error `Platform connection sync failed`, `SyncLogs` rows with `Failed`, checkpoint not moving | Stuck on one window. `Pass` says whether it was the current window or history, `WindowStartUtc` / `WindowEndUtc` name the window, `IntegrationErrors.ErrorType` the exception type, and `CheckpointUtc` the point the next attempt resumes from (minus the five-minute overlap). After five consecutive failures the circuit opens for five minutes. |
| Warning `Provider throttled the request; retrying the same page` | Trendyol GO answered HTTP 429. All Trendyol GO polling in the Worker pauses for `RetryDelayMs`. Frequent 429s mean the shared 40-per-10-seconds budget is above the provider's real limit for this traffic (see [../orders/synchronization.md](../orders/synchronization.md#capacity-model)). |

These logs and rows carry ids, time boundaries, counts and exception types only. They contain no credentials, `Authorization` header, executor e-mail, customer details or provider payloads. Do not add those when diagnosing; ask for the window boundaries and connection id instead.

### Authentication rate-limit rejections

Login and credential-check attempts over their limit ([../architecture/authentication.md](../architecture/authentication.md#credential-rate-limiting)) are logged by Web (default host logging) and Api (Serilog) under the category `Wasla.Security.AuthenticationRateLimiting`:

| Level | Message | When |
|-------|---------|------|
| Warning | `Authentication rate limit reached; rejecting requests until the window resets.` | First rejection of a partition in its window |
| Debug | `Authentication rate limit rejected another request.` with `RejectedInWindow` | Every further rejection in that window |
| Warning | `Authentication account cooldown reached; rejecting password checks for the account until it ends.` | First refusal of an account in its cooldown ([account backoff](../architecture/authentication.md#account-backoff), WAS-99) |
| Debug | `Authentication account cooldown rejected another attempt.` with `RejectedInCooldown` | Every further refusal in that cooldown |
| Warning | `Account authentication backoff did not keep a new record; the attempt is limited per network only.` with `Store`, `Reason` (`Full` or `InsertLockBusy`) and `Capacity` | A new failure record or known network was not stored; at most every 5 minutes per process |
| Error | `Account authentication backoff is unavailable; the password check runs under the network limit only.` with `AccountTag` and `Reason` (an exception type, such as `OperationCanceledException` when the 2-second step timed out) | The account backoff's records could not be used in time; the password was checked as usual under the per-network limit, without the account cooldown ([when the records cannot be used](../architecture/authentication.md#account-backoff)) |
| Warning | `Account authentication backoff could not record a check's verdict; a failure is then limited per network only, and a running check counts until it expires.` with `AccountTag`, `Verdict` (`Failure`, `Success` or `Undecided`) and `Reason` | The sign-in went on; a failure was not counted, or a success's network not recorded as known, and the check counts as running for at most 2 minutes |

A refused Print Bridge device (WAS-299) is logged under `Wasla.Infrastructure.Security.RateLimiting.PrintBridgeDeviceAttempts`: `Print Bridge request rejected.` with `FailureCode`, `DeviceId` and `TenantId` (empty when the token belongs to no device) and `ClientTag`, a Warning for the first refusal of a network, reason and device in a window and Debug for the rest; a request without a token is only Debug. A flood of wrong tokens from one network therefore leaves two Warnings per window: this one, and the rate-limit line when the limit is reached. `The registered Print Bridge devices could not be read` is a Warning with the exception type ([authentication.md](../architecture/authentication.md#print-bridge-device-tokens-was-299)).

Fields: `Policy` (`auth-tenant-login`, `auth-central-admin-login`, `auth-api-credential-validation`, `auth-tenant-password-change`, `auth-print-bridge-device`, `auth-tenant-forgot-password`, `auth-tenant-reset-password`, `signup-submission`, `signup-checkout`, `contact-submission`), `TenantId` (the resolved tenant for tenant policies, empty otherwise), `ClientTag`, `AccountTag` (cooldown lines only) and `RetryAfterSeconds`. `ClientTag` is 12 hex characters derived from the client network with a random per-process key; `AccountTag` is 12 hex characters derived the same way from the account's record key. Each groups one client's or one account's lines within one process, but cannot be turned back into an address or email and differs between processes and restarts. Nothing else is logged: no address, partition key, record key, email, password, cookie or header.

Reading them: many cooldown Warnings with one `AccountTag` and different `ClientTag`s point to a password guess spread over many networks against one account; the cooldown slows it, and users on networks the account signed in from are not affected. Many rate-limit Warnings with different `ClientTag`s for one `TenantId` point to many networks trying that tenant. Warnings for one tag across many tenants point to one network trying many tenants. A not-kept Warning with `Full` means more distinct accounts failed within an hour than `AuthenticationBackoff:MaxFailureRecords` allows, and `InsertLockBusy` that new records arrived faster than CentralDb could add them; both usually mean a flood of random emails. The unavailable Error after a release usually means `migrate-central` has not run (the tables are missing); at other times it means CentralDb is slow or unreachable. While it is logged, that account has no cooldown, only the per-network limit. Many concurrent checks of one account (an attack on it) do not cause it: a check that finds the account's lock busy gets the cooldown's answer and appears among the cooldown lines.

The not-kept, unavailable and not-recorded lines come from the category `Wasla.Infrastructure.Security.RateLimiting.CentralDbAccountAuthenticationBackoff`, not `Wasla.Security.AuthenticationRateLimiting`. Web logs the backoff cleanup under `Wasla.Infrastructure.Security.RateLimiting.AuthenticationBackoffCleanup`: Information `Authentication backoff cleanup deleted expired records.` with `Failures` and `KnownNetworks` counts when it deleted any; `AuthenticationBackoffCleanupService` logs a Warning with the exception type when a run failed (the next run tries again). A sudden rise right after a reverse proxy was added usually means `TrustedProxies` is missing ([deployment.md](deployment.md#reverse-proxy-and-client-address)). At startup each process also logs whether trusted proxies are configured.

A signup refused by the per-email cap logs Information `Pending registration refused: the owner email has the maximum number of active registrations.` without the email. A submit that waited 5 seconds for its owner email's lock (WAS-99) without getting it logs Warning `Pending registration refused: another submit for the owner email held its lock past the wait.` with `Outcome` (`TimedOut`, or `NotGranted` for a deadlock victim), also without the email; it wrote nothing and the visitor can submit again. Repeated ones mean submits for one email are piling up or CentralDb is slow.

The tenant forgot-password queue (WAS-99, [../architecture/authentication.md](../architecture/authentication.md#password-reset)) logs without the email, token or link. A refused request logs Warning `Password reset request not queued: the queue is full or stopped.` with `TenantId` and `Capacity`; repeated ones mean more requests arrive than SMTP delivers, or SMTP hangs. A request refused because its tenant already has its share of the queue waiting (WAS-298) logs Warning `Password reset request not queued: the tenant's share of the queue is full.` with `TenantId` and `TenantShare`; repeated ones for one tenant mean a flood of that tenant's forgot-password page, while other tenants are still served. `TenantPasswordResetEmailService` logs Warning `Password reset queue stopped with {Count} requests not handled; they are lost and their visitors must ask again.` when Web stops with requests waiting, and Warning `Password reset request could not be handled.` with `TenantId` and `ExceptionType` for a request that threw. The reset service's own lines: Information for an unknown or inactive account, Information `Password reset email sent.` and Warning `Password reset email delivery failed.` with the SMTP failure category, Information `Password reset email not sent: the user reached the reset email limit.` with `TenantId`, `UserId`, `PermitLimit` and `WindowMinutes` (WAS-298; many for one user mean someone keeps asking for that user's reset), and Warning `Password reset request could not be processed` (for example when a request ran out of its 60 seconds).

Tenant resolution logs Information `No tenant for host {Host}` once per lookup, so with the unknown-host cache an unknown host appears at most once per TTL, not once per request ([../architecture/tenancy.md](../architecture/tenancy.md#unknown-host-cache)).

### Live notification metrics

The live channel ([../architecture/realtime.md](../architecture/realtime.md)) records metrics with the .NET metrics API
(meter **`Wasla.Realtime`**, `RealtimeMetrics` in `src/Wasla.Infrastructure/Realtime/`), added in WAS-25. Wasla.Web
records the hub, connection, session-check, listener and Origin instruments; Wasla.Worker and Wasla.Api record the
internal channel's sends. Nothing is exported: read them on the server with `dotnet-counters` (below).

| Instrument | Type, unit | Tags | Meaning |
|------------|-----------|------|---------|
| `wasla.realtime.connections.active` | up-down counter, `{connection}` | `wasla.realtime.streams` | Open hub connections whose groups are joined (Web) |
| `wasla.realtime.connection.attempts` | counter, `{connection}` | `wasla.realtime.result`, `wasla.realtime.attempt` | Authenticated connections that reached the hub: `admitted`, `refused` (no stream for the role), `failed` (joining failed). `attempt` is what the browser client declares in the hub URL: `initial`, `reconnect` (after a drop, a failed start or a back/forward-cache restore) or `unknown` (Print Bridge devices declare nothing); a diagnostic label only, it decides nothing |
| `wasla.realtime.connection.closures` | counter, `{connection}` | `wasla.realtime.reason` | Admitted connections that ended: `closed` (client stopped, page closed, cookie expired, or the server's client timeout), `error` (ended with an exception), or the session check's reason: `session_invalid`, `role_changed`, `tenant_unresolved`, `check_unavailable`, `check_failed`, or for a Print Bridge device `device_refused` (disabled, removed, token replaced, restaurant inactive or not on Orders). Opened minus closed equals active |
| `wasla.realtime.session_checks` | counter, `{check}` | `wasla.realtime.result` | Periodic checks of open connections (every `Realtime:SessionRevalidationSeconds`): `valid` or the closure reasons above |
| `wasla.realtime.session_check.duration` | histogram, `s` | `wasla.realtime.result` | Time of one check (host resolution and one `AppUsers` read; for a Print Bridge device, its CentralDb row) |
| `wasla.realtime.notifications` | counter, `{notification}` | `wasla.realtime.channel`, `wasla.realtime.stream`, `wasla.realtime.result` | Notifications handed on after a commit. Channel `hub` (Web sends to the tenant's group): `sent`, `timeout` (the 2 s bound), `cancelled`, `failed`, `unsupported`. Channel `internal` (Worker or Api posts to Web): `sent`, `timeout`, `cancelled`, `rejected` (Web answered an error, for example a wrong secret), `unreachable`, `failed`, `paused` (dropped during the 30 s pause), `unsupported` |
| `wasla.realtime.notification.duration` | histogram, `s` | as above | Time to hand on one notification: the hub's group send in Web, or the internal request until Web acknowledged it (which includes Web's hub send). Recorded for attempted sends only |
| `wasla.realtime.internal.pauses` | counter, `{pause}` | `wasla.realtime.reason` | Times the internal sender started a 30 s pause, by the failure that caused it (`timeout`, `rejected`, `unreachable`, `cancelled`, `failed`) |
| `wasla.realtime.internal.requests` | counter, `{request}` | `wasla.realtime.result` | Requests to Web's loopback listener: `accepted`, `unauthorized` (missing or wrong secret), `invalid`, `not_found`, `method_not_allowed` |
| `wasla.realtime.origin_refusals` | counter, `{request}` | none | Hub requests refused because their `Origin` is another host |

Tag values: `wasla.realtime.channel` is `hub` or `internal`; `wasla.realtime.stream` is `print_status`,
`live_screen`, `print_bridge` (the devices' notice that receipts are waiting, sent beside `print_status` when a job is
created) or `other`; `wasla.realtime.streams` is `print_status`, `live_screen`, `live_screen+print_status` or
`print_bridge`.
Every tag has only the values listed here. No metric carries a tenant, user, order, job or connection id, a host name,
a URL, an exception message or a secret; `RealtimeMetricsTests` checks this. The existing warnings (failed sends, the
internal pause, refused secrets, closed connections) keep their `TenantId` field where they had it, and never log the
secret.

**Delivery lag.** `wasla.realtime.notification.duration` is the send time on the server, not the time until a screen
shows the change: that also includes the network, the browser's coalescing (up to about 1 s, see
[../architecture/realtime.md](../architecture/realtime.md#live-screen-invalidation-was-24)) and the snapshot read.
Notifications carry no send time, because restaurant devices' clocks are not synchronized with the server and the
difference would be measured mostly as skew; `version` is an ordering value, never a time. End-to-end lag is measured
in the browser tests, where the server and the browser share one clock. Snapshot reads themselves show in ASP.NET
Core's `http.server.request.duration` for the route of `/orders/live-data`.

**ASP.NET Core's own metrics** cover the transport: meter `Microsoft.AspNetCore.Http.Connections` has
`signalr.server.active_connections` and `signalr.server.connection.duration` (by `signalr.transport`, which also shows
how many clients fall back to Server-Sent Events or long polling), and `Microsoft.AspNetCore.Hosting` has
`http.server.request.duration` (negotiate refusals appear there as 401 or 403 on `/hubs/tenant-events/negotiate` and `/hubs/print-bridge/negotiate`).

**Reading them.** On the server, as the account that runs the process, with the .NET diagnostics tool (no
application change, no open port):

```text
dotnet tool install --global dotnet-counters
dotnet-counters ps
dotnet-counters monitor --name Wasla.Web --counters Wasla.Realtime,Microsoft.AspNetCore.Http.Connections,System.Runtime
dotnet-counters monitor --name Wasla.Worker --counters Wasla.Realtime
dotnet-counters collect --name Wasla.Web --counters Wasla.Realtime,Microsoft.AspNetCore.Http.Connections --format csv --output realtime.csv
```

`monitor` shows counters as rates and histograms as percentiles; `collect` writes them to a file for a busy period.
The thresholds that should start multi-instance work are in
[../architecture/realtime-scale-out.md](../architecture/realtime-scale-out.md#10-thresholds-that-trigger-the-scale-out-work).

### Platform branch and menu commands

Branch and menu management (WAS-260) records no metrics. Its rules are in the decision record,
[../integrations/platform-store-management.md](../integrations/platform-store-management.md). Diagnose it from the
screens, the logs and three TenantDb tables. Central Admin shows none of them. Sources:
`src/Wasla.Infrastructure/PlatformManagement/` (`PlatformCommandService`, `PlatformCommandVerifier`,
`PlatformCommandTakeover`, `PlatformCommandRound`, `PlatformCommandWorker`, `PlatformTargetObservationRecorder`,
`PlatformBranchQuery`, `PlatformMenuQuery`).

**Where a command shows.**

| Where | What it shows |
|-------|---------------|
| The branch card and the menu row | The latest command's badge: Verifying (`Pending`, `Sending`), Awaiting verification (`Unknown` with a verification read due), Result uncertain (any other `Unknown`), Not supported, Failed, and Drifted |
| TenantDb `PlatformCommands` | One row per command. `Status` is stored as a number: 1 `Pending`, 2 `Sending`, 3 `Verified`, 4 `Unknown`, 5 `Failed`, 6 `Superseded`, 7 `Cancelled`. Also `Outcome` (a key such as `PlatformCommand.Unconfirmed`), `LastError` (a dotted detail key), `ProviderStatusCode`, `ReadBackStatus` and `ReadBackAt`, `UnknownAt`, `VerificationAttempts` and `NextReadAt` |
| TenantDb `PlatformTargetStates` | One row for a branch Wasla has read or changed, and one for each product Wasla has changed. `Reconciliation` is 1 `InSync`, 2 `Pending`, 3 `Unknown`, 4 `Failed` or 5 `Drifted`, with `ObservedStatus` and `ObservedAt`. A product whose price Wasla changed (WAS-295) has a row of its own, `TargetKind` 3, with `DesiredPrice` and `ObservedPrice` instead of statuses |
| TenantDb `IntegrationErrors` | One row per command whose request ended it `Failed` or `Unknown`, or did not send it (below) |

For branch and menu commands these tables hold ids, statuses, keys and times only. Read them read-only, in the tenant's
own database.

**`IntegrationError` rows for store and menu calls.**

- **Written once, by the request.** `PlatformCommandService` writes the row in the same transaction as the command's
  result when the command ends `Failed` or `Unknown`, or its outcome is `PlatformCommand.NotSent`. A price command
  (WAS-295) accepted with a request id is `Unknown` too but writes no row: it is the expected path, and the Worker
  verifies it. Its `ProviderRequestId` in `PlatformCommands` is the provider's `batchRequestId`.
  - `ErrorType` is the outcome key, such as `PlatformCommand.Unconfirmed`, `PlatformCommand.Throttled` or
    `PlatformCommand.Rejected`.
  - `ErrorMessage` is the detail key, such as `PlatformCommand.Write.Unknown.Timeout`, or the outcome key when there is
    no detail.
  - `PlatformConnectionId` names the connection, and `IsResolved` is `false`.
- **The row has no command id.** Match it to its command by `PlatformConnectionId` and time. For an `Unknown` command,
  `CreatedAt` equals the command's `UnknownAt`.
- **Not written:**
  - by the branch card's and the menu screen's provider reads, which only log;
  - by the Worker's takeover of a stopped request, which makes a `Sending` command `Unknown` without a row;
  - by the Worker's verification reads and branch observations, which only log. The decision record lists this as
    open for the owner ([C5 implementation notes](../integrations/platform-store-management.md#c5-implementation-notes-was-272)).
- **Never resolved.** No M1 code marks these rows resolved. A later read that verifies the command leaves its row
  as it was.
- **On Stage almost every command wrote one, by this code.** Every write that changed a status took effect after the
  request's read-back ([Stage results](../integrations/platform-store-management.md#stage-results-a3-b3-was-280)), so
  the command ended `Unknown` first and the request wrote its row. The Stage records do not list the rows themselves.
  So expect a `PlatformCommand.Unconfirmed` row for nearly every command, even one the Worker verified 15 to 21 seconds
  later. Read the command's own `Status` before treating the row as a failure.
- **No effect on order sync.** These rows never change a connection's sync failures or circuit breaker
  ([Protection of order intake](../integrations/platform-store-management.md#protection-of-order-intake)).

**Logs.** Web logs the request path and the screens' reads. Wasla.Worker logs the verification window and the branch
observation. The drift message comes from whichever process made the read. Every message carries ids, keys, statuses
and status codes only: no provider body, header value or credential.

| Level | Message (start) | Process | Meaning |
|-------|-----------------|---------|---------|
| Information | `Platform command recorded.` | Web | A command was recorded; `CommandId`, `ConnectionId`, `TargetKind`, `TargetStatus` |
| Information | `Platform command verified.` | Web | The request's own read-back showed the target |
| Warning | `Platform command ended {Status}: {Outcome} ({Detail}).` | Web | The command ended `Unknown`, `Failed` or `Cancelled`, with `ProviderStatusCode` and `ReadBackStatus` |
| Information | `Platform command refused: ...` | Web | The tenant check (not an active Orders tenant), the platform's capability or a held connection lock refused the request. Nothing was recorded |
| Information | `Platform command not needed: the provider already shows the target.` | Web | The stored state was already in sync with the target and a check read confirmed it. No command was recorded and nothing was sent |
| Warning | `Platform command cancelled before sending`, `... write refused by the client before sending` | Web | Nothing was sent |
| Warning | `Platform command write ended with an exception; its result is read back.` | Web | The write's outcome is unknown, and the read-back follows |
| Information | `Platform command verified by verification read {Attempt} of {MaxAttempts}.` | Worker | A Worker attempt verified the command |
| Warning | `Platform command stays Unknown: its verification window ended ...` | Worker | The window ended. The screens now show Result uncertain |
| Warning | `Platform command verification read failed.`, `... cancelled in its verification window` | Worker | One attempt failed, or the connection's store changed |
| Warning | `Platform command taken over from a stopped request: {Result}.` | Worker | A request stopped while `Pending` or `Sending` |
| Information | `Platform target drifted: ...` | Web or Worker | A change made outside Wasla. Wasla does not re-apply its request |
| Warning | `Platform branch read failed.`, `Platform menu read failed.` | Web | The menu screen's provider read failed, or the branch card's read threw; the branch card's other failed reads show only in the provider request's warning (below). Nothing is recorded |
| Warning | `Branch observation failed ...`, `Branch observation read failed: ...` | Worker | The 5-minute observation failed; the next one is due in 5 minutes |
| Information | `Platform command worker started. ...` | Worker | Logged once when the worker starts. Every round it visits every active Orders tenant; it has no idle state |

A failed provider request itself logs a warning with provider, operation, connection id, endpoint family, status,
outcome and duration ([../integrations/food-platforms.md](../integrations/food-platforms.md#branch-and-menu-capability-was-266)).

**What an operator does with "Sonuç belirsiz" (result uncertain).** The screens' wording and the window are set in the
decision record ([Unknown resolution window](../integrations/platform-store-management.md#unknown-resolution-window)).

1. **"Doğrulama bekleniyor" (awaiting verification) is not this state.** Wait: that target's actions stay disabled and
   the screen updates itself when the result is final. On Stage the Worker settled each command 15 to 21 seconds
   after the press (WAS-280).
2. **"Sonuç belirsiz" means no read confirmed the write in time.** That is about five minutes with the Worker running,
   and about 75 seconds without it. The platform may or may not have applied the change.
3. **Check the platform.** Look at the seller panel, or refresh the screen. A refresh reads the platform and shows its
   current state, but it never turns the old command into `Verified`.
4. **Press again only if the platform does not show the wanted state.** A press is a new command. The old command
   stays `Unknown` once its window has ended; only one whose window is still open becomes `Superseded`.
5. **If every command ends uncertain,** check that Wasla.Worker is running (its start message above) and that the
   tenant is active and assigned to Orders. Without the Worker, a write that takes effect after the request's read-back
   can never be verified.

## Explicit gaps

These are **not** implemented:

- **No OpenTelemetry exporter** (no OTLP/Jaeger/Zipkin wiring in source)
- **No metrics exporter or dashboards.** The only Wasla meter is `Wasla.Realtime` ([above](#live-notification-metrics)), read on the server with `dotnet-counters`
- **Worker has no HTTP health endpoint**

Do not invent exporters or scrape endpoints that are not in source.

## Production error page (Web)

Outside Development, Web uses `UseExceptionHandler("/error")` (`WaslaExceptionHandlingExtensions`). Development keeps the developer exception page.

A 404, and a 400 for a form from an outdated page, are not errors of the server: under a restaurant's address they get their own page without a trace id, in every environment ([../frontend/design-system.md](../frontend/design-system.md#not-found-and-not-saved-pages-was-118)).

## Related docs

- [deployment.md](deployment.md)
- [../orders/synchronization.md](../orders/synchronization.md)
- [local-development.md](local-development.md)
