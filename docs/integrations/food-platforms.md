# Food platform integrations

## Purpose and scope

This document describes how Wasla connects to food-delivery platforms for order fetch and related configuration.

It owns:

- `Platforms:ProviderMode` (Mock / Real)
- DI registration of `IFoodPlatformClient` implementations
- Platform connection identity (one connection per platform; `StoreId` is configuration)
- High-level Trendyol GO / Yemeksepeti behavior
- The supported platforms and the removed GetirYemek

It does not own Worker cycle timing or upsert details (see [../orders/synchronization.md](../orders/synchronization.md)), Print Bridge, or tenancy.

This document describes committed source, not uncommitted working-tree changes.

## Platforms

`ProviderPlatform` (`Wasla.Integrations`) and the members of `FoodPlatform` (Orders) that have a provider (`FoodPlatforms.WithProvider`) are the same two, stored by value:

| Member | Value | Platform |
|--------|-------|----------|
| `Yemeksepeti` | 1 | Yemeksepeti |
| `TrendyolYemek` | 3 | Trendyol GO |

`FoodPlatform` has one more member, `OwnChannel` (4): the restaurant's own order page. It has no provider, so it has no member in the library, no client and no connection ([lifecycle.md](../orders/lifecycle.md#orders-without-a-provider-was-411)).

