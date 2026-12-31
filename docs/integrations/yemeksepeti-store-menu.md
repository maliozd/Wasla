# Yemeksepeti store, menu and opening hours: contract research (WAS-284)

## Purpose and scope

What the Delivery Hero POS Integration Middleware offers for WAS-284 items 2 to 4, and what Wasla builds from it:

- close the store with a reason and reopen it;
- set a product on or off sale;
- show opening hours and special days read-only.

It also records what the documentation says about an unreachable POS, the risk WAS-284 names. Accept and reject are WAS-306 ([yemeksepeti-direct.md](yemeksepeti-direct.md)). Marking an order ready and picked up are WAS-318 to WAS-320. The command model every write follows is M1 ([platform-store-management.md](platform-store-management.md)).

This research sent no request to Delivery Hero or Yemeksepeti. Every statement below comes from the sources in the table: S1 to S6 read on 2026-12-22, S7 received on 2026-12-24, unless it says otherwise.

| # | Source | Version |
|---|---|---|
| S1 | Middleware API, `https://integration-middleware.stg.restaurant-partners.com/apidocs/middlewareExternalApi.yaml`, rendered at `/apidocs/pos-middleware-api` | OpenAPI 3.1, `info.version` 1.0.0 |
| S2 | Its shared components, `/apidocs/shared-components.yaml` on the same host | — |
| S3 | Plugin API, `/apidocs/pluginApi.yaml`, rendered at `/apidocs/pos-plugin-api` | OpenAPI 3.0, `info.version` 1.0.0 |
| S4 | Integration guide, `https://integration.foodpanda.com/en/documentation/` (client-rendered; read in a browser) | — |
| S5 | Restaurant Integration API, `https://developers.deliveryhero.com/documentation/pos.html` ("Direct Flow", "Update Availability", "Post-production agreement") | — |
| S6 | The two real orders of the test restaurant (2026-12-21 and 2026-12-22), key names only | — |
| S7 | Yemeksepeti's e-mail answer to three WAS-333 questions | 2026-12-24 |

## Summary

| WAS-284 item | What the contract has | Verdict | Issue |
|---|---|---|---|
| 2. Close with a reason, reopen | A read and a write of the restaurant's availability, with reasons and durations (S1, S2) | Supported. Built on the M1 branch lane. A test restaurant's status cannot be changed; the first real test is on a pilot restaurant (S7) | WAS-334 |
| 3. Product on or off sale | A per-item write. No menu read; the read of unavailable items is "in development" (S1). Catalog Import and Item Availability are not used in Türkiye (S7) | Not built: not offered in Türkiye | WAS-336 (cancelled) |
| 4. Opening hours, read-only | No read. Schedules exist only inside a full catalog push, a write (S1), and Catalog Import is not used in Türkiye (S7) | Stopped: no API | WAS-337 |
| Risk: "unreachable" | No heartbeat. The reachability call is deprecated. The middleware notifies the plugin of availability changes (S1, S3, S5) | Notifications planned; questions open | WAS-335, WAS-333 |

