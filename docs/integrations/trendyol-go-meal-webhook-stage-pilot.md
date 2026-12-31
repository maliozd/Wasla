# Trendyol GO Meal webhook: the test shop on the stage API

## Purpose and scope

One test shop on the **existing Wasla deployment** uses the Trendyol GO **stage** API; every other connection uses the deployment's production API. This document owns that routing, the operator command for the shop's stage integrator, how to try a webhook on stage, and what was observed there.

It began as the webhook pilot: a receiver, inbox and processor for exactly this one connection. Since WAS-175 events are received and processed for every restaurant alike, the test shop included ([design](provider-webhooks.md#trendyol-go-meal-webhook-for-every-restaurant-was-175)), and the pilot's own code is gone. The configuration section keeps its name.

"Stage" names the provider side only. On Wasla's side the test shop runs on the deployment itself; there is no separate Wasla stage environment, host, database, account, service or certificate.

The Trendyol Marketplace webhook (developers.trendyol.com) and the Trendyol GO Grocery webhook are different contracts and are not used.

## Provider contract

Source: developers.tgoapps.com, English "Webhook Meal Integration". There is no Turkish Meal webhook section. Pages checked on 2026-10-26: Introduction, Event Types and Event Payloads, Create Integrator, Get Integrator, Enable Integration, Create Test Order.

| Topic | Status | What Wasla relies on |
|---|---|---|
| Event types | Confirmed | `created`, `pickupEtaCalculated`, `courierNearby`, `shipped`, `delivered`, `cancelled`, `unsupplied`. `storeChanged` and `sellerChanged`, named in older notes, are **not** listed today |
| Event type in the payload | Not present | The type is the path segment of the integrator's `destinationUrl`. The command registers `/{type}` for each type |
| Delivery | Confirmed | POST to `baseUrl + destinationUrl`. `baseUrl` must be HTTPS and shorter than 100 characters; timeout 10–5000 ms (the command registers 5000) |
| Authentication | Confirmed | Static `secrets.httpHeaders` and/or `httpQueryParams` set by the integrator. Wasla uses one header, never a query parameter. There is no signature, timestamp or nonce check |
| Duplicates | Confirmed | "Short-term duplicate events" are possible, so the receiver must be idempotent |
| Retries | Confirmed, wording ambiguous | Up to 3 retries, one per minute. After a long outage Trendyol may disable the integration; re-enabling recovers events up to one day old |
| Acknowledgement | Confirmed (read again 2027-01-01) | HTTP 200 only; every other status code, other 2xx codes included, starts the retries |
| Ordering | Not documented | Not relied on: status-only changes go through the status merge, and anything else is read back from the provider |
| `created` payload | Confirmed | The full package, but it omits `packageModificationDate`, `lastModifiedDate` and `isCourierNearby`, carries `timestamp` instead of `packageCreationDate`, and adds `lines[].quantity`. The documentation says the two models "will never be completely identical" |
| Status events | Confirmed | `shipped`, `delivered` and `courierNearby` carry `id`, `orderNumber`, `orderCode` and `timestamp`. `cancelled` and `unsupplied` add `status` (`Cancelled` / `UnSupplied`), the cancelled items and `cancelInfo`, whose numeric `reasonCode` is stored with the cancellation (WAS-200, see [lifecycle.md](../orders/lifecycle.md#how-an-order-ended-was-200)). `pickupEtaCalculated` carries the pickup window and no `timestamp`. None carries `supplierId` or `storeId` |
| Seller identity | Partly confirmed | Only `created` carries `supplierId` and `storeId` (sample only, no field definition). One integrator, URL and secret serve every seller |
| Registration | Confirmed | Create Integrator (seller's Basic auth and `sellerId`) returns a token and creates the integrator **disabled**. Get, Enable, Disable and Create Test Order use `Authorization-int: Bearer <token>`. Enable fails without a seller |
| Test order | Confirmed | `POST .../webhook/{integratorName}/order/test` with `storeId` and `sellerId`; at most 50 per day on stage. The documentation names no other way that sends a webhook |

Stage observations are recorded in [Stage observations](#stage-observations) and are never treated as contract.

## Configuration

Section `TrendyolGoMealWebhookPilot`, set with environment variables (`TrendyolGoMealWebhookPilot__StoreId` and so on), never in committed files.

| Key | Meaning |
|---|---|
| `PlatformConnectionId` | The test shop's Trendyol GO connection |
| `SellerId`, `StoreId` | The connection's seller (supplier) and store, as numbers |
| `ProviderApiBaseUrl` | The Trendyol GO API this connection alone uses: exactly `https://stageapi.tgoapis.com` |
| `TenantId` | The connection's tenant. Read by the [operator command](#operator-commands) only |
| `ReceiverBaseUrl` | The public receiver URL the command registers: exactly `https://api.wasla.tr/webhooks/trendyol-go/meal`. While the integrator moves there, the previous `https://app.wasla.tr/api/webhooks/trendyol-go/meal` is accepted too ([Moving the receiver](#moving-the-receiver-to-apiwaslatr-was-305)). Read by the command only |

Web, Api and Worker refuse to start when `ProviderApiBaseUrl` is set and is not exactly the stage API (one trailing slash allowed; any other scheme, host, port, path, query, fragment or user info is refused), or when one of the first three keys is missing beside it. `Platform:TrendyolGo:BaseUrl` stays the deployment's own API, which `wasla-preflight` requires to be production.

`Enabled`, `HeaderName`, `SecretSha256` and `MaxBodyBytes` belonged to the pilot's receiver. Nothing reads them any more: left in a settings file they stop no host and switch nothing on.

### Provider API routing

Every Trendyol GO request is built in one place (`TrendyolGoFoodPlatformClient`), so one rule covers polling, the reads of webhook events and order actions (accept, invoiced, shipped, delivered, unsupplied), in every host:

- A connection whose id is not `PlatformConnectionId` uses `Platform:TrendyolGo:BaseUrl`, whatever its seller or store. A real restaurant's connection, and a look-alike with the pilot's seller and store, stay on production.
- The connection whose id is `PlatformConnectionId` uses exactly the stage API, but only while it is still the active Trendyol GO connection of the configured `SellerId` and `StoreId`. Otherwise its request fails before credentials are read and no API is called, so the stage seller's credentials never reach production and nothing reaches stage by mistake.
- The routing does not depend on the webhook's setting. To stop calling the stage API, deactivate the connection in Wasla.
- With `ProviderApiBaseUrl` unset, no connection is routed. The test shop's connection is then an ordinary connection on the deployment's production API, and polling would send the stage seller's credentials there. Deactivate the connection before `ProviderApiBaseUrl` or `PlatformConnectionId` is removed or changed, never after.

A tenant has at most one connection per platform, so the test shop's connection is never in the same tenant as a restaurant's Trendyol GO connection.

No committed settings file has this section or the webhook's; a test checks every `appsettings*.json`.

## Operator commands

Run with the deployment's own CLI and the configuration above (see [../operations/cli.md](../operations/cli.md#trendyol-go-webhook)). The command goes with step 3 of [the design](provider-webhooks.md#trendyol-go-meal-webhook-for-every-restaurant-was-175).

```text
meal-webhook-integrator --action create --name <name> --token-file <path>
meal-webhook-integrator --action update|show|enable|disable|test-order --name <name> --token-file <path>
```

Every integrator action requires `ProviderApiBaseUrl` to be exactly the stage API and `ReceiverBaseUrl` to be exact, as above. The integrator client talks only to the stage API.

- **`create`.**
  - Takes the seller's credentials from the test shop's encrypted platform connection.
  - Registers `ReceiverBaseUrl` (there is no command-line URL), a 5000 ms timeout and all seven documented events at `/{type}`, with a newly generated 256-bit header secret.
  - Writes the integrator token to `--token-file`: a new file, owner read/write only, never overwritten.
  - Prints only the SHA-256 to configure as `TrendyolGoMealWebhook:SecretSha256:0`.
  - Neither the secret nor the token is shown.
- **`update`.** Moves an existing integrator to `ReceiverBaseUrl` with Update Integrator (`PUT .../webhook/{integratorName}/update`, documented for Meal on stage, checked 2026-12-18).
  - Sends nothing when Get Integrator already reports exactly the expected registration, or when the integrator does not serve exactly the configured seller.
  - Otherwise sends the whole registration: `ReceiverBaseUrl`, the 5000 ms timeout, all seven events at `/{type}` and a **new** header secret. The documentation does not say what an omitted field becomes, and Wasla never knew the previous secret, so every update replaces it.
  - Prints the new SHA-256, also when Trendyol GO answers an error, because the update may still have taken effect. Until it is configured and the Api restarted, the Api answers the integrator's deliveries with 401.
  - Reads the integrator back. If it is not exactly the expected registration, an enabled integrator is disabled and the command exits 2. Sellers and the enabled state are not part of the update.
- **`show`, `enable` and `test-order`.** Each reads Get Integrator and fails closed unless the registration is exactly the expected one:
  - the base URL is `ReceiverBaseUrl`, with no user info, port, query or fragment;
  - the timeout is 5000 ms;
  - the integrator serves exactly the configured seller;
  - exactly the seven documented events are registered, each to its own `/{type}`, and nothing else.

  `show` prints every difference and exits 3. `enable` enables nothing while there is a difference; after enabling it reads the integrator back and disables it again unless it is then enabled with exactly that registration. `test-order` requests nothing unless the integrator is enabled with exactly that registration. The integrator's `secrets` are never read.

## Existing deployment

The test shop runs on the existing Wasla deployment, not beside it. Read-only facts of that deployment it depends on (checked 2026-10-27; see [../operations/linux-vds-runbook.md](../operations/linux-vds-runbook.md)):

- **Api exposure.** Wasla.Api listens on loopback. The [webhook site](../operations/linux-vds-runbook.md#provider-webhook-site) forwards `https://api.wasla.tr/webhooks/trendyol-go/meal/{eventType}` unchanged to the same path in Wasla.Api. During the move, the panel site also forwards the previous `https://app.wasla.tr/api/webhooks/trendyol-go/meal/{eventType}` to that route, without a redirect. Confirm the certificate and registration before enabling delivery.
- **Provider API.** The deployment's `Platform__TrendyolGo__BaseUrl` is the production Trendyol GO API, and `wasla-preflight` refuses any other value. That stays as it is: only the test shop's connection uses the stage API, through `TrendyolGoMealWebhookPilot__ProviderApiBaseUrl` ([Provider API routing](#provider-api-routing)).
- **Tenant.** The test shop needs its own tenant and one Trendyol GO connection for the stage seller. It cannot share a restaurant's tenant (one connection per platform), and a restaurant's tenant would show stage test orders on its Live Screen.

## Moving the receiver to api.wasla.tr (WAS-305)

The integrator was registered on 2026-11-03 with `https://app.wasla.tr/api/webhooks/trendyol-go/meal`, which a location added by hand on the panel site forwarded to the Api's former route `/api/webhooks/trendyol-go/meal`. The receiver's route is now `/webhooks/trendyol-go/meal`, the public path on `api.wasla.tr`. The move keeps delivery working at every step and can go back at every step:

1. **Release, Nginx and configuration together**, in the release window ([runbook](../operations/linux-vds-runbook.md#moving-the-trendyol-go-pilot-receiver)). The panel site's transition location forwards the registered URL to the new route, so delivery continues with the old registration. `ReceiverBaseUrl` becomes `https://api.wasla.tr/webhooks/trendyol-go/meal`; `show` then reports the registered base URL as the one difference.
2. **Reachability.** A POST to both URLs plus `/created` without the header answers 401 from the Api (`X-Trace-Id` present), and the Api logs `/webhooks/trendyol-go/meal/created` for both.
3. **`update`**, then set the printed hash as `TrendyolGoMealWebhook:SecretSha256:0` and restart the Api. `show` must exit 0; if it reports the integrator disabled, `enable`.
4. **`test-order`.** The `created` event must arrive through `api.wasla.tr` (its Nginx access log, not the panel's), appear in `meal-webhook-inbox` as Processed / `Reconciled`, and give exactly one order on the test tenant's Live Screen.
5. **Clean-up, after the verification and with its own approval:** remove the transition location from the panel site and the transition path from the validation.

**Going back** while the transition location exists: set `ReceiverBaseUrl` to `https://app.wasla.tr/api/webhooks/trendyol-go/meal`, run `update` (another new secret), set its hash and restart the Api, then `show`. A release that predates the move has no `update`, so return the registration this way before such a release is started again.

## Trying a webhook on stage

Prerequisites:
- `TrendyolGoMealWebhook:Enabled` is true, with the stage integrator's hash in `SecretSha256`. The webhook is then on for every restaurant, but only registered sellers send events.
- The receiver URL answers over HTTPS through Nginx.
- `show` reports exactly the expected registration, and the integrator is enabled.

1. **Reachability.** A POST to `ReceiverBaseUrl` + `/created` without the header answers 401 from the Api (not 404 from Wasla.Web).
2. **Test order.** Request one with `meal-webhook-integrator --action test-order`. This is the documented endpoint that sends Meal webhooks. A test order placed some other way, for example from the stage partner panel, is not documented to send a webhook. Use one only to observe what it does.
3. **Delivery.** Within seconds `meal-webhook-inbox` lists a `created` event for the test package, under the test shop's tenant.
4. **Processing.** It reaches Processed / `Reconciled` with an order id, and the order is on the test shop's Live Screen. `AlreadyKnown` means that polling was faster.
5. **Independent evidence.** The stored event is the proof of webhook delivery: its `Received` time, its event type and its `Deliveries` count. An order that only polling imported has **no** event and does not count as a webhook success.
6. **Optional.** Cancel the stage order to observe `cancelled` (`StatusApplied`) or `unsupplied` (`Reconciled`), and the order Cancelled.

Record what was observed in [Stage observations](#stage-observations): headers, content type, response codes accepted, retry timing, duplicates, event order, and whether `supplierId`/`storeId` matched.

## Switching it off

- Set `TrendyolGoMealWebhook__Enabled=false` and restart Api and Worker: the receiver answers 404 and nothing is processed, for every restaurant. Polling is unaffected, so no order is lost.
- Disable the integrator with `--action disable`.
- Remove the `TrendyolGoMealWebhookPilot` settings only after the test shop's connection is deactivated (see [Provider API routing](#provider-api-routing)).

## Stage observations

These were observed on stage and are not contract. They may change without notice. What they say about processing describes the pilot's code of that time.

**2026-11-03, two test orders.**
- **Setup:** the existing deployment on release `94acc764`. One test tenant and its stage seller's connection, with an integrator created and enabled through the CLI.
- **Test orders:** two, each requested with `meal-webhook-integrator --action test-order`, at 15:29Z and 15:34Z.
- **Request proof:** the integrator's TLS ClientHello named only `stageapi.tgoapis.com`. Both API hosts resolve to the same Cloudflare addresses, so an address alone does not show which one is used.

| Topic | Observed |
|---|---|
| Events sent | Only `created`, one per test order. No other event followed within 10 minutes; both orders stayed `Created` (Wasla New) |
| Duplicates | Every `created` was delivered **twice**, the copies within 0.1 s of each other. For the first order the second copy came while the first was still being answered, so it was not a retry after a slow or failed answer. Both copies had the same package id and `timestamp`, so they deduplicated to one event with `Deliveries=2` |
| Authentication and content type | The configured header secret was accepted (no 401), and the body was accepted as `application/json` (no 415). The request's user agent was `fasthttp` |
| Acknowledgement | 200 with an empty body. No delivery was repeated after a 200 |
| Answer time | The first order's two deliveries took 2.8 s and 3.3 s to answer. These were the first stored events after the Api started, so a cold start is the likely cause. The second order's took 106 ms and 59 ms, inside the registered 5000 ms timeout |
| Package id and `timestamp` | The package `id` is a 64-character hex string, not a number. `orderCode` is numeric. `timestamp` was an integer about 1 s before receipt, and it was used as the event time |
| Seller and store | The `created` payload's `supplierId` and `storeId` matched the configured seller and store, so no event was Rejected |
| Processing | Each event reached Processed / `Reconciled` on the first attempt, 1 to 4 s after receipt. The targeted reconciliation found the test package on the stage API and created the order; the polling passes before and after it imported nothing |
| Orders | Exactly one order per package, with no duplicate idempotency key. Both orders appeared on the tenant's Live Screen |

**2026-11-03, cancelling the second test order.** The order was cancelled from the Trendyol GO side at about 15:52Z, 19 minutes after it was created. The first test order was not cancelled and received no further event.

| Topic | Observed |
|---|---|
| Event sent | `unsupplied`, not `cancelled`. Its path was `/unsupplied` and its own `status` the documented `UnSupplied`. No `cancelled` event arrived |
| Duplicates | Delivered **twice**, within 0.1 s, and deduplicated to one event with `Deliveries=2`, as with `created` |
| Answer time | 783 ms and 864 ms, both 200 |
| Processing | Processed / `StatusApplied` on the first attempt, 3 s after receipt. The order became Cancelled in Wasla, with platform status `UnSupplied` |
| Webhook or polling | The webhook made the change. `CancelledAt` was set at 15:52:47.6Z, while the event was being processed. The next polling pass that returned the package started at 15:52:49.7Z |
| Polling afterwards | That pass counted one updated order, so polling changed the order once more after the webhook had cancelled it. Its change version is 3: stored, the webhook's status change, and that pass. The fields the pass wrote are not recorded |

**2026-11-03, accepting the first test order.** The order was accepted outside Wasla at about 16:38Z; Wasla's Web and Worker logged no accept action.

| Topic | Observed |
|---|---|
| Event sent | None. No request reached the receiver, and the inbox gained no event. The documented event types have none for acceptance |
| Polling | The next pass returned the package and counted one updated order. The order became Accepted in Wasla, with platform status `Picking`. `AcceptedAt` (16:38:49.9Z) falls within that pass (16:38:49.8–50.0Z) |
| Conclusion | Polling, not the webhook, carries acceptance. Its delay is the polling interval |

**2026-11-03, provider-side status actions.** Two more test orders, requested with `meal-webhook-integrator --action test-order` at 17:53Z and 17:56Z, and the first test order. The seller-side status changes the documentation lists are:
- `picked` (Picking) and `invoiced` (Invoiced);
- `manual-shipped` and `manual-delivered`, documented as valid only for restaurants that deliver with their own couriers;
- `unsupplied`, with a restaurant reason id (621–627) and the package's item ids.

`Cancelled` is documented as a cancellation that does not come from the restaurant, so no seller call causes it. The stage API accepts calls only from authorized IP addresses. The actions were therefore made through Wasla's own order actions on the deployment, which call those endpoints with the connection's credentials. Wasla then sets its own status after the provider's success, so in these tests the webhook or polling could only confirm a status, never set it first.

| Topic | Observed |
|---|---|
| Test order creation | Each `created` event arrived 69 s after the request, not within seconds as before. Each was delivered twice in the same second and deduplicated (`Deliveries=2`). The fourth order's answers took 7 ms and 16 ms. The polling passes before the events imported nothing |
| Processing retry | The third order's event was Processed / `Reconciled` on its first attempt, about 1.5 s after receipt. For the fourth, the targeted reconciliation 0.2 s after receipt did not yet return the package (`PackageNotVisibleException`). The retry 10 s later found it and created the order, as the processing schedule documents. The next polling pass returned it and inserted nothing |
| Acceptance (`picked`) | Accepting the third order (17:55:13Z) succeeded on the stage API. No webhook arrived. Wasla's action set Accepted. The next polling pass (37 s later) returned platform status `Picking` and counted one updated order |
| Prepared (`invoiced`) | Marking the first and third orders ready (17:52:33Z, 17:59:22Z) succeeded on the stage API. No webhook arrived. Wasla's action set Ready, and the next polling pass returned platform status `Invoiced` |
| Restaurant cancellation (`unsupplied`) | Rejecting the fourth order from Wasla failed twice with HTTP 400 from the stage API. Wasla sends `reasonId` 0 and an empty `itemIdList`, while the documentation requires a listed reason id and the item ids. The order stayed New in Wasla and `Created` on stage, and no webhook arrived. The `unsupplied` webhook itself was observed earlier, after a cancellation made on the Trendyol GO side |
| Courier events | None. Both orders stayed `Invoiced`, for 38 and 31 minutes, with no `pickupEtaCalculated`, `courierNearby`, `shipped` or `delivered` event. So stage did not simulate a courier for them, and the pilot's Ignored outcome for courier events was not observed on a real delivery |
| `manual-shipped`, `manual-delivered` | Not tested. Wasla refuses Hand to courier and Delivered for platform-courier orders before any provider call. A direct call would need the seller's credentials outside Wasla. The documentation limits both endpoints to restaurants with their own couriers |
| `cancelled` | Not observed. The fourth order, left unaccepted on stage, was not cancelled within 33 minutes |

Not yet observed: Trendyol GO's retry timing after a failure or non-2xx answer, event ordering, `cancelled`, `shipped`, `delivered`, `courierNearby` and `pickupEtaCalculated`.

## Related docs

- [provider-webhooks.md](provider-webhooks.md)
- [../orders/synchronization.md](../orders/synchronization.md)
- [../operations/cli.md](../operations/cli.md)
