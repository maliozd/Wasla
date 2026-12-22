# Yemeksepeti Direct flow (WAS-306)

## Purpose and scope

How Wasla works as a Yemeksepeti restaurant's POS through the Delivery Hero POS Integration Middleware, Direct flow:

- The middleware pushes each order to Wasla.
- The restaurant accepts or rejects it in Wasla.
- The middleware reports cancellations.

This page covers the plugin endpoints in Wasla.Api, the Remote ID routing, connecting a restaurant by its Yemeksepeti link or code (WAS-328), the middleware client in `Wasla.Integrations`, the settings and what is not verified. Marking an order ready, store and menu management are WAS-284. The public host is WAS-305.

Sources (read 2026-12-18):

- the POS Plugin API (`apidocs/pos-plugin-api`, `pluginApi.yaml`, `pluginOrder.yaml`);
- the POS Middleware API (`apidocs/pos-middleware-api`, `middlewareExternalApi.yaml`, `shared-components.yaml`);
- the integration guide (`integration.foodpanda.com/en/documentation`).

Everything below is checked against those documents and against tests with synthetic data. One order of the test restaurant was received and accepted against the production middleware on 2026-12-21 ([what is verified](#release-and-verification)).

## Flow

1. **Order.** The middleware sends `POST {base}/order/{remoteId}`. Wasla checks the request, stores the order and answers `200` with `{"remoteResponse":{"remoteOrderId":"<Wasla order id>"}}`.
2. **Decision.** The restaurant accepts or rejects in Wasla, by hand or through Auto Approve. Wasla sends `order_accepted` or `order_rejected` to the order's `callbackUrls.orderAcceptedUrl` or `orderRejectedUrl`.
3. **Status updates.** The middleware sends `PUT {base}/remoteId/{remoteId}/remoteOrder/{remoteOrderId}/posOrderStatus` for later changes, cancellations included.

In the Direct flow there is no Delivery Hero tablet. An order that is not accepted or rejected in time is cancelled by Delivery Hero. Delivery Hero also cancels an order after its retries when Wasla does not answer. Planned downtime needs a 24-hour notice to Delivery Hero (integration guide).

## Endpoints (Wasla.Api)

`YemeksepetiWebhookController`, route prefix `webhooks/yemeksepeti`:

- The public address is `https://api.wasla.tr/webhooks/yemeksepeti`, with the same path inside Wasla.Api.
- Exactly that base URL never reaches Wasla.Api: the [webhook site](../operations/linux-vds-runbook.md#provider-webhook-site) answers `GET` and `HEAD` with 200 `OK` and any other method with 405, for a reachability check. The routes below it, the trailing-slash `/webhooks/yemeksepeti/` included, go to Wasla.Api. The table below lists the Api's answers.
- The endpoints are anonymous for cookie authentication. `TenantResolutionMiddleware` skips the prefix, because the receiver chooses the tenant itself.
- Bodies, tokens and customer data are never logged.

| Request | Answer |
| --- | --- |
| Receiver off (`YemeksepetiDirect:Enabled=false`) | `404` |
| No valid middleware JWT | `401` |
| Body that is not JSON, not an order, or larger than `MaxBodyBytes` | `400` with `{"reason":"TECHNICAL_PROBLEM","message":"json-not-readable" / "order-validation-error…" / "payload-limit-exceeded"}` |
| Remote ID without a matching active connection | `400` with reason `TECHNICAL_PROBLEM`, message `unknown-remote-id`. A Remote ID that no setup holds is also listed for operators ([below](#orders-for-an-unknown-remote-id)) |
| The restaurant's Order Sync is off | `400` with reason `CLOSED`, message `order-intake-off` |
| Order stored (new or repeated) | `200` with the `remoteOrderId` |
| Storing failed (database) | `500`; the middleware retries up to 10 times |
| Status update for an order Wasla does not have under that Remote ID | `404` |
| Status update without a `status` | `400` |
| Status update applied or acknowledged | `200` |
| Any other method or path under the prefix that reaches the Api | `401`, from the Api's default authorization policy. No redirect and no `200`. The public base URL itself is answered by Nginx (above) |

The middleware treats any status other than 200, 201, 202, 400, 401, 429, 450, 500 and 502 on Dispatch Order as unexpected, so the endpoint uses only those.

### Request authentication

Every middleware request carries `Authorization: Bearer <JWT>`. `YemeksepetiMiddlewareToken` accepts it only when all of these hold:

- the header algorithm is `HS512`;
- the signature verifies under `YemeksepetiDirect:PluginSecret`;
- the payload has `service: middleware`.

Any other algorithm, `none` included, is refused. An `exp` or `nbf` claim, when present, is honoured with one minute of clock skew. The secret differs between staging and production.

### Remote ID routing

Delivery Hero knows a restaurant by the Remote ID Wasla gave it. The test restaurant (Hardal Burger, Akyazı) is `wasla-test-hb-54`. Each restaurant's Yemeksepeti setup in CentralDb (`YemeksepetiRestaurantLinks`, WAS-328) holds its Remote ID and its tenant. The receiver reads it on every request (`YemeksepetiRestaurantLinkStore`), so a new restaurant needs no settings edit and no restart. The request is served only when all of these hold; otherwise it is refused the same way:

- a setup that is not retired holds the Remote ID (exact, case-sensitive match, whatever the database collation);
- its tenant is a Wasla Orders tenant;
- the tenant's Yemeksepeti connection is active and its `StoreId` is that same Remote ID.

A misrouted Remote ID therefore never stores an order in a tenant whose connection does not name it. One store per platform per tenant still holds: the Remote ID is the connection's store id, not a second connection.

The Remote ID is unique across every setup, retired ones included, so it is never given to a second restaurant. A tenant has at most one setup that is not retired. Setups are not deleted with a tenant (`TenantId` is not a foreign key), so a later tenant with the same slug never receives a Remote ID Yemeksepeti may still route.

### Storing an order

`YemeksepetiDispatchMapper` reads the dispatch body into an `ExternalOrderDto`. Unknown properties are ignored, as the contract requires.

| Wasla field | Source |
| --- | --- |
| `ExternalOrderId` | `token`, the middleware's order id (at most 128 characters) |
| Order code | `code`, or `shortCode` when `code` is missing |
| Ordered at | `createdAt` |
| Customer | `customer.firstName` + `lastName`; `customer.mobilePhone`; `comments.customerComment` as the note |
| Address | `delivery.address` for vendor-delivery orders only (values only, as written). Own-delivery and pickup orders have none |
| Money | `price.grandTotal` (total), the sum of `price.deliveryFees`, `price.subTotal` or the sum of the items |
| Payment | `payment.status` `paid` → Paid and online payment; otherwise `pending`, and the method from clear words in the free-text `payment.type` (cash/nakit, card/kart, online), else Unknown |
| Items | `products`: `name`, `quantity`, `unitPrice`, `paidPrice`, `comment`; `selectedToppings` and their `children` as options |
| Status | `RECEIVED` (New) |
| Raw payload | the whole body; accept and reject read the callback addresses and times from it |

After the order is stored, the receiver completes the restaurant's setup if it is not yet connected ([Connecting a restaurant](#connecting-a-restaurant-was-328)). A failure to record that is logged; the order stays stored and acknowledged.

`OrderSyncService.IngestPushedOrderAsync` stores the order through the same `OrderIngestion` as polling:

- Platform + `ExternalOrderId` idempotency;
- the store check;
- Auto Approve and the automatic receipt.

A repeated or concurrent dispatch of the same order updates or leaves the existing order and answers with the same `remoteOrderId`. It never creates a second order.

`test: true` orders are stored like any other. Test orders must go to a test tenant, never to a live restaurant's tenant.

### Orders for an unknown Remote ID

A dispatched order for a Remote ID that no setup holds (a retired one included) belongs to no known restaurant. It is refused like any other miss and stored in no tenant database. After the middleware JWT check, its identifiers go to `YemeksepetiUnroutedOrders` in CentralDb for operators:

- the Remote ID of the path;
- the middleware's order id (`token`);
- the order code (`code` or `shortCode`);
- the Yemeksepeti restaurant code (`platformRestaurant.id`);
- the test flag, and when it arrived.

Never the customer, the address, the items or the body. The middleware retries, so a repeated delivery of the same order counts on the same row. A failure to record it is logged and does not change the answer. A refused order for a known Remote ID (inactive connection, a tenant whose connection names another Remote ID, a tenant Wasla Orders does not serve) is only logged.

### Status updates

- `ORDER_CANCELLED` applies a Cancelled observation.
- `ORDER_PICKED_UP` applies an on-the-way observation (`DISPATCHED`).
- Neither moves an order back from a later or final status.
- Other statuses (modification results, rider warnings) are acknowledged and change nothing.
- Cancellations are applied even while Order Sync is off: the order already exists.

## Connecting a restaurant (WAS-328)

The flow the owner agreed on 2026-12-21:

1. The restaurant gives only its Yemeksepeti restaurant link (`https://www.yemeksepeti.com/restaurant/ab12/ornek-lokanta`, with or without the scheme) or the restaurant code (`ab12`). No credential, no Remote ID, no tablet confirmation.
2. Wasla generates the Remote ID: `wasla-` and the tenant's slug, with `-2`, `-3` and so on while one is taken (`YemeksepetiRemoteIds`). It creates the setup and the tenant's Yemeksepeti connection with that Remote ID as its store id and no credential. The restaurant sees only the status.
3. A Wasla operator sends the restaurant code, the country (`TR`), the Remote ID and the flow (Direct) to Yemeksepeti, records that they were sent, and marks the restaurant mapped once Yemeksepeti confirms.
4. "İlk sipariş bekleniyor": the first order Wasla stores for the Remote ID completes the connection, from any earlier step, since an order proves the mapping. No test order is sent to a live restaurant's tenant.
5. "Bağlı", with the time of the last order. A problem gives the reason and what to do next.

Setup states (`YemeksepetiLinkStatus`) and who moves them (`YemeksepetiLinkRules`):

| State | Means | Next |
| --- | --- | --- |
| `Requested` | The restaurant asked, or corrected its link or code | The operator records that the details were sent, or marks the restaurant mapped, or reports a problem |
| `SentToProvider` | The details are with Yemeksepeti | The operator marks it mapped, sends again, or reports a problem |
| `AwaitingFirstOrder` | Yemeksepeti mapped the restaurant | The first stored order; the operator may report a problem |
| `Connected` | An order was stored for the Remote ID | Nothing |
| `Problem` | `RestaurantNotFound` (before mapping: the restaurant corrects its link or code) or `FirstOrderNotRouted` (after mapping: an order came with a Remote ID Wasla does not know; the operator corrects the mapping and sends again) | As stated |

- The restaurant may correct its link or code while the setup is `Requested`, `SentToProvider` or `Problem` with `RestaurantNotFound`. The Remote ID stays, and the setup starts again from `Requested`.
- Each step is one conditional update on the states it is allowed from, so two operators, or an operator and the restaurant, acting at once never both succeed.
- Removing the restaurant's Yemeksepeti connection retires its setup: the Remote ID then routes nothing and is never given again. Connecting again starts a new setup with a new Remote ID, so a later store never takes over the earlier orders' Remote ID.
- The generic connection path (the platform connection form and `POST /api/platform-connections`) neither creates nor edits a Yemeksepeti connection. It answers `PlatformConnections.Yemeksepeti.ConnectsByLink`. Activating, deactivating and removing work as for any connection.
- The services are `IYemeksepetiConnectionService` (the restaurant's side) and `ICentralAdminYemeksepetiService` (the operator's side, with the list of [orders for an unknown Remote ID](#orders-for-an-unknown-remote-id)).

### The restaurant's page

`/platform-connections/yemeksepeti` (`YemeksepetiConnectionController`, Owners only, Figma 2812:5535):

- Without a Yemeksepeti connection it is the form: one field, the restaurant's link or code. It has no credential, store id, Remote ID or password field, and the browser is told not to fill it in.
- With one it shows the four steps (`YemeksepetiSetupSteps`): "Talep alındı", "Yemeksepeti tanımlıyor", "İlk sipariş bekleniyor", "Bağlı".
  - The badge says "Onay bekliyor", "Sipariş bekleniyor", "Hazır" or "Hata".
  - Under the steps: the link the restaurant gave and the request time, or once connected, the time of the last order.
  - A problem names its reason and what to do. When the restaurant fixes it ("Yemeksepeti bu bağlantıyla bir restoran bulamadı"), "Bağlantıyı düzelt" opens the form again with the same Remote ID. While the setup can still be corrected, a "Değiştir" link does the same.
  - Order intake on or off, and removal, as on every connection's page. The removal dialog names the link, never the Remote ID.
- The Remote ID and the plugin credentials never reach the page.
- On the Platform connections list the Yemeksepeti row words its setup and leads to this page. The generic create form no longer offers Yemeksepeti; `create?platform=Yemeksepeti` and a Yemeksepeti connection's edit page redirect here.
- The Help topic describes this flow.

### The operator's pages

`/admin/yemeksepeti` in Central Admin (`YemeksepetiSetupsController`, Central Admins only; Figma 2812:6043, 2840:6054, 2838:6378, 2840:6125):

- The list shows every open setup, those waiting for an operator first (to send, then a problem), with the tenant, Remote ID, Yemeksepeti code, state and request time.
- Below it, the latest 100 [orders for an unknown Remote ID](#orders-for-an-unknown-remote-id): Remote ID, order code, Yemeksepeti code, the restaurant whose setup has the same code (a hint, never a route), last arrival and the number of deliveries.
- A setup's page shows what to send to Yemeksepeti: the restaurant, the Remote ID (generated by Wasla), the Yemeksepeti code, the country (`TR`), the flow (Direct) and the link the restaurant gave. Its three steps:
  - the details sent;
  - Yemeksepeti mapped the restaurant;
  - the first order.
- The actions the state allows:
  - "Gönderildi olarak işaretle" or "Bilgileri yeniden gönder";
  - "Eşlendi olarak işaretle";
  - "Sorun bildir": before mapping "Yemeksepeti bu bağlantıyla bir restoran bulamadı", after it "Sipariş tanınmayan bir Remote ID ile geldi".
- The server checks each step against the current state. A step another operator or the restaurant made stale is refused and says so.
- Sending happens outside Wasla (Yemeksepeti has no API for it): the operator records it. No plugin credential is shown.

## Accept and reject (Wasla.Integrations)

`YemeksepetiFoodPlatformClient` is the middleware client.

**Login:**

- `POST {BaseUrl}{TokenPath}` (`/v2/login`), form `username`, `password`, `grant_type=client_credentials`.
- The username and password are the plugin credentials Yemeksepeti issued to Wasla as the integrator, from the server's secrets (`Platform:Yemeksepeti:PluginUsername` and `PluginPassword`, WAS-328). Orders hands them to the client as every Yemeksepeti connection's credentials (`YemeksepetiPluginCredentialSource`); a connection's stored credential columns are never read for Yemeksepeti, and no restaurant's connection or screen holds them. Without them an accept or reject fails before any request.
- This assumes, until WAS-70 confirms it, that one set of plugin credentials serves every restaurant.
- The bearer token is cached per connection and credentials (an HMAC key, as in WAS-88).
- A 401 or 403 from a status update discards the token.

**Callback address:**

- Accept and reject go to the callback address stored with the order. The address must be `https`, on the host and port of `Platform:Yemeksepeti:CallbackBaseUrl`, and without user info. When that setting is empty, the host of `Platform:Yemeksepeti:BaseUrl` counts.
- Yemeksepeti production uses two hosts: the login is on `integration-middleware-tr.me.restaurant-partners.com`, and orders name callbacks on `vendor-api-tr.me.restaurant-partners.com` (seen in the first order, WAS-329).
- Otherwise the action fails before any request: the token is never sent anywhere else.
- The stored payload's `token` must equal the order's id.
- Accepting needs the stored order, so Orders calls the `ProviderOrderReference` overload of `AcceptOrderAsync`.

**Acceptance time:**

- For pickup orders, `pickup.pickupTime`; otherwise `delivery.expectedDeliveryTime`, when it is at least 3 minutes ahead.
- If not, now plus the preparation time, or 20 minutes.
- The middleware refuses a time less than 2 minutes ahead.

**Reject reasons:**

- Wasla offers five documented reasons that apply before acceptance to every order type: 1 `CLOSED`, 2 `ITEM_UNAVAILABLE`, 3 `TOO_BUSY`, 4 `TECHNICAL_PROBLEM`, 5 `MENU_ACCOUNT_SETTINGS` (`ProviderRejectReasons.Yemeksepeti`, `OrderRejectReasons`).
- A Yemeksepeti reject requires one of them.

**Not implemented:**

- `FetchOrdersAsync` returns no orders and sends nothing, because orders are pushed. The Worker's pass over a Yemeksepeti connection does nothing.
- Mark ready (`preparation-completed`), shipped and delivered are not implemented.
- A `409` on accept (for example an order already cancelled) is reported as a failed action. The contract's retry for `ASSIGNED_TO_TRANSPORT`/`WAITING_FOR_ACKNOWLEDGEMENT` is not implemented.

## Settings

| Key | Where | Meaning |
| --- | --- | --- |
| `Platform:Yemeksepeti:BaseUrl` | `wasla.env` | The middleware of the credentials' environment, for the login. Default: staging, `https://integration-middleware.stg.restaurant-partners.com`. The example file has the production host |
| `Platform:Yemeksepeti:CallbackBaseUrl` | `wasla.env` | The one https origin that accept and reject may go to, when it is not the login host. Empty by default. In Real mode the hosts refuse to start with a value that is not an https origin |
| `Platform:Yemeksepeti:TokenPath` | committed | `/v2/login` |
| `Platform:Yemeksepeti:PluginUsername`, `:PluginPassword` | `secrets.env` | Wasla's plugin username and password for the middleware login, for every restaurant (WAS-328). Read by Web, Api and Worker (accept and reject run in each). Secrets; never logged or shown |
| `YemeksepetiDirect:Enabled` | `wasla.env` | Receiver on or off (default off) |
| `YemeksepetiDirect:MaxBodyBytes` | optional | Default and maximum 1 MiB |
| `YemeksepetiDirect:PluginSecret` | `secrets.env` | The JWT secret. A secret; never logged |

Remote ID routing is not a setting: it is the restaurant setups in CentralDb (WAS-328). The `YemeksepetiDirect:Vendors` list of WAS-306 is gone and nothing reads it.

When the receiver is on, Wasla.Api refuses to start when the secret is missing or shorter than 16 characters. Missing plugin credentials do not stop a host: an accept or reject then fails before any request.

## Release and verification

**Ingress (WAS-305):**

- The receiver's route is `/webhooks/yemeksepeti` inside Wasla.Api. The repository's webhook site file forwards the public `/webhooks/` unchanged. The Phase A site on the VDS still maps the public `/webhooks/` to `/api/webhooks/`, so the receiver is reached only once the repository's site file is installed with a release.
- WAS-306 ships with that site file or after it, never alone.

**Verified in production (2026-12-21, test restaurant `wasla-test-hb-54`, test tenant only):**

- One delivery order with payment on delivery was received (JWT, Remote ID routing, `200`) and stored.
- Its accept was answered with success. The first attempt failed on the separate callback host (WAS-329); it passed after a settings change that routed the login and the callbacks to their own hosts.

**Moving the test restaurant (WAS-328):** a release with WAS-328 routes by the CentralDb setup and reads the plugin credentials from the server's secrets, not from the `Vendors` setting or the connection row. The test tenant's connection is moved in the release window with `adopt-yemeksepeti-connection` (plan, then `--apply`); the steps and the way back are in the [runbook](../operations/linux-vds-runbook.md#the-release-that-brings-was-328-moving-the-test-restaurant). It keeps Remote ID `wasla-test-hb-54`, so Yemeksepeti's mapping does not change.

**Not yet verified:**

- Reject and cancellation with a real order, and an accept through `CallbackBaseUrl` itself.
- The middleware's IP allow-list.
- Each further step needs the owner's approval.

**Tests:**

- `YemeksepetiDirectReceiverTests`: the real Api pipeline over SQLite, Real mode against an in-memory middleware for accept and reject.
- `YemeksepetiDirectUnitTests`: token, mapper, settings, client.
- `YemeksepetiConnectionWebTests` (the real tenant pipeline: the form in four cultures, every state, correction, roles, antiforgery, another tenant, Help), `YemeksepetiSetupStepsTests` and `YemeksepetiConnectionBrowserTests` (headless Chromium: layouts at 1440 and 390 px, Arabic right to left, both themes, badge contrast) cover the restaurant's page.
- `YemeksepetiConnectionAdoptionTests` and `CliAdoptYemeksepetiConnectionTests` cover the move of a connection made before WAS-328: plan, apply, a second run, a partial run, refusals, and output without a credential.
- `AdminYemeksepetiSetupsWebTests` covers the operator's pages over real HTTP: four cultures, the steps, a stale step, the unknown-Remote-ID list, sign-in and antiforgery.
- `YemeksepetiSetupRulesTests`, `YemeksepetiConnectionServiceTests` and `CentralAdminYemeksepetiServiceTests` (WAS-328): the link or code, the generated Remote IDs, the restaurant's request and correction, two restaurants never sharing a Remote ID, no credential in a restaurant's row, the operator's steps, over SQLite. SQLite does not prove SQL Server locking.