**The name users read is "Trendyol Go by Uber Eats"** (owner decision of 2026-12-20), spelled the same in every language, in Web, reports and their exports, Central Admin and the marketing pages (`Orders.PlatformTrendyolGo`, `Orders.PlatformTrendyolYemek`). Code, configuration, routes, logs, CLI output and these documents keep the provider's technical name, Trendyol GO. Where that does not fit, the short name is "Trendyol Go" (`Orders.PlatformTrendyolGoShort`, used by the Orders page's platform filter). Receipts use the full name too (WAS-327): the receipt prints it alone on its own line, the receipt settings' preview shows the same line, while the Print Bridge app's list of receipts shows the short name (`Platform.TrendyolYemek.Short` in `PrintBridgeResources`); see [print-bridge.md](print-bridge.md#dates-theme-and-accessibility). A Print Bridge installed before WAS-327 still prints the enum name `TrendyolYemek` until it is updated. `TrendyolPlatformNameTests` checks the Web side.

**GetirYemek is removed** (owner decision of 2026-12-17). It was value 2 and only ever had a mock client, which was registered in Real mode too. Its member, mock client, badge, labels and report series are gone, and the API, the connection form and the report filter refuse value 2. The owner confirmed that every stored GetirYemek row is test data. The tenant migration `RemoveGetirYemekPlatformData` deletes every row of value 2: orders with their lines, options and print jobs, webhook events of those orders, connections with their sync logs, integration errors and branch or menu state; it changes no schema and its rollback restores nothing. A value-2 row left behind would break the Live Screen snapshot (the platform would be written as the number 2), fail every Worker pass of an active connection and mislabel reports.

Value 2 is free only after that migration has run in every tenant database. It must run before any code or migration writes value 2 for another platform (Tıkla Gelsin, WAS-304); otherwise it would delete that platform's rows.

Migros Yemek and Tıkla Gelsin appear on the marketing site but have no integration yet.

## Provider mode

Canonical config key: `Platforms:ProviderMode`.

| Value | Meaning |
|-------|---------|
| `Mock` | Mock clients only. No real provider HTTP. |
| `Real` | Real HTTP clients where implemented; others stay mock. |

Rules (source: `ProviderModeResolver`):

- Required. Missing or invalid values **fail fast**.
- No silent default to Mock.
- Do not use legacy `UseMocks` / `Platform:UseMocks` / `Platforms:UseMocks` keys.

Web, Worker, and API should use the **same** ProviderMode in a given environment.

## Provider library (`Wasla.Integrations`)

Since WAS-233 the provider code is its own class library, `src/Wasla.Integrations`. It holds the provider contract (`IFoodPlatformClient`, `ProviderConnectionContext`, `IProviderCredentialSource`, `ProviderCredentials`, `ProviderOrderReference`, `ProviderRejectReasons`), the external order DTOs and `OrderFetchWindow`, the Trendyol GO and Yemeksepeti clients with their models and options, the Trendyol GO rate limiter, the mock clients, `ProviderModeResolver`, the provider HTTP registration and `ProviderRequestException`. Since WAS-266 it also holds the branch and menu capability contracts with their DTOs and result classes, their mock clients and the Trendyol GO store and menu request path ([Branch and menu capability](#branch-and-menu-capability-was-266)).

- **References.** It references no Orders and no POS project. `IntegrationsReferenceDirectionTests` (`Wasla.UnitTests`) reads every project file under `src/`. `IntegrationsIndependenceTests` (`Wasla.Integrations.ConsumerTests`) checks the compiled library and a consumer's build output and loaded assemblies.
- **Composition.** Orders composes it through `AddWaslaIntegrations`, called by `AddWaslaInfrastructure`. Only Infrastructure references it. Domain, Application and Print Bridge do not, so the Print Bridge payload carries no provider code.
- **Enums.** The library owns `ProviderPlatform`, `ProviderPaymentMethod`, `ProviderPaymentStatus`, `ProviderMealCardBrand` and `ProviderMealCardForm`. They mirror Domain's `FoodPlatform`, `PaymentMethod`, `PaymentStatus`, `MealCardBrand` and `MealCardForm` member for member, with the same names and numeric values (decision D-B; `ProviderEnumParityTests`). Orders converts at its boundary by value (`ProviderEnumConversions`, `src/Wasla.Infrastructure/Platform/`), so stored values and the names written to JSON and payloads keep their meaning.
- **What the host supplies.** The host supplies each connection's credentials with every call (`IProviderCredentialSource`); the library stores none. It also supplies the Trendyol GO API routing (`ITrendyolGoApiRouter`, below). The mock clients take scenario family names and a language (`MockOrderGenerationContext`). Orders maps a tenant's business subtype codes to family names through its signup catalog (`MockScenarioNames`) and passes its normalized receipt language. `MockOrderLanguageTests` keeps both equal to what the mocks did before.
- **Consumer tests.** `tests/Wasla.Integrations.ConsumerTests` references only the library. It composes `AddWaslaIntegrations` in Mock mode and in Real mode, where a stub handler answers the Trendyol GO client. CI runs it on Linux in the `integrations-consumer` job for every change ([../operations/testing.md](../operations/testing.md#continuous-integration)).

## DI registrations (Real vs Mock)

Source: `AddWaslaIntegrations` in `src/Wasla.Integrations/DependencyInjection/WaslaIntegrationsServiceCollectionExtensions.cs`, called by `AddWaslaInfrastructure` (`src/Wasla.Infrastructure/DependencyInjection/ServiceCollectionExtensions.cs`). The options bind `Platform:TrendyolGo` and `Platform:Yemeksepeti`. A missing or invalid `Platforms:ProviderMode` throws while registering.

### Mock mode

| Platform enum | Client |
|---------------|--------|
| Yemeksepeti | `MockYemeksepetiFoodPlatformClient` |
| TrendyolYemek | `MockTrendyolYemekFoodPlatformClient` |

Branch and menu (WAS-266): `MockYemeksepetiStoreClient` (WAS-334) and `MockTrendyolYemekStoreClient` (`IPlatformStoreClient`), and `MockTrendyolYemekMenuClient` (`IPlatformMenuClient`, Trendyol GO only). Refund requests: `MockTrendyolYemekRefundClient` (`IPlatformRefundClient`, WAS-379), for orders the mock order client delivered.

No `HttpClient` is registered against tgoapis.com or Yemeksepeti partner hosts in Mock mode.

### Real mode

| Platform enum | Client | Notes |
|---------------|--------|-------|
| TrendyolYemek | `TrendyolGoFoodPlatformClient` | Real HTTP (Basic auth + Trendyol GO meal packages API) |
| Yemeksepeti | `YemeksepetiFoodPlatformClient` | Real HTTP: Delivery Hero POS middleware login and order status updates (Direct flow, WAS-306; [yemeksepeti-direct.md](yemeksepeti-direct.md)). Orders are pushed, not fetched |

Branch and menu: Trendyol GO offers the branch capability through `TrendyolGoStoreClient` (`IPlatformStoreClient`, WAS-270), the menu capability through `TrendyolGoMenuClient` (`IPlatformMenuClient`, WAS-271) and the product price capability through `TrendyolGoPriceClient` (`IPlatformProductPriceClient`, WAS-295), each a singleton. All three send through `TrendyolGoStoreMenuTransport`, a singleton. Yemeksepeti has a branch client, `YemeksepetiStoreClient` (WAS-334), a singleton that authorizes through the one `YemeksepetiFoodPlatformClient` instance and sends through its named HTTP client ([below](#branch-and-menu-capability-was-266)), but Real mode does not register it yet: Delivery Hero has not allowed the availability calls (WAS-333). Real mode therefore offers no Yemeksepeti branch capability. Yemeksepeti has no menu or price client. Refund requests are read and answered through `TrendyolGoRefundClient` (`IPlatformRefundClient`, WAS-379) and the same transport, with a limiter of their own ([../orders/refund-requests.md](../orders/refund-requests.md)).

### Provider HTTP clients

Source: `ProviderHttpClientRegistration.AddProviderHttpClient` (`src/Wasla.Integrations/Platform/`), called from `AddWaslaIntegrations` in Real mode (WAS-95, WAS-97). Web, Api and Worker get provider clients only through `AddWaslaInfrastructure`, which composes them with `AddWaslaIntegrations`. None of them registers, configures or builds an `HttpClient` itself, and no Orders project registers a provider client itself.

#### One named client per provider

| Provider | Client name | How the client gets it |
|----------|-------------|------------------------|
| Yemeksepeti | `Yemeksepeti` (`YemeksepetiFoodPlatformClient.YemeksepetiHttpClientName`) | The singleton calls `IHttpClientFactory.CreateClient` with the name |
| Trendyol GO | `TrendyolGo` (`TrendyolGoFoodPlatformClient.TrendyolGoHttpClientName`) | Typed client on `IFoodPlatformClient` (`AddTypedClient`), transient |

Until WAS-97 the Trendyol GO typed client was named after its interface, `IFoodPlatformClient`. A second `AddHttpClient<IFoodPlatformClient, X>()` would then have shared its name, configuration and handler pool, and the last base address would have won. Trendyol GO credentials would have gone to the other provider's host. Each provider now has its own:

- Base address and timeout (`Platform:<Provider>:BaseUrl` and `RequestTimeout`), set only by its own registration.
- Handler pool. The factory pools handlers per client name.
- Factory log categories: `System.Net.Http.HttpClient.<name>.LogicalHandler` and `.ClientHandler`. The Trendyol GO categories were `System.Net.Http.HttpClient.IFoodPlatformClient.*` before WAS-97. The clients' own logs keep their class categories.
- Credentials and headers, set on each request by its client (see below).
- Rate limit and retries. `TrendyolRequestRateLimiter` (a singleton) and the 429 retry belong to the Trendyol GO client only. The Worker's fetch retry runs per connection, above the clients. Trendyol GO store and menu requests have limiter instances of their own and no retry ([Branch and menu capability](#branch-and-menu-capability-was-266)).

`AddProviderHttpClient` enforces this at registration and startup:

- **Duplicate name.** Registering a provider client name twice throws.
- **Foreign configuration.** Another registration that configures a provider client (a second `AddHttpClient("<name>", ...)`, or `ConfigureHttpClientDefaults(b => b.ConfigureHttpClient(...))`) fails options validation. The hosts fail at startup (`ValidateOnStart`); without a host, the failure comes when the client is first created. The base address is never silently replaced.

#### Provider exchange capture

The owner asked on 2026-12-21 to see everything the providers answer, as files rather than database rows, and on 2026-12-24 to keep it like a log: every provider's exchanges, sent and received, kept for 30 days. `ProviderCaptureFileWriter` (`src/Wasla.Integrations/Diagnostics/`) writes one JSON file per exchange while `ProviderCapture:Directory` is set, in one subfolder per UTC day:

- Two sources:
  - Outgoing (`"direction": "outgoing"`): `ProviderExchangeCaptureHandler`, the outermost handler of every provider client, for each request Wasla sends to a provider.
  - Incoming (`"direction": "incoming"`): `ProviderWebhookCaptureMiddleware` in Wasla.Api, for each request to a provider webhook path (`/webhooks/...`, and the older `/api/webhooks/...`), with Wasla's answer. Its source is `webhook-` plus the provider's path segment, for example `webhook-yemeksepeti`. Wasla's own check of the Yemeksepeti address (`/webhooks/yemeksepeti/ready`, WAS-344) is not a provider exchange and is not written.
- Written: time, direction, source, method, full address (callback addresses included), request body, status, response content type, response body (as JSON when it parses, else text, at most 1 MiB each), elapsed time, or the error type of a failed request.
- Never written: request and response headers (the `Authorization` value, the middleware JWT, the webhook secrets and the Trendyol GO executor included), the body of a form request (the Yemeksepeti login with the plugin password), and the values of `access_token`, `refresh_token` and `id_token` in a JSON body.
- A refused webhook request (switch off, wrong token or secret, too large) is written without its body: the body is written only when the endpoint read it itself, so an anonymous caller cannot store data through the capture, and the endpoint's own size limit still applies.
- A Trendyol GO webhook event that belongs to no restaurant on Wasla is written without its body too: a seller's events come for all of its stores, and the others' customers are nobody's business here (WAS-175).
- Order data is written as it is: the files hold order customers' names, phones and addresses and order tokens, and are never committed.
- Retention: `ProviderCapture:RetentionDays`, 1 to 30, default 30 (the owner's choice). Today's folder and the days before it up to that count are kept; older day folders are deleted by `ProviderCaptureCleanupService` (Web, Api and Worker, at start and hourly) and at most hourly while writing. Nothing else in the folder is touched.
- It never changes or fails an exchange. A webhook request body is buffered in memory (up to 1 MiB, above the receivers' own limits), so order data is not spilled to a temporary file; the answer is collected in memory and sent on unchanged, and the file is written after the answer has been sent. Each file is written under a temporary `.partial` name and renamed to `.json` once complete, so a `.json` file in the folder is never half written. The capture runs first in the Api pipeline (`WaslaApiPipeline`), so the in-process test host runs it in the same place. A file that cannot be written is logged as a warning with the error type only.
- Settings: Real mode only; in Mock mode nothing is written. A retention outside 1 to 30 or an invalid folder stops the hosts at startup. A relative folder is taken from the working directory; on the VDS that is each service's log folder, the only place a service may write.
- Volume: every Worker poll of Trendyol GO is one file, so a day's folder can hold many files; the day folders keep it navigable. File counts and sizes on the VDS are not measured yet.

**Adding a provider.** A future real provider (for example Migros Yemek or Tıkla Gelsin) must register through `AddProviderHttpClient` with its own constant name:

1. Configure its base address and timeout in that one call.
2. Use `AddTypedClient<IFoodPlatformClient, TImplementation>()` or `CreateClient(name)`.
3. Do not call `AddHttpClient<IFoodPlatformClient, X>()` or `ConfigureHttpClient` for it, and do not put credentials in `DefaultRequestHeaders`.

#### Primary handler

`IHttpClientFactory` pools handlers, and every tenant shares them. The Yemeksepeti client is a singleton that keeps one `HttpClient`, and Trendyol GO typed clients resolved in different scopes reuse the same pooled handler. A pooled handler therefore holds no tenant or connection state.

**Explicit handler.** Each provider's primary handler is an explicitly constructed `SocketsHttpHandler`, so the handler type does not depend on the factory default. On .NET 8 that default is `HttpClientHandler`, which uses a `SocketsHttpHandler` internally. On .NET 9 and later the default is `SocketsHttpHandler`, and the WAS-95 helper accepted only `HttpClientHandler`. Except for the two settings below, the defaults are the same ones the .NET 8 `HttpClientHandler` uses:

- The system proxy.
- Standard certificate validation, with no revocation check.
- No decompression and no connection limit.
- Pooled connections that live as long as the handler.

The factory replaces the Trendyol GO handler every two minutes (the default handler lifetime). The Yemeksepeti singleton keeps the handler it got at startup, and with it its pooled connections, for the life of the process. That predates WAS-97.

**Settings.**

- **No cookies** (`UseCookies = false`). A `Set-Cookie` in a provider response is ignored, and no `Cookie` header is sent. Turn cookies on for a provider only if it requires them, and then only with a handler and cookie store owned by one connection.
- **No redirects** (`AllowAutoRedirect = false`). A 3xx response fails the request like any other non-2xx status (`ProviderRequestException`), with or without a `Location` header. The Worker's fetch retry treats it like any other HTTP failure and calls the original endpoint again. A redirected Yemeksepeti token response is a failed token request and never enters the token cache. Do not follow redirects manually or add an allowlist without a verified provider requirement. A followed 307 or 308 re-sends the request body, which for the Yemeksepeti token request holds the client secret.
- **Credentials per request.** Trendyol GO Basic credentials and `x-executor-user`, and the Yemeksepeti bearer token and token form, are set on each request. Do not put tenant credentials in `DefaultRequestHeaders` or in the client configuration.

**Guard.** `ProviderPrimaryHandlerGuard` is an `IHttpMessageHandlerBuilderFilter` inserted first in the filter list, so it runs after every other handler configuration and filter. It sets both settings again on whatever primary handler it finds. A later `ConfigurePrimaryHttpMessageHandler(...)` for a provider name, or a later filter that replaces the primary handler, therefore cannot turn cookies or redirects back on. A primary handler that is neither `SocketsHttpHandler` nor `HttpClientHandler` fails that client when it is created, with a message that names the client and the handler type.

#### Logging

- **Header values.** The factory's request logging redacts every header value of a provider client (`HttpClientFactoryOptions.ShouldRedactHeaderValue`, applied as a post-configuration so a later `RedactLoggedHeaders` cannot narrow it). At Trace, request and response headers appear as `Authorization: *`, `x-executor-user: *`, `Set-Cookie: *` and so on. This covers Basic credentials, bearer tokens, cookies, `x-executor-user`, `x-agentname`, the supplier id in `User-Agent`, and any header a provider adds later.
- **Redaction does not depend on log level.** Web, Api and Worker ship with `System.Net.Http.HttpClient` at Warning, and the redaction also holds when an operator lowers it to Trace.
- **Request URIs.** At Information the factory logs the method, request URI and status, and the client logs status codes and durations. Request URIs include supplier, store, chain and vendor ids and the query string. They carry no credentials; the token request's credentials are in its form body.
- **Bodies.** The factory does not log request or response bodies, and the provider clients do not log or throw response bodies or credentials (`ProviderFailureLoggingTests`). There is therefore no body redaction, because no body is logged.
- **Custom loggers.** A custom `IHttpClientLogger` added for a provider client must honour the same rule.

#### Tests that protect the contract

All of these resolve clients from the production Real-mode registration (`AddWaslaInfrastructure`) and call loopback fake providers with synthetic credentials.

- `ProviderCookieIsolationTests` (WAS-95): no cookie replay across connections, scopes or concurrent requests. Every provider primary handler is a `SocketsHttpHandler` with cookies and redirects off.
- `ProviderRedirectTests` (WAS-95, WAS-97):
  - 301, 302, 303, 307 and 308, both cross-origin and same-origin, fail every operation, and the redirect target receives nothing.
  - A missing or malformed `Location` fails the same way, with no follow-up request.
  - A redirected token response is never cached.
- `ProviderHttpClientRegistrationTests` (WAS-97):
  - Each provider has its own name, origin, handler pool and credentials, across sequential, scoped and overlapping calls.
  - Another provider on `IFoodPlatformClient`, registered either way, cannot take over Trendyol GO or Yemeksepeti configuration.
  - Duplicate names and foreign configuration fail.
  - Later handler overrides (named, `ConfigureHttpClientDefaults`, a later filter) cannot re-enable cookies or redirects, and an unsupported handler type fails.
  - The Web, Api and Worker sources do not compose HTTP clients themselves. This is a source check, because starting the real hosts in a test needs their master key, Data Protection folder and log files.
  - No source project outside `src/Wasla.Integrations` registers a provider client, calls the provider HTTP registration or registers the Trendyol GO rate limiter, and `AddWaslaInfrastructure` calls `AddWaslaIntegrations` (WAS-233).
- `ProviderHttpLoggingTests` (WAS-97): with every category at Trace, no canary credential, token, cookie, provider header value or body appears in any log message, structured property, exception or scope.

#### Framework upgrades

After changing the target framework or the `Microsoft.Extensions.Http` version:

1. Run the four test classes above on the new framework.
2. Check that the factory still applies filters with the first registered filter outermost, which the guard relies on.
3. Check that `HttpClientFactoryOptions.HttpClientActions` and `ShouldRedactHeaderValue` still behave as described here.
4. Check whether the new framework logs headers, URIs (including query strings) or bodies differently, and update the Logging section to match.

Whether either real provider sets cookies or sends redirects is not confirmed (WAS-70). These rules are verified against a fake provider only.

## `IFoodPlatformClient`

Source: `src/Wasla.Integrations/Platform/IFoodPlatformClient.cs`.

Capabilities on the interface:

- `FetchOrdersAsync(connection, window, ct)` — used by Worker sync; returns every page of one fetch or throws
- `MaxFetchWindow` — the longest window the client requests in one fetch (Trendyol GO: 1 hour), or null when the client ignores the window (Yemeksepeti, mock clients)
- Lifecycle: `AcceptOrderAsync`, `MarkInvoicedAsync`, `MarkShippedAsync`, `MarkDeliveredAsync` (each with the order's external id), `RejectOrderAsync` (with the order's `ProviderOrderReference`, so each client derives its own item ids from the stored payload, and the operator's reason already checked by Orders against the platform's `ProviderRejectReasons`; null for a platform without reasons). `MarkInvoicedAsync` (WAS-338) and `MarkDeliveredAsync` (WAS-320) also have a `ProviderOrderReference` overload, which Orders uses; its default calls the id-only one, and only Yemeksepeti overrides it. `RemoveItemsAsync` (WAS-375) takes products out of an order: [Trendyol GO](#trendyol-go-partial-cancellation-was-375), [Yemeksepeti](yemeksepeti-direct.md#taking-products-out-of-an-order-was-375)

### Client inputs and credentials

No operation takes an Orders persistence entity (WAS-231). The inputs are in `src/Wasla.Integrations/Platform/`:

- `ProviderConnectionContext`: the connection's id, platform, `StoreId`, `SupplierId`, `ExecutorEmail` and `IsActive`, and `Credentials`, an `IProviderCredentialSource`. It holds no credential and no stored (encrypted) form of one. Its text form names only the connection id and platform.
- `ProviderOrderReference` (reject, and Yemeksepeti accept and handover): the provider's order id and the provider payload stored for the order at its last sync. Its text form names only the order id. `AcceptOrderAsync` and `MarkDeliveredAsync` have an overload that takes it; its default calls the id-only call, and only Yemeksepeti overrides it.
- `IProviderCredentialSource.GetCredentialsAsync` returns `ProviderCredentials`: the API key and secret (for Yemeksepeti, Wasla's Delivery Hero plugin username and password), resolved again on every call. Its text form shows neither value.

Orders builds the context with `PlatformConnectionProviderContext.ToProviderContext` (`src/Wasla.Infrastructure/Platform/`) from the connection an operation loaded: once per connection in a sync pass, and once per order action. The source decrypts the stored credentials captured at that point through `ISecretManager`, on every call, keeps nothing it decrypted and never reads the database. A credential edit saved while an operation runs is therefore used from the next operation that loads the connection. A Yemeksepeti connection is the exception (WAS-328): its source is Wasla's plugin username and password from the server's configuration (`YemeksepetiPluginCredentialSource`, `Platform:Yemeksepeti:PluginUsername` and `PluginPassword`), and its stored columns are never read. When the clients resolve credentials:

- Trendyol GO: for every request, each page of a fetch and each action, after the API routing check (`ITrendyolGoApiRouter`, below).
- Yemeksepeti: once per accept, reject or handover, after the order type and callback address checks and before the token cache lookup. The client computes the token cache key from the resolved pair. A fetch resolves nothing: orders are pushed.
- Mock clients: once per completed fetch, discarded. Never for actions. For a Yemeksepeti connection that is the server's plugin credentials, so nothing stored is decrypted.

`ProviderCredentialResolutionTests` and `ProviderConnectionContextTests` cover these rules against loopback fakes; they prove nothing about a real provider.

### What provider code depends on

Provider code is the `Wasla.Integrations` library ([Provider library](#provider-library-waslaintegrations)). It references no Wasla project, so it uses no Orders type: no `IOrderStatusMapper` or `OrderStatus`, nothing from the `Wasla.Application.Orders` namespaces such as `OrderRejectReasons`, and nothing from `Wasla.Infrastructure.Sync` such as `OrderIngestion` (WAS-232). The project references and the compiled assembly are checked (`IntegrationsReferenceDirectionTests`, `IntegrationsIndependenceTests`). These checks replace the WAS-232 method-body scan of the provider namespaces inside Infrastructure. The Orders code that works with provider code stays in Infrastructure: `DefaultOrderStatusMapper`, `PlatformConnectionProviderContext`, `ProviderIdentifier`, and the webhook pilot's options, validation, inbox, processor, inspection and integrator registration.

- **Trendyol GO API routing.** The client asks `ITrendyolGoApiRouter`, the library's interface, which API a connection talks to. It asks before every request and before it reads the connection's credentials. A router that throws refuses the connection: no credential is read and no request is sent. The library's default, `TrendyolGoDeploymentApiRouter`, sends every connection to `Platform:TrendyolGo:BaseUrl`. Orders replaces it with `TrendyolGoMealWebhookPilotApiRouter` (`src/Wasla.Infrastructure/Platform/TrendyolGo/Webhooks/`), which `AddTrendyolGoMealWebhookPilotOptions` registers with the pilot's options. It applies `TrendyolGoMealWebhookPilotOptions.ProviderApiFor`:
  - the test shop's one connection goes to exactly the stage API;
  - a pilot connection that no longer matches its seller, store or active state is refused;
  - every other connection keeps the deployment's API.

  `TrendyolGoPilotApiRoutingTests` test the rule on the client. `TrendyolGoPilotApiRoutingCompositionTests` test it through `AddWaslaInfrastructure` in Real mode, for the order calls and the branch calls (WAS-270), counting credential reads and requests.
- **Statuses.** The Trendyol GO package statuses Wasla recognizes, their spellings and the comparison rule are in one place, `TrendyolGoPackageStatus` (`src/Wasla.Integrations/Platform/TrendyolGo/`): a status is trimmed and compared case-sensitively, `Returned` matches in any casing, and a missing or blank status is neither recognized nor unknown. The client maps no status. It builds its `packageStatuses` filter from the documented statuses there and warns about a status the list does not recognize (`TrendyolGoUnknownStatusWarningTests`). `DefaultOrderStatusMapper` recognizes statuses through the same list and keeps the order status each one means; a status added to the list fails `DefaultOrderStatusMapperTests` until the mapper maps it.
- **Identifiers.** Seller, supplier and store ids are compared by one helper, `ProviderIdentifier` (`src/Wasla.Infrastructure/Platform/`). Ingestion's connection check, the stage API routing and the routes of webhook events use it.
- **Mock clients.** They implement `IMockFoodPlatformClient`, which tenant operational health uses to report a platform's client as Mock.

Yemeksepeti's real client accepts, rejects and reports a pickup's handover (`order_picked_up`, WAS-320) through the Delivery Hero middleware's order status update, at the callback address stored with each order ([yemeksepeti-direct.md](yemeksepeti-direct.md#accept-and-reject-waslaintegrations)). The same `order_picked_up` reports that the restaurant's own courier left (`MarkShippedAsync`, WAS-319); there is no delivered report. Mark ready sends `preparation-completed` for a Delivery Hero rider's order only (WAS-338, [yemeksepeti-direct.md](yemeksepeti-direct.md#mark-ready-was-338)). A Yemeksepeti reject needs one of Wasla's five documented reasons. The mock clients set the provider's cancelled status on reject (Trendyol GO `UnSupplied`, Yemeksepeti `CANCELLED`) and read nothing else from the order or the reason.

### Trendyol GO reject

`TrendyolGoFoodPlatformClient.RejectOrderAsync` uses the documented "Sipariş İptali" call (developers.tgoapps.com, Yemek > Sipariş Entegrasyonu, checked 2026-11-03):

`PUT /integrator/order/meal/suppliers/{supplierId}/packages/unsupplied` with `{ "packageId": "<package id>", "itemIdList": ["<packageItemId>", …], "reasonId": <operator's reason> }`

- **Reason.** The operator chooses it in the reject dialog; nothing is preselected and there is no default. Wasla offers the documented restaurant reasons for sellers whose orders the platform's couriers deliver: 621 supply problem ("Tedarik problemi"), 622 store closed ("Mağaza kapalı"), 623 store cannot prepare the order ("Mağaza siparişi hazırlayamıyor"), 627 order confusion ("Sipariş karışıklığı"). 624 (high load / no courier) and 626 (outside the area) are documented only for sellers with their own couriers, which Wasla does not support, so they are not offered and are refused. Other cancellation codes in "Paket Modelleri" are reported by the provider and must not be sent. The provider's list is `ProviderRejectReasons` (`src/Wasla.Integrations/Platform/`); the client checks a reason against it before building the request. The operator's list, with the label keys and the checks, is `OrderRejectReasons` in Application. Application does not reference the provider library, because Print Bridge builds on Application, so Orders keeps its own copy of the ids. `OrderRejectReasonParityTests` requires the two lists to be equal for every platform (WAS-233). Before WAS-233, `OrderRejectReasons` read `ProviderRejectReasons` directly. `OrderActionService` checks the reason before the provider call, and the client checks it again before building the request. Labels are localized (`Orders.RejectReason.TrendyolYemek.<id>`) in Turkish, English, Arabic and Russian.
- **Item ids.** A full cancellation lists all the package item ids the packages call returned (`lines[].items[].packageItemId`, strings); a subset is a partial cancellation. Never `lineItemId`, a product id or a Wasla row id. `OrderItem` keeps no provider item id (the line id built during mapping is not stored), so `OrderActionService` passes `Order.RawPayloadJson`, the package stored at the last sync, in the `ProviderOrderReference`, and the client reads them from it. Orders created through the webhook pilot are ingested through the same polling read, so their payload has the same shape.
- **Items already cancelled.** An item the package reports with `isCancelled: true` is listed too, as the documentation's "all of the package item ids" says. Whether the provider accepts an id that is already cancelled is not documented and not verified. If it refuses, the reject fails with `Orders.RejectFailed` and the order stays `New`; the operator then rejects it on the provider's panel. Wasla never sends a subset and records the whole order as cancelled.
- **Refusal before any request.** A stored payload that is missing, unreadable or belongs to another package; a package without lines; a line that is null or has a missing, null or empty item list; a null item; or an item without an id (missing, null or blank) fails the reject with no request. The ids that remain are never sent on their own: that would cancel part of the order while Wasla records the whole order as cancelled.
- **After the accept (WAS-302).** The same call, with every unit, [cancels an accepted order](../orders/lifecycle.md#cancelling-an-accepted-order-was-302). The documentation does not state that the platform takes it then. The stage API did for a `Created`, a `Picking` and an `Invoiced` package (2026-12-27, test orders); it was never seen with a real order.
- **History.** The request first carried an empty `itemIdList` and `reasonId` 0; the stage API answered HTTP 400 to it twice on 2026-11-03, and production rejects had the same body.
- **Verification.** `TrendyolGoRejectRequestTests` fetch a documented-shape page with the real client, store its payload on an order and check the exact body for each supported reason; they check that missing and unsupported reasons and every malformed package send nothing, and that a provider refusal fails. `LiveScreenOperationalRegressionTests` and `OrderRejectReasonWebTests` cover the reason check in `OrderActionService` and through the real Web pipeline (tenant boundary, antiforgery, roles, other platforms); `OrderRejectReasonBrowserTests` cover the dialog in a real browser. None of these prove the provider accepts the body; the check on the stage API (tgo-test tenant) is still open.

### Trendyol GO pages larger than the first buffer

The client reads a page of orders while it arrives. Above 16 KB, about six orders, a JSON converter sees an unfinished page, so it passes over an unexpected value with `TrySkip` (`PassOver`), never with `Skip`: that one throws and fails the whole page, which stops every new order and status change of the connection (stage API, 2026-12-28). A new tolerant field needs a row in `TrendyolGoLargePageTests`.

### Trendyol GO preparation time (WAS-356)

The accept (`PUT …/packages/picked`) carries `preparationTime`, documented as the minutes to prepare the package, without a limit. Wasla sends [the restaurant's setting](../orders/lifecycle.md#preparation-time-sent-with-an-accept-was-356), 20 while none is chosen.

- **Seen on the stage API (2026-12-27):** 0 and 20 were both accepted, and the package returns the value that was sent. `eta` did not change. Both were own-courier orders.
- **Not known:** whether the value moves the platform courier's arrival or the customer's estimate, so the settings page promises neither.
- **Why not 0:** in stores moved to Uber Eats, Uber can set `Invoiced` ("ready") itself from the preparation time ([provider-webhooks.md](provider-webhooks.md)). What it does with 0 is not documented.

### Trendyol GO step times

"Ready", "courier left" and "delivered" carry the time of the step as `actualDate`. Trendyol GO refuses one that is ahead of its own clock with HTTP 400 `actualDate.invalid` (stage API, 2026-12-28; the sending clock was 0.45 s ahead). Wasla sends it 2 seconds in the past (`TrendyolGoFoodPlatformClient.ActualDateMargin`), so a server clock that runs slightly ahead does not fail the step. A time before the accept was taken.

### Trendyol GO partial cancellation (WAS-375)

`RemoveItemsAsync` takes single units out of an order through the call of the reject above, with a subset of the package item ids and always reason 621 (supply problem), the only documented restaurant reason that means "sold out". The rules and the states are in [lifecycle.md](../orders/lifecycle.md#taking-a-sold-out-product-out-of-an-order-was-375).

- **Which ids.** One id is one unit. The client finds the chosen line among the stored package's lines that still have a unit that is not cancelled, the same lines `MapToExternalOrderDto` returns, checks its name and number of units, and takes the line's last units. Cancelled units are never listed.
- **Refusal before any request.** No readable stored package, another name or number of units, a unit without an id, nothing chosen, or nothing left.
- **What the stage API did (2026-12-27).** It took a subset for a `Created`, a `Picking` and an `Invoiced` package: HTTP 200 with an empty body. The package is closed as `UnSupplied` as a whole, with its total unchanged and only the removed units `isCancelled`. Within a second a **new package** goes on with the rest: another id, other `packageItemId`s, another creation date and a lower total, but the same `orderNumber`, `orderCode` and `lineItemId` per unit. It always starts as `Created`, with preparation time 0, whatever the old package's status was. A second removal gives a third package. Taking out every unit closes the package and opens none.
- **One place for it.** `TrendyolGoReplacedPackages` tells a package that was replaced from one that was cancelled, and says whether a new package goes on with a real part of an earlier one: every unit of it, by `lineItemId`, and at least one missing. The order number alone never joins two packages. If stores that moved to Uber Eats behave otherwise, this is the class to change.
- **In the DTO.** `ProviderOrderNumber` and `IsReplacedPackage`. Which order takes the new package is the ingestion's decision ([lifecycle.md](../orders/lifecycle.md#the-order-goes-on-in-a-new-package)).
- **Answers.** The documentation (read 2026-12-27) says of HTTP 400 that the request has to be sent again and of 403 that the package is not the supplier's. Requests that got no usable answer are [looked up first](../orders/lifecycle.md#no-usable-answer).
- Seen on the stage API only, with test orders. Production, and a store that moved to Uber Eats, were not tried.

## Branch and menu capability (WAS-266)

The provider side of branch and menu management. The decision record, [platform-store-management.md](platform-store-management.md), owns the rules that use it: commands, read-back, the Unknown window and the connection lock. Source: `src/Wasla.Integrations/Platform/StoreMenu/` and `src/Wasla.Integrations/Platform/TrendyolGo/TrendyolGoStoreMenuTransport.cs`.

**Contracts.** Two optional capabilities, separate from `IFoodPlatformClient`, which is unchanged. A platform supports one when a client for it is registered. Both take a `ProviderConnectionContext` and work only on the connection's own store.

- `IPlatformStoreClient`: `ReadBranchAsync` (status and weekly working hours) and `SetBranchStatusAsync` (`Open` or `Closed`). Since WAS-334 also `ClosingTakesDetails` and `CloseBranchAsync`, both with a default: a platform whose close takes a reason and a duration (Yemeksepeti) reports them in `PlatformBranch.Availability` and closes through `CloseBranchAsync`; every other platform keeps its plain close.
- `IPlatformMenuClient`: `ReadMenuAsync` (sections, products, ingredients and modifier groups with their status) and `SetProductSaleStatusAsync` (`Active` or `Passive`, by the product id a menu read returned).

The DTOs (`PlatformBranch`, `PlatformWeeklyHours`, `PlatformMenu` and its entries) are product-neutral and name no platform field. Entries refer to each other by id. Sections, ingredients and modifiers are read only. A status the client does not recognize reads as `Unknown`, never as open, closed, active or passive.

WAS-271 added optional fields to the menu entries, after the existing ones, each null by default:

| Entry | Field |
|---|---|
| `PlatformMenuSection` | `Position` |
| `PlatformMenuProduct` | `Description`, `Price` (the selling price), `ExtraIngredientIds` |
| `PlatformMenuModifierGroup` | `Min`, `Max` |
| `PlatformMenuModifierOption` | `Price` (the option's price inside its group) |

- **Null means not reported.** A null field means the platform did not report it, never 0. Only a reported price of exactly 0 is a free option.
- **The 0 TL rule.** Trendyol GO requires a modifier group with `min: 1` to keep at least one active option priced 0 TL. These fields let the menu screen (WAS-274) warn before a product write would break that rule.
  - **On Stage (B3, WAS-276, 2026-12-06):** taking the last active 0 TL option of such a group off sale was accepted (200). Within seconds the platform also took off sale the product that offers the group. Putting the option back on sale put that product back on sale too, without a write for it.
  - This is not verified in production.
- **Read only.** These fields serve display and that warning only. Wasla writes no modifier or ingredient. A product's selling price is written only through the price capability below (WAS-295), and `PlatformMenuProduct.Price` is the read that verifies it.

**Results.** Every call returns a `PlatformCallResult` (a read adds its value) with an outcome, a failure detail and the HTTP status. It carries no provider text or body. A client throws only before anything is sent.

| Answer | Outcome | Note |
|---|---|---|
| 2xx | `Succeeded` | For a write, not proof: only a read-back is |
| 401, 403 | `AuthFailed` | |
| 404 declared as plain text (`text/plain`) | `NotSupported` | Trendyol GO stores moved by the Uber Eats migration. The body is never read as JSON |
| Any other 404 (JSON, HTML, no content type) | `Rejected` | The body is not read |
| 409 | `Conflict` | |
| 429 | `Throttled` | Not repeated |
| 400 and any other 4xx | `Rejected` | |
| 5xx, any other status, timeout, dropped connection | `Unknown` | After a write the provider may have applied the change |
| 2xx read whose body cannot be read | `Unknown` (`UnreadableResponse`) | |
| Branch lookup without the connection's store | `Unknown` (`StoreNotFound`) | Never open or closed |

A write is sent once. Its cancellation token stops only the wait before sending; the request itself is sent without it, so a caller that stops cannot cut it off half-way, and `Platform:TrendyolGo:RequestTimeout` bounds it.

**Trendyol GO request path.** `TrendyolGoStoreMenuTransport` is a Real-mode singleton. The Trendyol GO branch client (WAS-270) and menu client (WAS-271) send through it:

- It uses the Trendyol GO named client, `ITrendyolGoApiRouter` and the same headers and credential rule as the order calls (`TrendyolGoRequests`, shared with `TrendyolGoFoodPlatformClient`). A path outside `/integrator/store/meal/` and `/integrator/product/meal/` is refused before anything is sent, before a permit is taken and before credentials are read. So is a path with a segment that URI resolution or the server could turn into another path: a `.` or `..` segment, also percent-encoded (`%2e`), a backslash, or an encoded slash or backslash (`%2f`, `%5c`). The query is not checked.
- It owns one `TrendyolRequestRateLimiter` per endpoint family (`/store/meal`, `/product/meal`), apart from the package limiter. Each allows 40 requests per rolling 10 seconds until WAS-239 is answered. A 429 defers only its own family, for `Retry-After` bounded to at most 60 seconds, or 10 seconds without one. Package polling is never paused by it.
- Its warnings carry the provider, operation, connection id, family, status, outcome and duration. They never carry a body, a header value or an exception message.

**Trendyol GO branch client (WAS-270).** `TrendyolGoStoreClient` (`src/Wasla.Integrations/Platform/TrendyolGo/`) sends through the request path above, so its calls use only the `/store/meal` limiter. Documentation read 2026-11-29 ("Restoranların Bilgilerinin Alınması", "Restoranın Çalışma Durumunu Güncellemesi"); the list shape was confirmed on Stage by E1 (WAS-262).

- **Ids.** Every store call needs the connection's own `SupplierId` and `StoreId`. The order calls' fallback, which uses the store id when the supplier id is empty, is not used: the status call names both ids, so a connection without a supplier id throws before anything is sent. Ids are escaped into the path; an id the request path refuses (above) sends nothing.
- **Read.** `GET /integrator/store/meal/suppliers/{supplierId}/stores?page={n}&size=50`. The answer is `restaurants[]` with `totalPages` and `totalElements`. A lookup reads from `page=0`, the page E1 read, and stops at the page that holds the connection's store, at the last page (`totalPages`; without it, at a page shorter than 50), at an empty page, or after 20 pages ([Branch lookup](platform-store-management.md#branch-lookup)). The store is the restaurant whose `id` (a JSON number, or a string) equals the connection's `StoreId`. The supplier's other restaurants are never reported or written. A lookup without it is `StoreNotFound`, logged as a warning with the pages read and why it ended. A page that fails ends the lookup with that page's result; nothing is repeated. A lookup is one read however many pages it takes.
- **Status.** `workingStatus` `OPEN` or `CLOSED` (trimmed, case-sensitive) is open or closed. Any other value, or none, is `Unknown` and logged as a warning that names the value only when it is a short enum-like token.
- **Working hours,** for display only: `workingHours[]` with `dayOfWeek` (`MONDAY` to `SUNDAY`), `openingTime` and `closingTime` (`HH:mm:ss` or `HH:mm`). Empty or missing is "none reported", as on Stage. One entry in another shape makes the whole schedule unknown (null) with a warning, because a partial week would show a missing day as closed. Nothing writes working hours.
- **Write.** `PUT /integrator/store/meal/suppliers/{supplierId}/stores/{storeId}/status` with `{"status":"OPEN"}` or `{"status":"CLOSED"}`, sent once. On Stage a 200 took effect up to 10 seconds later, as did the menu client's product write (A3 WAS-275, B3 WAS-276, WAS-280; [Stage results](platform-store-management.md#stage-results-a3-b3-was-280)).
- **Found before the first write.** The client remembers, per process, which connection, supplier and store a lookup found (only that, never provider data). A write for one it has not found first runs a lookup. If that lookup does not succeed, no write is sent and the lookup's result is returned, so `StoreNotFound` or a failed list read on a write result means nothing was written. A lookup that no longer finds the store forgets it. In the normal flow the branch screen's read has already found it, and the write sends only the `PUT`.

**Trendyol GO menu client (WAS-271).** `TrendyolGoMenuClient` implements `IPlatformMenuClient`. Real mode registers it as a singleton, and Mock mode keeps the mock. Calls, from the Trendyol GO documentation ("Menülerin Alınması" and "Ürünleri Satışa Açma/Kapama İşlemleri", read 2026-12-01):

| Use | Call |
|---|---|
| Read | `GET /integrator/product/meal/suppliers/{supplierId}/stores/{storeId}/products`. One answer; no paging is documented |
| Write | `PUT /integrator/product/meal/suppliers/{supplierId}/stores/{storeId}/products/{productId}/status` with `{"status":"ACTIVE"}` or `{"status":"PASSIVE"}` |

- **Path.** `supplierId` follows the order calls' rule (`SupplierId`, else `StoreId`), and `storeId` is the connection's `StoreId`. The ids are escaped.
- **Thrown before anything is sent.** The client throws for a connection of another platform, a blank `StoreId`, a status other than `Active` or `Passive`, and a product id that is blank or would leave its path segment. It reads no credential in those cases.
- **What the read takes from the answer.**
  - **Sections:** `id`, `name`, `position`, `status` and the product ids. The ids come from `sections[].products[].id`, ordered by `position`.
  - **Products:** `id`, `name`, `description`, `sellingPrice`, `status`, the `ingredients` and `extraIngredients` id lists, and the modifier group ids ordered by `position`. The client does not read `originalPrice`, which is always null on stores moved by the Uber Eats migration. It does not read `storePrice` either.
  - **Ingredients:** `id`, `name` and `status`.
  - **Modifier groups:** `id`, `name`, `min`, `max` and `modifierProducts`.
- **Modifier options.** A modifier option is `modifierProducts[]`, which has only `id`, `position` and `price`. Its id is taken as a product id, so the option takes that product's name and sale status. It is `Unknown` and logged when the menu does not list the product.
  - This is inferred from the documented 0 TL rule, which speaks of active products inside a modifier group.
  - The documentation's own example lists an option whose product it does not show.
  - On Stage (B3, WAS-276) the test menu's options were menu products, and setting each option's sale status by its id worked. This one menu is consistent with the inference ([Stage results](platform-store-management.md#stage-results-a3-b3-was-280), finding 8).
- **Ordering.** Lists are ordered by `position`. Entries without one come last, in the answer's order. Which entries `extraIngredients` refers to is not documented, so the ids are passed on as given.
- **Ids.** The documentation shows ids as JSON numbers. The client keeps a whole number as its exact digits and a string as it is. Any other value makes the answer unreadable.
- **Entries without an id.** An entry or reference without an id is left out and logged as a warning with a count.
- **Status.** `ACTIVE` and `PASSIVE` are compared ignoring case. Any other value is `Unknown`. A missing status is also `Unknown` for products, sections and ingredients, where the documentation shows one. Either case is logged as one warning per read, with counts per kind and at most five unrecognized values; a value that does not look like an enum name is written as `(other)`. A modifier group has no documented status, so a missing one is `Unknown` without a log entry.
- **Unreadable answer.** An answer without `products` or `sections` is `Unknown` (`UnreadableResponse`), never an empty menu.
- **Classification.** The transport classifies the answers.
  - 409 is `Conflict`.
  - 400 is `Rejected` until E4 settles whether a concurrent change returns 400.
  - A plain-text 404 is `NotSupported`.
  - The JSON 404 that the error page documents for stores moved by the Uber Eats migration (`store.notfound.error`) is `Rejected`.
- **Limiter.** Every menu call takes a permit from the `/product/meal` family limiter, never the store family's or the package limiter's.

**Trendyol GO price client (WAS-295).** `TrendyolGoPriceClient` implements `IPlatformProductPriceClient`, an optional capability apart from the menu client. Real mode registers it as a singleton. Calls, from the Trendyol GO documentation ("Ürün Fiyat Güncellenmesi" and "Toplu İşlem Kontrolü", read 2026-12-12) and the shape Stage S-P1 sent and read on 2026-12-13:

- **Write.** `POST /integrator/product/meal/suppliers/{supplierId}/products/price` with exactly one item: `{"items":[{"restaurantId":<StoreId>,"productId":<id>,"sellingPrice":<price>}]}`.
  - Without `restaurantId` the provider applies the price to every restaurant of the supplier. The client builds no body without it: `restaurantId` is always the connection's own `StoreId`, written as a JSON number from its digits.
  - It throws before sending when the connection has no `SupplierId` (no fallback to the store id), when `StoreId` or the product id is not a whole number of at most 18 digits, or when the price is not above 0 with at most two decimals. `sellingPrice` is written with two decimals (`261.00`).
  - A 2xx is acceptance only: the provider queues the change. The answer's `batchRequestId` is the request id (`PlatformPriceSubmission.RequestId`). An answer without a usable one (missing, longer than 128 characters, or with characters other than letters, digits, `-` and `_`) is a success without a request id, logged as a warning. The write's other answers are classified as for the other writes.
- **Report.** `GET /integrator/product/meal/suppliers/{supplierId}/batch-requests/{batchRequestId}`, readable for four hours. The client maps `status` (`COMPLETED`, `IN_PROGRESS`, anything else `Unknown`) and the item of this product on this store (`items[].requestItem` names the product and restaurant directly or under `request`; an item without a restaurant counts as this store's): `SUCCESS` is `Succeeded`, `FAILED` is `Failed`, no item is `Missing`, anything else `Unknown`. `failureReasons` is counted, never kept or logged. An unrecognized value is logged as one warning.
- **Limiter.** Both calls take a permit from the `/product/meal` family limiter.

**Yemeksepeti branch client (WAS-334).** `YemeksepetiStoreClient` (`src/Wasla.Integrations/Platform/Yemeksepeti/`) reads and sets the restaurant's availability at the Delivery Hero POS middleware (`middlewareExternalApi.yaml`, "Availability Status GET/PUT", read 2026-12-22; the contract research is WAS-284 and `docs/integrations/yemeksepeti-store-menu.md`). Real mode does not register it until Delivery Hero allows the availability calls and the owner approves the first real read, close and reopen (WAS-333); registering it is one `AddSingleton<IPlatformStoreClient, YemeksepetiStoreClient>()` line in `AddWaslaIntegrations` and a release. Until then no Yemeksepeti store request is sent ([platform-store-management.md](platform-store-management.md#yemeksepeti-branch-lane-was-334)).

- **Ids.** `chainCode` is the connection's `SupplierId`, `posVendorId` its `StoreId` (the Remote ID). A connection without either throws before anything is sent. The ids are escaped into the path.
- **Credentials and token.** Every call authorizes through `YemeksepetiFoodPlatformClient.AuthorizeAsync`, the path order status updates use ([Yemeksepeti middleware tokens](#yemeksepeti-middleware-tokens)), so a store call and an accept share one login and one cached token. A 401 or 403 discards the token. A refused login is `AuthFailed` (400, 401, 403) or `Unknown`, and nothing else is sent.
- **Read.** `GET /v2/chains/{chainCode}/remoteVendors/{posVendorId}/availability`. The answer must be an array with exactly one platform entry: none is `StoreNotFound`, several or another shape `UnreadableResponse`, each logged as a warning. A `204` ("not yet available") is read again at most twice, two seconds apart, inside the same read; still `204` is `Unknown`.
- **Status.** `OPEN` is open; `CLOSED`, `CLOSED_UNTIL` and `CLOSED_TODAY` are closed. `INACTIVE`, `UNKNOWN` and any other value are `Unknown`, logged as a warning that names the value only when it is a short enum-like token.
- **Availability.** `PlatformBranch.Availability` carries `changeable`, the closure's reason (`closedReason`, mapped to `PlatformBranchCloseReason`; a code Wasla has no name for is `Unrecognized`) and end (`closedUntil`), and what a close may use: the named reasons of `closingReasons`, and the durations `availabilityStates` and `closingMinutes` offer (`CLOSED` until reopened, `CLOSED_TODAY` for the day, `CLOSED_UNTIL` for each offered number of minutes, in ascending order). No name and no working hours are reported.
- **Write.** `PUT` on the same path, sent once with `CancellationToken.None`. A write reads first, for `platformKey` and `platformRestaurantId`. When that read fails, no `PUT` is sent and its result is returned, as the Trendyol GO client returns a failed lookup. When the read says `changeable` is not true, or does not offer the requested state, reason or minutes, the client throws and sends nothing. Open sends `availabilityState` `OPEN`; a close sends `CLOSED`, `CLOSED_TODAY` or `CLOSED_UNTIL` with `closedReason` and, for `CLOSED_UNTIL`, `closingMinutes`. A plain `SetBranchStatusAsync(Closed)` throws before anything is sent.
- **Classification.** 2xx succeeds, 401 and 403 are `AuthFailed`, 409 `Conflict`, 429 `Throttled` (its limiter defers by `Retry-After`), every other 4xx `Rejected`, 5xx and anything else `Unknown`. A response body is read only for a successful read and never logged.
- **Limiter.** Its own instance of the rolling-window limiter (`TrendyolRequestRateLimiter`, 40 requests per 10 seconds), so it never shares a budget with Trendyol GO. The middleware documents no limit.

**Mock clients.** `MockYemeksepetiStoreClient` (WAS-334) starts open, offers six reasons and five durations on every read, applies a close or an open at once, needs no chain code, and opens a timed close again once its time has passed. A plain close, or a close it did not offer, throws. `MockTrendyolYemekStoreClient` and `MockTrendyolYemekMenuClient` keep branch and product state in memory per connection and store. `MockTrendyolYemekMenuClient` is also the mock price client: one instance serves both interfaces, a price write for a product of the menu is accepted with a new request id and applied at once (its report reads completed and succeeded), and one for any other id is accepted and its report reads the item failed. A read after a write returns the written value. A branch starts open. The menu is the mock order generator's demo menu: the offal soups start passive, every other entry active. The mock menu leaves the WAS-271 fields null. The mocks send nothing and resolve no credentials. Their state lives in one process only, so Web and Worker each keep their own, and a restart resets it.

**Tests.** All of these use fake handlers and loopback servers only, and prove nothing about the provider contract:
- `TrendyolGoStoreMenuTransportTests`: classification, the path guard, write timeouts and dropped connections, plain-text 404, one attempt, family limiters, and the production Real-mode registration.
- `TrendyolGoStoreClientTests` (WAS-270): the documented request and body, the paged lookup, the supplier's other restaurants, unknown statuses, working hours, plain-text 404, the store family limiter, the lookup before the first write, and a configured stage base URL.
- `TrendyolGoMenuClientTests` (WAS-271): the documented request over loopback, the documented answer, statuses, ids, ordering, null prices, classification, the product-family limiter, and the refusals before sending.
- `TrendyolGoPriceClientTests` (WAS-295): the single-item body with the connection's store as `restaurantId` over loopback, two-decimal prices, the refusals before sending (store, supplier, product id, price), answers without a usable request id, classification, the report's mapping in both `requestItem` shapes, and the Mock composition.
- `TrendyolGoPilotApiRoutingCompositionTests`: the branch and menu calls follow the test shop's routing, and a configured stage base URL is used as is for menu calls.
- `YemeksepetiStoreClientTests` (WAS-334): over loopback, the path with the chain code and Remote ID, the bearer token, the entry's mapping, the `204` retries, zero or several entries, classification of the read and the write, the read before the write and its body, the refusals before sending (not changeable, not offered, plain close, no chain code), that the production Real-mode registration has no Yemeksepeti branch client, and that the client built from those services shares one login and token with an accept.
- `MockStoreMenuClientTests`.
- `ProviderHttpLoggingTests.StoreAndMenuLogs_AtTrace_ContainNoCredentialCookieOrBody`.
- The consumer tests.

## Platform connections

Stored in each tenant’s TenantDb (`PlatformConnection`).

### Identity

Each tenant may have at most one PlatformConnection per platform. StoreId is provider configuration, not part of connection uniqueness. Source: `PlatformConnectionService.CreateAsync` / `UpdateAsync` and unique index `IX_PlatformConnections_Platform`.

Implications:

- A second connection for the same platform is rejected even when `StoreId` differs.
- Deactivating a connection does not free that platform for a second row. The unique index is not filtered by `IsActive`.
- Removing a connection (the connection's edit page, Remove, then the confirmation; GitHub #72, moved from the list by WAS-321) deletes its row and stored credentials, which frees the platform: the same platform and store can be connected again as a new row with a new id. Orders, `SyncLogs` and `IntegrationErrors` are kept (none has a foreign key to the row; logs keep the removed id). Removal is by id in one statement, so a repeated or stale confirmation deletes nothing and says the connection no longer exists. The Worker loads connections on every pass, so a removed one is never polled again; one removed while its pass runs ends that pass without a failure record, and the tenant's other connections continue. Order actions on existing orders of that platform then fail as they do for an inactive connection, until the platform is connected again with the same store.
- `Platform` cannot be changed on an existing connection. An edit that posts a different platform is rejected and leaves the stored row unchanged.
- Different platforms may coexist on one tenant (one Trendyol connection and one Yemeksepeti connection).
- `StoreId` identifies this tenant's location in the provider. It is stored and sent to the provider. It does not model a second restaurant inside the tenant.
- Each order records the `StoreId` and `SupplierId` of the connection it was imported under (WAS-241). Changing them (after the first connection only by the Wasla team from a [store change request](store-change-requests.md), WAS-347), or connecting another store after a removal, does not move earlier orders to the new store: Wasla sends no action for those orders (`Orders.StoreNotConfirmed`). Replacing the credentials or the executor e-mail changes nothing for them. See [../orders/lifecycle.md](../orders/lifecycle.md#the-store-an-order-was-imported-under-was-241).
- A business with several restaurants uses a separate tenant per location. See [../architecture/tenancy.md](../architecture/tenancy.md).

### Credential field mapping (high level)

| Platform | Typical mapping |
|----------|-----------------|
| Trendyol GO | `SupplierId` or fallback `StoreId` → supplier id; encrypted API key/secret for Basic auth; optional `StoreId` query filter |
| Yemeksepeti | `StoreId` → the Remote ID Wasla generated for the restaurant (the receiver's routing check). No credential is stored: the Delivery Hero plugin username and password are Wasla's, in the server's secrets (WAS-328). `SupplierId` is not used. The connection is created by the restaurant's link or code, never by the generic form ([yemeksepeti-direct.md](yemeksepeti-direct.md#connecting-a-restaurant-was-328)) |

`SupplierId` holds at most 64 characters, the length of its column (`CreatePlatformConnectionCommandValidator.MaxSupplierIdLength`). The limit applies to the value as stored: trimmed, with a blank value stored as null. Create, from Web and Api, checks it through the create validator. An edit checks it in `PlatformConnectionService.UpdateAsync` before any field is written, so a refused edit leaves the row unchanged. Both refusals use `Validation.SupplierIdMaxLength`, and the Web create and edit forms limit the input to the same length.

`StoreId` holds at most 100 characters on create and edit; its column holds 128. An edit measures the value trimmed (`StoreChangeRequestRules.StoreIdMaxLength`): `UpdateAsync` refuses a longer one with `Validation.StoreIdMaxLength` before any field is written, and the Web edit form limits the input. A longer number stored earlier can be sent back unchanged, so its credentials stay editable. A locked store answers with the store lock first ([store-change-requests.md](store-change-requests.md)).

Never log decrypted secrets.

### Credentials in the tenant Web forms

Source: `PlatformConnectionsController` (Web), `PlatformConnectionService.UpdateAsync`, the `Create` and `Edit` views and `platform-connection-form.js` (WAS-131). Trendyol GO uses the two credentials, API key and API secret; `SupplierId` is configuration, not a secret. Yemeksepeti has no credential field: `PlatformConnectionService` refuses to create or edit a Yemeksepeti connection (`PlatformConnections.Yemeksepeti.ConnectsByLink`, WAS-328), the create form does not offer it, and its list row leads to the restaurant's Yemeksepeti page ([yemeksepeti-direct.md](yemeksepeti-direct.md#the-restaurants-page)).

The forms do not ask for the Trendyol GO executor e-mail (`x-executor-user`, owner decision of 2026-12-20). Wasla names its own address, `integration@wasla.tr` (`PlatformConnectionService.TrendyolGoExecutorEmail`), and `PlatformConnectionService` stores it in `ExecutorEmail` whenever a Trendyol GO connection is created or edited, from Web and Api alike; other platforms store none. The provider clients still read the stored value, so a connection saved before this rule keeps the address it was given until it is saved again. Whether Trendyol GO requires the executor to be a registered panel user is not verified.

- **Never sent to the browser.** `GetByIdAsync` returns only whether each credential is stored (`HasApiKey`, `HasApiSecret`), and the edit page shows only that. No input value, hidden field, attribute, script or message carries a stored credential.
- **Masked inputs.** Both fields are `type="password"` with `autocomplete="off"` (provider credentials, not a Wasla login) and `spellcheck="false"`. The reveal button next to each (`aria-pressed`, localized name) only switches the field's type, so it can show only what was typed into the current form; it fetches nothing. A revealed field is masked again on submit and on `pagehide`.
- **Create** requires both credentials (`CreatePlatformConnectionCommandValidator`, at most 500 characters each).
- **Edit.** An empty or omitted credential keeps the stored value; a non-blank value replaces only that credential. The service checks the effective pair (stored plus replacements: each present, a replacement at most 500 characters) before writing any field, so a refused edit, and any edit that fails later, leaves the row unchanged. Editing other fields never touches the credentials. There is no rule that both must be replaced together: no provider contract in this repository requires it, and a Yemeksepeti secret rotation keeps its client id.
- **Stored form.** `PlatformConnectionService` removes the spaces and line breaks around a typed credential, on create and edit, before it is encrypted (WAS-374); inside the value nothing changes. The Trendyol GO clients send the stored value as it is, inside the Basic credentials, so a space copied along would make the platform refuse them. A value stored earlier stays as it is until it is typed again.
- **Failed submissions.** Before either form is shown again, the controller clears the typed credentials from the view model and from ModelState (whose attempted values the input helpers would otherwise prefer), keeps the other fields and every validation error, and tells the user to enter the credentials again.

`PlatformConnectionCredentialWebTests` (real request pipeline, every failure path, roles, antiforgery, cross-tenant, logs at Trace) and `PlatformConnectionCredentialBrowserTests` (reveal control in four cultures, right to left, dark mode, phone width) cover this.

### Yemeksepeti middleware tokens

Source: `YemeksepetiFoodPlatformClient` (WAS-88; since WAS-306 the token comes from the Delivery Hero middleware login). In Real mode one client instance (a singleton) serves every tenant in a process, so its in-memory token cache is shared across tenants. A cached token is reused only when all of these match the request that obtained it:

- The `PlatformConnection` id.
- The token endpoint (`Platform:Yemeksepeti:BaseUrl` and `TokenPath`).
- The plugin username **and** password (since WAS-328 Wasla's own, from the server's configuration, the same for every connection).

The cache key is an HMAC-SHA256 of those fields under a random key generated per client instance. It contains no credential text and means nothing outside the process. Consequences:

- Another connection never receives a cached token, even with the same client id or identical credentials. Each connection asks the provider for its own token.
- A changed secret (rotation or a typo) triggers a new token request. If the provider rejects the secret, that connection's fetch fails. It never falls back to an older token.
- A 401 or 403 from an order status update discards that connection's cached token. The next attempt, including the sync retry, requests a new one. Other failures keep the token.
- Concurrent fetches of one connection share one token request. Different connections never wait for each other, and a failed token request affects only its own connection.
- A token is reused until 5 minutes before it expires (`expires_in`; 7200 seconds when missing).
- Token logs carry only the connection id, status code and expiry. Client ids, secrets and tokens are not logged.

Cache size (`MaxCachedTokens` = 4,096):

- A token request registers an entry before it is sent. A failed or cancelled request removes that entry when its last waiting fetch finishes, so wrong or changing credentials do not leave entries behind.
- When no token request is in progress, every entry holds a token and there are at most 4,096 entries.
- While token requests are in progress, each adds at most one entry on top of that (concurrent fetches of one connection share one). The Worker syncs at most five tenants at a time.
- Past 4,096, a new token is used for its own fetch only and a warning is logged. Further fetches of that connection then request a token each time until older entries are pruned.
- An entry whose token was discarded after a 401 or 403 is removed as soon as no fetch is using it. An entry whose token has expired is removed the next time any connection acquires a token. A rotated credential or a connection that is no longer synced therefore keeps its entry until its token has expired and another token has been acquired.

Inactive connections: the Worker does not sync an inactive connection (`IsActive` false, an internal state that no restaurant switch sets since WAS-343), so its cached token is not sent. An Owner can remove a connection, and the temporary Development reset tool deletes all of a tenant's connections; a deleted connection is never loaded again, so its token is not sent either. A connection's entry ends when its token expires and is pruned.

The real provider's token scope (chain, vendor or integrator), token lifetime, behavior after a secret rotation, and token-endpoint limits are not confirmed yet (WAS-70). These rules are verified against a fake provider only.

## Application-level provider options

Sections (not tenant secrets):

| Section | Purpose |
|---------|---------|
| `Platform:TrendyolGo` | `BaseUrl`, timeouts, agent name (`AgentName`, default `Wasla`) |
| `Platform:Yemeksepeti` | `BaseUrl` (the Delivery Hero middleware), `CallbackBaseUrl` (the accept and reject host, when it is another one), `TokenPath` (`/v2/login`), timeouts, `ReduceQuantityEnabled` (off; [WAS-375](yemeksepeti-direct.md#taking-products-out-of-an-order-was-375)), and `PluginUsername` and `PluginPassword` (Wasla's plugin credentials, secrets: `secrets.env` in production, WAS-328) |

Per-tenant API keys live encrypted in TenantDb after UI setup.

**Trendyol GO agent name.** In Real mode every Trendyol GO request identifies Wasla as `x-agentname: Wasla` and `User-Agent: <supplierId> - Wasla`, one value per header. The value is `TrendyolGoOptions.AgentName`; its default is `Wasla` and every committed appsettings file sets that same value (WAS-141, checked by `TrendyolGoAgentNameTests` and `ProviderHttpClientRegistrationTests`). Mock mode sends nothing. Trendyol's public Partner API documentation describes the `User-Agent` as the seller id followed by the integrator company name (alphanumeric, at most 30 characters). Whether Trendyol GO requires that name to match a registered integrator record has not been confirmed with Trendyol.

## Fetch summary (Real HTTP)

Details and numbers: [../orders/synchronization.md](../orders/synchronization.md).

| Provider | Window | Statuses requested | Page size | Page cap |
|----------|--------|--------------------|-----------|----------|
| Trendyol GO | From the checkpoint (`LastSuccessfulSync`) − 5 minutes to now when that fits 1 hour. After an outage: the hot window `[now − 1 hour, now]` first, then history oldest first in 1-hour windows, at most 12 per connection per Worker cycle. 1 hour back when there is no checkpoint | All documented `packageStatuses`, including `Cancelled`, `UnSupplied` and `Delivered` | 50 | 20 pages per window (≤ 1000 packages) |
| Yemeksepeti | None: orders are pushed ([yemeksepeti-direct.md](yemeksepeti-direct.md)) | — | — | — |

Malformed pagination, “more pages at cap” or a persistent HTTP 429 fails that connection’s sync, and the checkpoint does not move past the failed window. Outage recovery, failure rules and the Trendyol GO request contract: [../orders/synchronization.md](../orders/synchronization.md#checkpoint-and-outage-recovery).

Trendyol GO package requests share one process-wide limit of 40 requests per rolling 10 seconds across all tenants (`TrendyolRequestRateLimiter`, a singleton). A 429 is retried on the same page after `Retry-After` (at most 60 seconds, 10 seconds without one), at most twice. See [Trendyol GO request limiter](../orders/synchronization.md#trendyol-go-request-limiter), [HTTP 429](../orders/synchronization.md#http-429) and [Capacity model](../orders/synchronization.md#capacity-model).

### Trendyol GO customer address

Wasla builds the order customer's address from the package's `address1`, `company` (below), `neighborhood` and `city`. `address1` is the full address as free text and is used as one text, never parsed. Trendyol GO writes placeholder texts into the address fields when it has no delivery address to show: "TGO Yemek" for Model 2 sellers (`deliveryType` `GO`, the platform's courier; the documentation's text calls it "Uber Eats Trendyol Go - Meal"), "Uber Eats Trendyol Go - Yemek" for an in-store pickup (`storePickupSelected`, reported as Model 1), and the earlier "Trendyol Yemek". All four are placeholders. A placeholder in `address1` leaves the address empty; a placeholder in another part is left out and the real parts stay. Matching ignores case and surrounding spaces (WAS-313, `TrendyolGoPackageContractTests`). A package with `deliveryType` `GO` stores no address and no directions, whatever its address fields hold (WAS-330). An empty address shows no address on the order detail and prints no address line on the receipt. A stored order changes only when a sync fetches it again. Pickup orders are identified by their fulfillment mode (next section).

**Address directions and call code (WAS-330).** Checked against Get Order Packages (Model 1 and Model 2 examples) and the Uber Eats transition's Meal changes on 2026-12-21:

- `address.addressDescription` is the address directions (Model 1 example "Kadıköy - ISA2"). Wasla stores it as `Order.CustomerAddressDirections` when the package has an address and the value is not a placeholder (Model 2 sends "TGO Yemek" there).
- The customer's own phone number is never sent. `address.phone` (and `callCenterPhone`) is Trendyol GO's call-centre number, after the Uber Eats transition a dynamic number from a pool. Wasla keeps it as `CustomerPhone`, but it does not reach the customer by itself: the caller dials it and enters `address.pinCode`, stored as `Order.CustomerCallCode` (8 digits for Uber orders, the 11-digit TGO order number for TGO orders; a string in the examples, a number is read as its digits). The Model 2 example has no `pinCode`.
- The order details page and the Live Screen detail show a Trendyol GO phone as "Call: … · Code: …" (`Orders.Details.CallNumber`, `Orders.Details.CallCode`), and the directions under the address (`Orders.Details.AddressDirections`; a Yemeksepeti order's text is `Orders.Details.CourierNote`, "Kuryeye not", WAS-394). The Live Screen List row shows the directions under the address; the snapshot carries neither phone nor code.
- The receipt prints the call code under the phone, under its `ShowCustomerPhone` setting, the directions under the address, under `ShowDeliveryAddress`, and the order note above the products ([print-bridge.md](print-bridge.md#dates-theme-and-accessibility)). A Print Bridge that does not know `customerCallCode` skips it and prints the phone without the code.
- Not yet verified with a Stage order of either model.

**Workplace name (WAS-377).** `address.company` is the workplace the customer named. It stands in the address between `address1` and the neighbourhood, so it shows and prints wherever the address does. It is left out when it is blank, when it is or contains a placeholder, and when the address already says the same: as the neighbourhood, district or city, or as a piece of `address1` between commas, ignoring case. A name over 200 characters is cut. A package with `deliveryType` `GO`, a pickup and any package without an address store none.

- It is personal data. It is stored only inside `Order.CustomerAddress` and in the address of that order's receipts (`PrintJob.PayloadJson`): no column of its own, and it is not written to the stored raw payload.
- A stored order gets it when a poll next fetches it: one new `ChangeVersion`, no approval and no receipt.
- Not verified: the documentation's example leaves the field empty, and no order with a workplace name has been seen.

**Address parts and location (WAS-365).** Beside the address text, Wasla stores `neighborhood`, `district`, `city`, `postalCode`, `latitude` and `longitude` (strings in the example), and `apartmentNumber`, `floor` and `doorNumber` as the building, floor and flat ([the fields and rules](../orders/lifecycle.md#address-parts-and-location-was-365)). Checked against Get Order Packages on 2026-12-27:

- For Model 1 orders (the restaurant's own courier) the documentation says that `apartmentNumber`, `floor` and `doorNumber` always hold "TGO Yemek", that the real address is in `address1`, and that `address1` is one text that must not be split. So these orders have no building, floor or flat of their own, and Wasla stores no street or house number for them: whoever needs them reads `CustomerAddress`.
- A part that is or contains a placeholder is left out (the documented example floor is "2TGO Yemek"). A package whose `address1` is a placeholder, one with `deliveryType` `GO` and a pickup store no parts and no location.
- `apartmentNumber`, `floor`, `doorNumber`, `district`, `postalCode`, `latitude` and `longitude` are not written to the stored raw payload.
- No real Model 1 order has been seen, so whether its location is filled and exact is unknown. No map link is documented.

### Trendyol GO order number and short code (WAS-353)

Every package carries a long `orderNumber` and a short `orderCode`. Checked against Get Order Packages and the Uber Eats transition's Meal changes on 2026-12-25: the code is an alphanumeric string that grows from 3 to 5 characters after the transition.

- The client sends the number as `ExternalOrderDto.ExternalOrderCode` and the code as `ShortOrderCode`: trimmed text, leading zeros kept, blank as null. A code longer than 32 characters is not a short code: it is logged by its length and left out, never cut.
- The package `id` stays the order's identity. The code repeats over time and is never one. How Wasla stores and searches both: [../orders/lifecycle.md](../orders/lifecycle.md#order-number-and-short-code-was-353). The screens and the receipt show them below [Wasla's own number](../orders/lifecycle.md#waslas-own-order-number-was-358).
- The mock Trendyol GO client derives a code of 3 or 5 characters from the order id, so every fetch of an order repeats it. For Yemeksepeti the short code is the dispatch's `shortCode` ([yemeksepeti-direct.md](yemeksepeti-direct.md#storing-an-order)); the mock Yemeksepeti client sends none.
- The seller panel's past-orders list ("Geçmiş Siparişler") shows the 11-digit number and no short code (the owner's screenshot, 2026-12-25). The documentation does not say what the code is for. Not verified: which of the two the panel's active orders and the couriers use.

### Trendyol GO extra and removed ingredients (WAS-352)

A package can carry `extraIngredients` and `removedIngredients` in two places: on the product itself (`lines[]`) and on each of its modifier choices (`lines[].modifierProducts[]`, nested ones included). Wasla reads both into the item's options, so they need no field of their own: the order details, the Live Screen's Board cards (an item's options are cut to two lines there) and detail panel, and the receipt payload carry them. The Live Screen's List rows show no options.

- **Wording.** The product's own ingredients come first, before the modifier choices: an extra as its name with its price ("Cheddar", 10), a removed one as "Soğan (çıkarıldı)" with no price. At modifier level the modifier's name stands in front ("Burger > Soğan (çıkarıldı)"). The Live Screen snapshot carries option names without prices, at both levels.
- **A removed ingredient stands on its own line with a minus**, "- Soğan (çıkarıldı)", never "+" and never on a line with what was added (owner, 2026-12-26): order details, Board card, Live Screen detail and receipt. The minus is not stored. The screens and the receipt recognise the name's ending (`OrderItemOptionText.RemovedMark`), so orders stored before this read the same way. A Print Bridge older than this change still prints "+" in front.
- **A paid extra is already in the unit price.** On a Stage order of 2026-12-26 a 250 TL product with a 25 TL extra had `price` 250, `unitSellingPrice` 275 and `totalPrice` 275. Wasla takes `unitSellingPrice`, shows the extra's price and adds it to nothing.
- **Entry shape.** The documentation's examples (Get Order Packages, read 2026-12-25) show these lists only empty. Stage packages of 2026-12-26 carried `{ id, name, price }` for an extra and `{ id, name }` for a removed ingredient on the line. At modifier level no filled list has been seen, so the same shape is an assumption there.
- **Line level tolerates another shape.** An entry without a readable name is left out with a warning that has the package id and a count. A price that is not a JSON number, or that the option's `decimal(18,2)` column cannot hold, reads as 0. A name is cut to the option's 200 characters, with "(çıkarıldı)" kept whole. None of these fails the page or the order's save.
- **Modifier level** reads a price the same way, so a `null` one is 0, and leaves a `null` entry out. Names are not cut there.
- **Stored payload.** The stored raw payload keeps a filled line-level list as it came and writes nothing for an empty one, so a package without any is stored as before. A stored order that has such ingredients is updated once, when a poll next fetches it.
- **Verified with Stage, not with a real order.** The Stage test-order request ("Test Siparişi Oluşturma") takes `ingredientOptions` on the product and on each modifier choice: `exclude` (`id`, `name`) and `include` (`id`, `name`, `price`). It answered 500 on 2026-12-26 and still created the orders, up to four for one request. `TrendyolGoPackageContractTests` holds the line of one of them; the other test packages are synthetic.

### Trendyol GO payment and meal cards (WAS-354)

The restaurant's courier has to know which terminal an order needs, so a meal card used at the door keeps its brand and its form. Checked against Get Order Packages ("Ödeme Bilgisi") on 2026-12-27.

| `payment` in the package | Method | Paid | Meal card |
| --- | --- | --- | --- |
| `PAY_WITH_CARD` | `OnlinePayment` | Yes | None, whatever `mealCard` holds |
| `PAY_WITH_MEAL_CARD` | `OnlinePayment` | Yes | The brand, when `mealCard.cardSourceType` is a known one |
| `PAY_WITH_ON_DELIVERY` with `CASH` or `CARD` | `Cash`, `CreditCard` | Not yet | None |
| `PAY_WITH_ON_DELIVERY` with one of the 15 meal card types | `MealCard` | Not yet | Brand and form |
| `PAY_WITH_ON_DELIVERY` with anything else | `Unknown` | Not yet | None |
| Anything else, or no payment | `Unknown` | Unknown | None |

- **The 15 types** are `SODEXO`, `MULTINET`, `EDENRED`, `SETCARD`, `METROPOL` and `PAYEKART`, each with `_CARD` and `_CODE`, and `TOKENFLEX_MOBILE`, `TOKENFLEX_CODE` and `IWALLET_CODE` (`TrendyolGoMealCards`). `SODEXO` is Pluxee, as in Trendyol's own list.
- **Storage.** `PaymentMethod.MealCard` with the nullable `Order.MealCardBrand` and `Order.MealCardForm`, all numbers that are never reused. Enums and not the provider's text, so every screen and the receipt can say the same in each language and an unlisted text is never shown. The two belong to the payment method and change with it. The tenant migration `AddOrderMealCard` only adds the two columns and reads no stored payload; apply it only with the owner's approval.
- **Stored orders.** An order stored before this is corrected once, when a poll next fetches it: one new `ChangeVersion`, no approval and no receipt. An order no poll fetches again keeps "—".
- **Shown** on the order details, in the side window, in the Live Screen's dialog and Focus panel: "Kapıda Multinet kartı", "Kapıda Multinet kodu", "Kapıda Tokenflex mobil", and "Online Ödeme (Multinet)" for one paid online. Brand names (`MealCardNames`) are not translated; the screens show the brand's logo instead of its name where there is one ([design-system.md](../frontend/design-system.md#meal-card-logos)). The Orders list and its filters do not show a payment. The receipt: [print-bridge.md](print-bridge.md#dates-theme-and-accessibility). The Api's order answer has `paymentMethod` `MealCard` and two new fields at its end, `mealCardBrand` and `mealCardForm`.
- **Money still to be collected** (WAS-394, both platforms). With the payment `Pending`, the screens above, the deliveries board and the receipt say "Kapıda kredi/banka kartı" and "Kapıda nakit". A pickup order has no door: there it is "Kredi/banka kartı", "Nakit" and "Multinet kartı". Cash or a card whose payment is not `Pending` keeps the method's plain name. `OrderPaymentWordings` is the one rule for the screens and the receipt; the receipt then always has the line ([print-bridge.md](print-bridge.md#dates-theme-and-accessibility)). A payment at the door whose kind Wasla does not know stays "—", and its receipt has no payment line; a Yemeksepeti order then keeps the platform's words in the customer's texts.
- **An unlisted value never fails the import.** It is logged as a warning with the field and the value alone, cut to 40 characters, without the order. The documentation names no `cardSourceType` value, so the brand names alone are accepted there (`PLUXEE`, `MULTINET` and `EDENRED` are examples of the Stage test-order request) and the log shows any other.
- **Not verified:** no meal card order, real or Stage, has been seen. The Stage test order takes only `CASH` and `CARD` for a payment at the door. Tests: `TrendyolGoPaymentMappingTests`, `MealCardPaymentTests`, `OrderSyncUnchangedShortCircuitTests`, `OrderMealCardMigrationSqlServerTests`, `Web/OrderPaymentBrowserTests` and `ReceiptPaymentTests` in Print Bridge.

### Trendyol GO delivery fee and discounts (WAS-355)

`totalPrice` is the order's total and stays the authority: Wasla stores the fee and the discount beside it and recalculates nothing. Checked on 2026-12-27 against Get Order Packages, the webhook's `created` payload, the Stage test-order request and the Uber Eats transition's Meal changes.

- **Delivery fee.** `totalDeliveryPrice` becomes `Order.DeliveryFee`. The documentation fills it when a fee was charged on an order of the restaurant's own courier and sends null otherwise, which is 0 and shows no row. Stage pickups sent 0.0, which is no fee either.
- **Discount.** `coupon` and `promotions` become `Order.DiscountAmount`, the field Yemeksepeti's discount uses; null when there is none. After the Uber Eats transition `coupon` is always empty and every discount is a promotion. `TrendyolGoDiscounts` reads them:
  - The documentation states each discount twice: on every unit of a line (`lines[].items[]`: `amount.seller`, `amount.trendyol`, `amount.total`, `sellerCoverageRatio`) and once on the package (`totalSellerAmount`, the seller's share alone). **Only one level is counted**, the units', because only they can state the whole discount; the package's when no unit states an amount. Coupons and promotions are looked up separately. A cancelled unit's discount is left out, like its product.
  - A unit's discount is `total`, otherwise the two shares together. When Trendyol's share is missing, as in the webhook example, the seller's share is scaled up by `sellerCoverageRatio`, the percentage the seller bears. The Market documentation's figures agree with that: 0.18 at 90 percent, twice, beside a `discount` of 0.4.
  - Who bears the discount is not shown.
- **Any other shape is no fee and no discount.** It never fails the page. The stored raw payload keeps the three fields as they came, and stays as it was for a package without them.
- **What the total contains is found out order by order** ([the rule](../orders/lifecycle.md#pre-orders-requested-time-door-code-vat-discount-and-unavailable-items)), because the documentation does not say it:

  | Question | What the documentation shows | Proven by |
  | --- | --- | --- |
  | Does `totalPrice` contain the delivery fee? | The Model 1 example says **no**: its lines alone are 602.70, its `totalPrice` is 602.70 and its `totalDeliveryPrice` is 15.99. The webhook example's amounts fit no reading | A real order with a delivery fee |
  | Does it have the discount taken off? | Nothing for Meal: every example is empty or does not add up. For Market, `totalPrice` is the gross amount minus the whole discount | A real order with a restaurant's own promotion |
  | Is a discount Trendyol pays alone in the payload? | Market leaves the fields empty for one; Meal does not say | A real order with a promotion Trendyol pays |

- **Stored orders.** An order stored with a fee of 0 is corrected once, when a poll next fetches it. No migration: both columns existed.
- **Not verified:** no order with a fee or a discount, real or Stage, has been seen. The ten Stage packages read on 2026-12-26 (nine pickups, one for the platform's courier, all paid by card online) had neither, and each `totalPrice` was the sum of its lines. Tests: `TrendyolGoAmountsTests`, `OrderSyncUnchangedShortCircuitTests` and `Web/OrderPaymentBrowserTests`.

## Fulfillment mode (WAS-318)

Every order records who takes it to the order customer: the platform's courier, the restaurant's courier, or the customer at the restaurant ("Gel Al"). The provider library states it on `ExternalOrderDto.FulfillmentMode` (`ProviderFulfillmentMode`, which mirrors the Orders `OrderFulfillmentMode` member for member; `ProviderEnumParityTests`), and ingestion stores it on `Order.FulfillmentMode`. Null means the payload did not say. How Orders stores, shows and uses it: [../orders/lifecycle.md](../orders/lifecycle.md#fulfillment-mode-was-318).

| Provider | Platform courier | Restaurant courier | Customer pickup | Anything else | Source |
| --- | --- | --- | --- | --- | --- |
| Trendyol GO | `deliveryType` `GO` | `deliveryType` `STORE` | `storePickupSelected` `true`, whatever `deliveryType` says | Unknown | Meal "Paket Modelleri"; the stage check of 2026-12-19 (WAS-315) saw a pickup shown as `STORE` although `GO` was requested |
| Yemeksepeti (Delivery Hero POS middleware) | `expeditionType` `delivery` with a `delivery.riderPickupTime` (Own Delivery Order) | `expeditionType` `delivery` with `delivery.riderPickupTime` null or empty (Vendor Delivery Order) | `expeditionType` `pickup` | Unknown, a delivery order without a `riderPickupTime` property included | POS Plugin API, "Order Types" and `pluginOrder.yaml` (`ExpeditionType`, `riderPickupTime`) |
| Mock clients | About 75 in 100 | About 10 in 100 | About 15 in 100, with no address | — | `MockOrders.FulfillmentModeFor`: derived from the order id, so every fetch of an order states the same mode |

- `TrendyolGoFoodPlatformClient` reads `deliveryType` and `storePickupSelected` and keeps them in the stored raw payload when the package sends them. Values compare without case or surrounding spaces.
- `YemeksepetiOrderType.FulfillmentMode` (`Wasla.Integrations`) reads the stored dispatch body; the Direct-flow mapper sets the mode from it ([yemeksepeti-direct.md](yemeksepeti-direct.md#storing-an-order)).
- Everything here is documented or stage-observed shape with synthetic test data. No real Trendyol GO pickup has passed through Wasla. The first real Yemeksepeti orders (2026-12-21 and 2026-12-22) had the shapes of a Vendor Delivery Order and a pickup order.
- Which steps each mode lets the restaurant report, and on which platforms Wasla sends a pickup's completion or the own courier's steps, is decided in Orders (`OrderDeliveryPolicy`).

### Trendyol GO courier's expected arrival (WAS-357)

For an order the platform's courier collects (`deliveryType` `GO`, not an in-store pickup) the package says when that courier is expected at the restaurant. Checked against Get Order Packages ("Tahmini Kurye Atama Bilgileri") on 2026-12-27.

| `pickupEtaState` | `estimatedPickupTimeMin`, `estimatedPickupTimeMax` (epoch milliseconds) | `ExternalOrderDto.CourierArrival` |
| --- | --- | --- |
| `SUCCESS` | Both above 0, the latest not before the earliest | `Estimated` with the two times |
| `SUCCESS` | Missing, 0, or in the wrong order | None |
| `FAILED`: no courier within 23 minutes | Not read | `NotAssigned`; the documentation says a later assignment turns it into `SUCCESS` |
| Empty | Not read | None |
| Anything else | Not read | None, and a warning with the state alone |

- A value of another JSON type is no estimate and never fails the page. The stored raw payload keeps the filled fields and leaves the documented empty values ("" and 0) out.
- `isCourierNearby` `true` says that the courier is near and replaces the estimate (`Nearby`, "Kurye yaklaştı", WAS-376). The packages page has the field without a description; the webhook event `courierNearby` is documented as the courier approaching the restaurant, so it is never shown as an arrival. Only a JSON `true` counts, and once it is no longer true the estimate is back. It has only been seen `false`. The webhook events `pickupEtaCalculated` and `courierNearby` stay Ignored ([the pilot](trendyol-go-meal-webhook-stage-pilot.md)).
- How it is stored, compared and shown: [../orders/lifecycle.md](../orders/lifecycle.md#the-platform-couriers-expected-arrival-was-357).
- **Not verified**, because no filled field has been seen, real or Stage:
  - **When the fields are filled.** The stage API seems to simulate no courier: the pilot's two orders stayed `Invoiced` for over 30 minutes without a courier event, and the one `GO` package read there on 2026-12-26 was `Picking` with "", 0 and 0. A real order for Trendyol's own courier has to show it.
  - **Whether a new estimate changes `packageModificationDate`.** Polling asks for packages by that time. If it does not change, a new estimate reaches Wasla only with the package's next other change, and the screens go on counting down the old one until its latest time has passed.
  - How often an estimate moves.

### Trendyol GO pickup completion (WAS-315)

A ready Trendyol GO pickup offers "Picked up by customer". Wasla sends the existing `PUT …/suppliers/{supplierId}/packages/{packageId}/manual-delivered` with `actualDate` (`TrendyolGoFoodPlatformClient.MarkDeliveredAsync`, `TrendyolGoOrderRequestCharacterizationTests`), straight from `Invoiced`: the stage check of 2026-12-19 (WAS-315) took a test pickup Created → `picked` → `invoiced` → `manual-delivered` and the package became `Delivered`, without `manual-shipped`. The call is [recorded before it is made](../orders/lifecycle.md#recorded-provider-calls-was-320); a lost answer is never followed by a second call, and the next poll that reports the package `Delivered` settles the order.

**Not verified:** no pickup has been completed through Wasla on the stage API or in production; that stage check needs the owner. Which webhook events a pickup sends, and whether Trendyol GO closes an uncollected pickup by itself, are not known.

### The restaurant's own courier (WAS-319)

An order the restaurant's own courier carries gives the restaurant two steps after Ready, and Wasla reports each to the platform that has it:

| Step | Trendyol GO (`deliveryType` `STORE`, Model 2) | Yemeksepeti (Vendor Delivery Order) |
| --- | --- | --- |
| Courier left | `PUT …/packages/{packageId}/manual-shipped` with `actualDate` | `order_picked_up` ([yemeksepeti-direct.md](yemeksepeti-direct.md#the-restaurants-own-courier-was-319)) |
| Delivered | `PUT …/packages/{packageId}/manual-delivered` with `actualDate` | Nothing: the platform has no such report, and the order [ends in Wasla alone](../orders/lifecycle.md#a-delivery-no-platform-reports-was-319) |

Each call is recorded before it is made and never sent twice; for Trendyol GO the next poll settles a lost answer. An order of Trendyol GO's own courier, or of an unknown mode, is offered neither step.

**Not verified:** both platforms' calls are tested against fakes and recording handlers only. No own-courier order has been reported on a stage API or in production; that check needs the owner.

## Webhooks

Polling is the ingestion path for every Trendyol GO connection. The WAS-17 decision record, [provider-webhooks.md](provider-webhooks.md), holds the evidence:

- Trendyol GO documents a Meal webhook. Wasla will use it provider-specifically, in front of the checkpointed polling, never instead of it. The receiver for every restaurant exists, off by default (`TrendyolGoMealWebhook:Enabled`), and so does the processing in Wasla.Worker; nothing is registered in production yet. [The design](provider-webhooks.md#trendyol-go-meal-webhook-for-every-restaurant-was-175) has the routing, the steps and what is open.
- Yemeksepeti restaurants use the Delivery Hero POS middleware, confirmed by Yemeksepeti (WAS-70). Wasla.Api receives their orders and status updates at `/webhooks/yemeksepeti`, off by default ([yemeksepeti-direct.md](yemeksepeti-direct.md)).
- One test shop uses the provider's stage API while every other connection keeps the deployment's API ([trendyol-go-meal-webhook-stage-pilot.md](trendyol-go-meal-webhook-stage-pilot.md)).

See also [../orders/synchronization.md](../orders/synchronization.md#webhooks-and-polling).

## Mock order behavior (product rules)

When Mock clients generate orders:

- New mock orders should start as New/Created (“Yeni”).
- Mock updates for existing orders may move to final statuses (Delivered / Cancelled) only, unless a task explicitly expands intermediate status simulation.

## Known gaps

- Yemeksepeti: mark ready (WAS-338), the pickup handover (WAS-320) and the own courier's departure (WAS-319) are implemented, but none has been sent to a real middleware; the Direct flow is not yet verified against the Delivery Hero staging middleware ([yemeksepeti-direct.md](yemeksepeti-direct.md#release-and-verification)).
- Yemeksepeti store availability (WAS-334) is tested against a loopback stand-in only. No request has been sent to the middleware: Delivery Hero must first enable the availability calls for the integration, the connection needs the chain code, and which host serves them in production is not confirmed (WAS-333). A test restaurant's status cannot be changed, so the first real test is on a pilot restaurant (Yemeksepeti, 2026-12-24). Product sale status is not offered in Türkiye (WAS-336, cancelled); opening hours have no usable call (WAS-337).
- A pickup's completion is sent for Yemeksepeti (`order_picked_up`, WAS-320) and Trendyol GO (`manual-delivered`, WAS-315); neither has gone through Wasla to a real provider yet. The [own courier's steps](#the-restaurants-own-courier-was-319) are tested with fakes only, and are offered on the Orders list and the Live Screen but not yet on the order details page. The receipt does not print "Gel Al" yet; that needs a Print Bridge release.
- Trendyol GO date-range limits, retention and the scope of the request limit are undocumented and not yet verified against the Stage API.
- The Trendyol GO request limiter is per Worker process; several Workers would need a distributed limiter.
- The [Trendyol GO reject](#trendyol-go-reject) body is not yet verified against the Stage API, including how it treats an item id that is already cancelled.
- Trendyol GO reject reasons cover platform-courier sellers only. Yemeksepeti offers five reasons that apply before acceptance; its after-acceptance reasons are not offered.
- Trendyol GO branch and menu calls are verified on the Stage seller only, for one branch and one menu, and not in production. What a 200 means, 409 versus 400 for a concurrent product change, `OPEN` outside working hours, the request limit's scope and branches moved by the Uber Eats migration are still open. See [Stage results](platform-store-management.md#stage-results-a3-b3-was-280) and [Open evidence](platform-store-management.md#open-evidence).

## Related docs

- [../orders/synchronization.md](../orders/synchronization.md)
- [../operations/deployment.md](../operations/deployment.md)
- [../architecture/tenancy.md](../architecture/tenancy.md)