The questions for Yemeksepeti are in WAS-333. The answers received so far are in [Answers from Yemeksepeti](#answers-from-yemeksepeti-2026-12-24).

## Answers from Yemeksepeti (2026-12-24)

The owner sent Yemeksepeti three of the WAS-333 questions on 2026-12-24: whether the availability calls can be enabled for Wasla and where to send them; whether there is a way to read the menu and the products currently off sale; and how long a restaurant has to accept an order, whether an unaccepted order is cancelled, and whether repeated misses close the restaurant.

Yemeksepeti answered the same day (S7):

1. **Store status.** Test restaurants are open in production but hidden from customers, so their status cannot be changed. Store status is to be tested on the first pilot restaurant once Wasla is live. The answer does not say whether the availability calls are enabled for Wasla, nor which host serves them.
2. **Menu.** Catalog Import and Item Availability are not used in Türkiye, for legal reasons. Restaurants manage their menus in Yemeksepeti's Partner panel.
3. **Time to accept.** An order not accepted within 10 minutes is cancelled with `NO_RESPONSE`. Whether such cancellations then close the restaurant, and for how long, differs per restaurant; the restaurant's Yemeksepeti team or sales representative can tell.

What follows for Wasla:

- **Store availability (WAS-334).** The test restaurant cannot verify the branch lane. The first real read, close and reopen move to the first pilot restaurant, still with the owner's approval and the other [release prerequisites](platform-store-management.md#yemeksepeti-branch-lane-was-334).
- **Product sale status (WAS-336).** Not built, and WAS-336 is cancelled. Wasla has no Yemeksepeti menu lane, and pushing a menu with Submit Catalog is not an option either.
- **Opening hours (WAS-337).** Still no read. Schedules exist only inside a catalog push, which is not used in Türkiye.
- **Accepting orders.** A restaurant has 10 minutes to accept a Yemeksepeti order in Wasla, by hand or through Auto Approve. The middleware's cancellation reaches Wasla as `ORDER_CANCELLED` ([yemeksepeti-direct.md](yemeksepeti-direct.md#flow)); one with the reason `NO_RESPONSE` has not been observed yet. The answer does not say from which moment the 10 minutes run, nor whether a pre-order has the same time; the Live Screen counts from the order time ([../orders/live-screen.md](../orders/live-screen.md#time-left-to-accept-a-new-order-was-367)).
- **Still open in WAS-333:** the chain code (one value or one per restaurant), the host of the availability calls, the close options a Yemeksepeti restaurant gets, what sets `UNREACHABLE`, whether the middleware sends availability notifications, and which address takes the maintenance notice.

## Store availability (item 2)

### Calls

**Read:** `GET /v2/chains/{chainCode}/remoteVendors/{posVendorId}/availability` (S1, "Availability Status GET"), with the bearer token of `/v2/login`.

The answer is an array with one entry per Delivery Hero platform the restaurant is on. An entry has:

| Field | Meaning (S1) |
|---|---|
| `availabilityState` | `OPEN`, `CLOSED`, `CLOSED_UNTIL`, `CLOSED_TODAY`, `INACTIVE` or `UNKNOWN` |
| `changeable` | Whether the restaurant may change the current state, "e.g. the platform may have closed the restaurant and does not want the restaurant to be able to open up again by itself" |
| `closedReason` | Why it is closed |
| `closedUntil` | For `CLOSED_UNTIL` only: when it opens again, returned in UTC (`Z`) |
| `nextOpeningAt` | The next opening, "if vendor hasn't been closed by check-in" |
| `checkinAt` | A check-in the restaurant has not made yet |
| `platformKey`, `platformRestaurantId`, `platformId`, `platformType` | Which platform and which restaurant on it |
| `availabilityStates`, `closingReasons`, `closingMinutes` | The only values a following write may use |

Other answers:

- `204`: "the request is acknowledged, but the result is not yet available. Please retry in a couple of seconds."
- `400`, `403` ("Authenticated user is not authorized for this chain"), `404` and `500`, each with an `Error` body (`code`, `message`).

**Write:** `PUT` on the same path (S1, "Availability Status PUT").

- The documentation asks the plugin to read first: "verifying that the `changeable` property is true otherwise the request will be unsuccessful."
- Open (S2, `PosAvailabilityOpenPUTRequest`): `availabilityState` `OPEN`, `platformKey` and `platformRestaurantId`, both taken from the read.
- Close (S2, `PosAvailabilityClosePUTRequest`): the same fields, plus `closedReason`, which is required and one of the read's `closingReasons`. `closingMinutes` "works only with `CLOSED_UNTIL`" and is one of the read's `closingMinutes`.
- Answers: `200` without a body; `400`, `403`, `404` and `500` with an `Error` body.

**Close reasons.** The examples offer a restaurant `TOO_BUSY_KITCHEN`, `TOO_BUSY_NO_DRIVERS`, `UPDATES_IN_MENU`, `TECHNICAL_PROBLEM`, `CLOSED` and `OTHER`. The full list also has reasons the platform sets, such as `UNREACHABLE`, `TOO_MANY_REJECTED_ORDERS`, `ORDER_FAILURE`, `CHECK_IN_REQUIRED` and `HOLIDAY_SPECIAL_DAY` (S1, `VendorClosedReason`).

**Durations differ by platform.** The three examples in S1 offer `CLOSED_UNTIL`, `CLOSED` and `OPEN`; `CLOSED_UNTIL` and `OPEN`; and `CLOSED_UNTIL`, `CLOSED_TODAY` and `OPEN`. What a Yemeksepeti restaurant is offered is not documented. Only a read of a live restaurant, or Yemeksepeti, can tell (WAS-333).

**Enablement.** The tag of these calls says: "Please contact your point of contact on Ops side to enable this feature for your integration" (S1). Until Delivery Hero confirms it, the calls may be refused for Wasla. Yemeksepeti's answer (S7) does not confirm it: it says a test restaurant's status cannot be changed and that store status is to be tested on the first pilot restaurant.

**Identifiers.**

- `posVendorId` is the Remote ID (S2), the connection's store id.
- `chainCode` "identifies the POS group of restaurants on the Middleware side", is "defined during on-boarding process with Delivery Hero Ops team", and "must be a value hardcoded on the plugin side" (S2). The guide instead lists a chain code per restaurant chain (S4).
- Yemeksepeti sent a chain code with the test restaurant. Wasla does not store it yet, and the order dispatch carries none (S6). Whether one value serves all of Wasla's restaurants is asked in WAS-328 and WAS-333.

**Limits.** S1 documents no request limit for these calls.

### How it fits M1

The M1 branch lane works for Yemeksepeti without a new model:

- The branch read is one `GET`.
- A command sends one `PUT`. The client reads once before it, for `platformKey`, `platformRestaurantId`, `changeable` and the offered values.
- The read-back, the Unknown window and the Worker's observation are further `GET`s.

What WAS-334 builds, and the choices it makes, is described in [platform-store-management.md](platform-store-management.md) once it lands. The plan:

- **Chain code.** The connection's `SupplierId`, which the provider contract already describes as "the supplier (chain) id". The M1 store identity then covers the chain code too: a command whose chain or Remote ID changed is cancelled. A connection without it is "not configured" and sends nothing. The restaurant's connection form does not show the field for Yemeksepeti; setting it belongs to the operator flow of WAS-328.
- **Status.** `OPEN` is open. `CLOSED`, `CLOSED_UNTIL` and `CLOSED_TODAY` are closed. `INACTIVE`, `UNKNOWN` and any other value are unknown, never open or closed.
- **One entry.** Only an answer with exactly one platform entry is used. None is "store not found". Several make the read unusable, logged: Wasla does not guess which platform is meant.
- **`204`.** Repeated at most twice, two seconds apart, inside one read.
- **Close.** The operator picks a reason and a duration from those the read offered. A timed closure that ends by itself shows as a change made outside Wasla, which M1 already describes as a change "from the platform itself".
- **Not changeable.** The card offers no action, and the client sends nothing.
- **Reason not stored.** The requested reason is sent but not stored on the command: that needs a TenantDb column, an owner decision. The card shows the reason from the platform's read.
- **Credentials.** The same credential and token path as order status updates, so the WAS-328 move of the plugin credentials applies to store calls too.

## Product sale status (item 3): not offered in Türkiye

**Yemeksepeti's answer** (S7): Catalog Import and Item Availability are not used in Türkiye, for legal reasons, and restaurants manage their menus in the Partner panel. The per-item write below is therefore not usable for Yemeksepeti, and WAS-336 is cancelled. The findings below stay as the record of the contract.

**What exists.**

- A per-item write: `PUT /v2/chains/{chainCode}/vendors/{posVendorId}/catalog/items/availability` (S1, "Update catalog item availability").
  - `items` are "POS Catalog Item Ids".
  - `type` is `ITEM` or `TOPPING`.
  - `isAvailable` is true or false.
  - `willBeAvailable` is optional: `NEXT_BUSINESS_DAY`, or `AT_TIMESTAMP` with `atTimeStamp`.
  - `globalEntityId` is required by the schema, yet described as "should be provided if available or can be ignored if unavailable".
  - Answers: `204` when every item succeeded; `200` for a partial success, with a status per platform restaurant (`Success`, `Failed`, `Not Supported`); `400`, `401`, `500` and `502`.
- POS item ids. The guide maps POS product ids (`remoteCode`) to platform products through Submit Catalog, or by hand through the Delivery Hero contact (S4, FAQ). The test restaurant's orders carry `products[].remoteCode` and `selectedToppings[].remoteCode` (S6), so its menu has POS ids that Delivery Hero mapped. Wasla never pushed a catalog.

This corrects the earlier note that Yemeksepeti supports a full-catalog push only: a per-item availability write exists.

**What is missing.**

- **No menu read.** No call lists a restaurant's products. Submit Catalog pushes full catalogs only ("The support of partial updates is planned for the near future"), the import logs tell an import's status, and the platform-vendors read is "coming soon, not yet implemented" (S1).
- **No supported read-back.** `GET /v2/chains/{chainCode}/vendors/{posVendorId}/catalog/items/unavailable` is "[IN DEVELOPMENT]" and "only listed for completion" (S1).

**Why it stops.** Under M1 a screen lists the platform's products and never shows a write as done without a read. Wasla could list only the products seen in past orders, and could not verify any write. Building it would mean guessing.

**Not reopened** unless Yemeksepeti offers Catalog Import or Item Availability in Türkiye. Wasla pushing its own catalog is not an option while Catalog Import is not used there (S7).

## Opening hours and special days (item 4): stopped

- Neither S1 nor S3 has a call that reads a restaurant's weekly hours or its special days.
- Schedules exist only as `ScheduleEntry` items of a full catalog sent with Submit Catalog, a write. For "Pandora related platforms like Yemek and Foodpanda" an entry may not cross midnight (S1).
- The availability read carries `closedUntil` and `nextOpeningAt`, not a schedule. Special days appear only as the closure reason `HOLIDAY_SPECIAL_DAY` (S1, S3).

There is no API for read-only hours, so WAS-337 waits for one (WAS-333). Catalog Import, the only place schedules appear, is not used in Türkiye (S7). The Yemeksepeti branch card shows no working hours.

## Unreachable POS and Wasla outages (the WAS-284 risk)

**No heartbeat.** Neither API has a call the plugin makes regularly to show it is alive, nor one the middleware polls.

**The reachability call is deprecated.** `PUT /v2/chains/{chainCode}/remoteVendors/{posVendorId}/posReachabilityStatus` (`online` or `offline`) took a restaurant on- or offline. S1 says:

- "Integrations that currently not using this endpoint should not start to using it."
- "we recommend creating your own solution based on the availability API".
- It supports Foodora, Foodpanda and Talabat only.

**What a Direct-flow POS is asked to do** (S5): "POS Clients should inform Delivery Hero and send unreachable status for this specific vendor, if vendor is not reachable from POS System", and send a reachable status when it is back. A Direct-flow POS should also be able to mark the restaurant "closed/busy for X amount of time (optional)".

**What makes Delivery Hero set `UNREACHABLE` is not documented,** nor whether it reopens the restaurant by itself. What is documented about a plugin outage:

- Order dispatch: on `429` or a `5xx` the middleware retries up to 10 times, at least 30 seconds apart, from 35 seconds up to 240 seconds with jitter (S3).
- After the retries, and for an order nobody accepts or rejects in time, Delivery Hero cancels the order ([yemeksepeti-direct.md](yemeksepeti-direct.md#flow)). For Yemeksepeti the time is 10 minutes and the reason `NO_RESPONSE`; whether such cancellations close the restaurant, and for how long, differs per restaurant (S7).
- The integration may be disabled while a technical issue lasts and the plugin's contact does not respond (S4).
- Planned maintenance needs a notice at least 24 hours ahead, compulsory for the Direct flow (S4, S5). S4 names `log_vendor_pos_integrations@deliveryhero.com` and S5 `log-vendor-pos@deliveryhero.com`; WAS-333 asks which applies.

**Availability notifications.** The plugin API has `PUT /remoteId/{remoteId}/availability` (S3, "Update Vendor Availability"), which the middleware calls on the plugin:

- The body has a `timestamp` and `closures[]`, each with a `reason` (`UNREACHABLE` and `READY_TO_GO_ONLINE` among them), a `start`, an optional `end` (none means permanent) and `changeable`. An empty list, or closures that all start in the future, means open.
- The plugin acknowledges at once and handles the update afterwards. The same event may come more than once, and one older than the known state is ignored.
- Answers: `200`, `401`, `404`, `500` and `502`.
- Wasla.Api does not implement it: a request there gets `401` from the Api's default policy ([yemeksepeti-direct.md](yemeksepeti-direct.md#endpoints-waslaapi)). Whether the middleware sends these to Wasla is unknown.

**What Wasla does about it:**

1. **See the closure** (WAS-335): receive the notifications, record them as observations of the store, and show a platform closure with its reason ("Ulaşılamıyor") on the store card.
2. **Reopen** (WAS-334): when the platform reports the closure as changeable, the restaurant reopens from the same card.
3. **Planned downtime:** send the 24-hour notice before a maintenance window.
4. **Not built without an owner decision:** Wasla does not close restaurants on its own. During its own outage it cannot, and closing them before planned maintenance changes live restaurants.
