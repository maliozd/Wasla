# Yemeksepeti Direct flow (WAS-306)

## Purpose and scope

How Wasla works as a Yemeksepeti restaurant's POS through the Delivery Hero POS Integration Middleware, Direct flow:

- The middleware pushes each order to Wasla.
- The restaurant accepts or rejects it in Wasla.
- The middleware reports cancellations.

This page covers the plugin endpoints in Wasla.Api, the Remote ID routing, connecting a restaurant by its Yemeksepeti link or code (WAS-328), the middleware client in `Wasla.Integrations`, pickup orders (WAS-320), marking an order ready (WAS-338), taking products out of an order (WAS-375), the settings and what is not verified. Store availability, product sale status and opening hours are WAS-284: what the middleware offers for them, and what Wasla builds, is in [yemeksepeti-store-menu.md](yemeksepeti-store-menu.md). The public host is WAS-305.

Sources (read 2026-12-18):

- the POS Plugin API (`apidocs/pos-plugin-api`, `pluginApi.yaml`, `pluginOrder.yaml`);
- the POS Middleware API (`apidocs/pos-middleware-api`, `middlewareExternalApi.yaml`, `shared-components.yaml`);
- the integration guide (`integration.foodpanda.com/en/documentation`).

Everything below is checked against those documents and against tests with synthetic data. One order of the test restaurant was received and accepted against the production middleware on 2026-12-21 ([what is verified](#release-and-verification)).

## Flow

1. **Order.** The middleware sends `POST {base}/order/{remoteId}`. Wasla checks the request, stores the order and answers `200` with `{"remoteResponse":{"remoteOrderId":"<Wasla order id>"}}`.
2. **Decision.** The restaurant accepts or rejects in Wasla, by hand or through Auto Approve. Wasla sends `order_accepted` or `order_rejected` to the order's `callbackUrls.orderAcceptedUrl` or `orderRejectedUrl`.
   Auto Approve runs only after Wasla has answered the order (WAS-339). The order is stored with its approval owed, and Wasla accepts it right after the answer has been sent. If Wasla.Api stops in between, the Worker's recovery accepts it (WAS-178), unless the order arrived over an hour ago (WAS-345, [synchronization.md](../orders/synchronization.md#age-limit-for-automation-was-345)). An accept made while the middleware still waits for the answer could fail, and an approval whose result is unknown is never sent again.
3. **Status updates.** The middleware sends `PUT {base}/remoteId/{remoteId}/remoteOrder/{remoteOrderId}/posOrderStatus` for later changes, cancellations included.

In the Direct flow there is no Delivery Hero tablet. An order that is not accepted within 10 minutes is cancelled by Delivery Hero with the reason `NO_RESPONSE`; whether such cancellations close the restaurant, and for how long, differs per restaurant (Yemeksepeti, 2026-12-24, [yemeksepeti-store-menu.md](yemeksepeti-store-menu.md#answers-from-yemeksepeti-2026-12-24)). The Live Screen warns when 4 minutes are left and rings when 2 are left ([../orders/live-screen.md](../orders/live-screen.md#time-left-to-accept-a-new-order-was-367)). Not known: from which moment the 10 minutes run, and whether a pre-order has the same time. The body's `expiryDate` is not that limit: in both real orders it was 2 hours after `createdAt`, and Wasla does not read it. Delivery Hero also cancels an order after its retries when Wasla does not answer. Planned downtime needs a 24-hour notice to Delivery Hero (integration guide).

## Endpoints (Wasla.Api)

`YemeksepetiWebhookController`, route prefix `webhooks/yemeksepeti`:

- The public address is `https://api.wasla.tr/webhooks/yemeksepeti`, with the same path inside Wasla.Api.
- Exactly that base URL never reaches Wasla.Api: the [webhook site](../operations/linux-vds-runbook.md#provider-webhook-site) answers `GET` and `HEAD` with 200 `OK` and any other method with 405, for a reachability check. The routes below it, the trailing-slash `/webhooks/yemeksepeti/` included, go to Wasla.Api. The table below lists the Api's answers.
- The endpoints are anonymous for cookie authentication. `TenantResolutionMiddleware` skips the prefix, because the receiver chooses the tenant itself.
- Bodies, tokens and customer data are never logged. While the [provider exchange capture](food-platforms.md#provider-exchange-capture) is on, each request and Wasla's answer are also written to its own files, without headers and for at most 30 days.

| Request | Answer |
| --- | --- |
| Receiver off (`YemeksepetiDirect:Enabled=false`) | `404` |
| No valid middleware JWT | `401` |
| Body that is not JSON, not an order, or larger than `MaxBodyBytes` | `400` with `{"reason":"TECHNICAL_PROBLEM","message":"json-not-readable" / "order-validation-error…" / "payload-limit-exceeded"}` |
| Order for a Remote ID without a matching active connection | `400` with reason `TECHNICAL_PROBLEM`, message `unknown-remote-id`. A Remote ID that no setup holds is also listed for operators ([below](#orders-for-an-unknown-remote-id)). No tenant setting refuses an order (WAS-343) |
| Order stored (new or repeated) | `200` with the `remoteOrderId` |
| Storing failed (database) | `500`; the middleware retries up to 10 times |
| Status update for an order Wasla does not have under that Remote ID | `404`. An inactive connection is no reason: its stored orders still get their status (WAS-343) |
| Status update without a `status` | `400` |
| Status update applied or acknowledged | `200` |
| `GET /webhooks/yemeksepeti/ready`, Wasla's own check of the address ([below](#whether-orders-arrive-was-344)) | `204` without a body; `404` while the receiver is off. It needs no token, reads no data and names no restaurant |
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
| Short code | `shortCode`, as `ShortOrderCode` (at most 32 characters; a longer one is left out, never cut) |
| Ordered at | `createdAt` |
| Customer | `customer.firstName` + `lastName`; `customer.mobilePhone`; `comments.customerComment` as the note (printed on the receipt above the products), without the payment words ([below](#payment-words-in-the-note-and-the-directions-was-394)) |
| Address | `delivery.address` for vendor-delivery orders only, with its number, floor and flat named ([below](#the-address-text-and-the-flat-was-394)). Own-delivery and pickup orders have none. The workplace (`company`) is a part of its own after the flat, left out when another part already says the same |
| Address parts and location (WAS-365) | `street`, `number`, `building`, `entrance`, `floor`, `flatNumber`, `deliveryArea`, `deliveryMainArea`, `city`, `postcode`, `latitude` and `longitude` of `delivery.address`, each in its own field beside the address text ([the fields and rules](../orders/lifecycle.md#address-parts-and-location-was-365)). None for own-delivery and pickup orders, whatever the object holds. One real vendor-delivery order (2026-12-21) had the location as numbers and every one of these fields except `flatNumber` and `deliveryArea`; no map link is sent |
| Address directions | `delivery.address.deliveryInstructions`, as `CustomerAddressDirections` (at most 500 characters), apart from the address text (WAS-330; before it, the instructions were appended to the address) and without the payment words ([below](#payment-words-in-the-note-and-the-directions-was-394)). The receipt prints them under the address; for an older Print Bridge the receipt payload keeps them in the address text ([print-bridge.md](print-bridge.md#dates-theme-and-accessibility)) |
| Pickup code and time (WAS-320) | `pickup.pickupCode` when not empty (the plugin API calls it optional, empty by default; at most 64 characters) and `pickup.pickupTime`. Shown on the order detail |
| Pre-order | `preOrder`, only when it is a JSON `true` or `false` |
| Planned times | `delivery.expectedDeliveryTime` and `delivery.riderPickupTime`, as `ExpectedDeliveryAt` and `CourierPickupAt`. A year outside 2000 to 2099 is a placeholder and reads as absent |
| Door code | `delivery.address.intercom`, as `CustomerDoorCode`, apart from the address text (at most 255 characters; a longer one is left out) |
| VAT | `price.vatTotal`, as `VatAmount`. `grandTotal` stays the total |
| Discount | The sum of the order-level `discounts[].amount`, as `DiscountAmount`; the deprecated `price.discountAmountTotal` only when that list is missing or empty. The `discounts` of products and toppings are not added. A sum of 0, or a list with an amount that cannot be read, is no discount |
| Unavailable item | `products[].itemUnavailabilityHandling`: `REMOVE`, `REDUCE_QUANTITY`, `CALL_CUSTOMER_AND_REPLACE` or `CANCEL_ORDER`. The contract expects more values; an unknown one is left out. [What it is worth](#the-wish-for-a-missing-product) |
| Fulfillment mode (WAS-318) | The plugin API's order type (`YemeksepetiOrderType`): `expeditionType` `pickup` → customer pickup; `delivery` with a `delivery.riderPickupTime` (Own Delivery Order, a Delivery Hero rider) → platform courier; `delivery` with `riderPickupTime` null (Vendor Delivery Order) → restaurant courier; any other shape → unknown ([food-platforms.md](food-platforms.md#fulfillment-mode-was-318)) |
| Money | `price.grandTotal` (total), the sum of `price.deliveryFees`, `price.subTotal` or the sum of the items |
| Payment | `payment.status` `paid` → Paid and online payment; otherwise `pending`, and the method from clear words in the free-text `payment.type` (cash/nakit, card/kart, online), else Unknown. Meal cards: [below](#meal-cards-in-paymenttype-was-378) |
| Items | `products`: `name`, `quantity`, `unitPrice`, `paidPrice` (the line's amount, without its paid toppings), `comment`; `selectedToppings` and their `children` as options, each with its own `price` |
| Status | `RECEIVED` (New) |
| Raw payload | the whole body; accept and reject read the callback addresses and times from it |

### The address text and the flat (WAS-394)

Yemeksepeti's address form and two test orders (seen 2026-12-31) showed which box arrives where: "Sokak numarası" in `number`, "Apartman" in `building`, "Kat" in `floor`, "Şirket" in `company`, and **"Daire" in `entrance`**. `flatNumber` was empty in every order. `YemeksepetiAddress` writes the text (all values invented):

`Örnek Sk. No: 28, Güneş Apt, Kat: 2, Daire: 3 / Örnek Ltd / Esentepe Şişli, İstanbul 34394`

- The words are Turkish in every language, on the screens and the receipt, because the address is Turkish.
- A missing part takes its label with it. A value that already says what it is ("3. kat", "Daire 5", "D:5") gets no second label.
- The building is left out of the text when it only repeats the street number, as customers often type it. Its field keeps it.
- When `flatNumber` is filled too, it is the flat and `entrance` is a part of its own before the floor, without a label. No such order has been seen.
- The address parts follow the same rule: the flat is stored in `CustomerAddressFlat`.
- Orders stored before this keep their text and parts: no migration, and a repeated dispatch of the same address neither writes nor announces a change. An address that Yemeksepeti changed is written by these rules.

### Payment words in the note and the directions (WAS-394)

Yemeksepeti writes the payment method into two customer texts. Four real orders showed it (deliveries and pickups; the texts here are invented):

- `comments.customerComment` was exactly `payment.type`, for example "Kapıda Kredi/Banka Kartı".
- `deliveryInstructions` was "1 | zil bozuk, arayın; Kapıda Kredi/Banka Kartı": a first part, " | ", what the customer typed for the courier, "; " and `payment.type`. `floor` and `entrance` were both "1".

**What the box is** (yemeksepeti.com, seen 2026-12-31): the customer writes `deliveryInstructions` in the box "Kuryeye Not" of the address form, with the hint "örn. zili çalmayınız!". The note for the kitchen is another box, "Ürün Notu", one for each product, and arrives as `products[].comment`. So the text belongs to the address and is not an order note. The screens call it "Kuryeye not" (`Orders.Details.CourierNote`), while Trendyol Go's text stays "Adres tarifi"; `AddressDirectionsWording` decides by platform. The Live Screen's Board does not show it.

The mapper compares only with the order's own `payment.type`, exactly after trimming, never with a list of words. Without a `payment.type` it cuts nothing. From a `payment.type` in which Wasla reads no method ("Kapıda Ödeme") it does not cut the words either: the screens then show "—" and the receipt has no payment line, so the customer's texts are the only place where the courier finds them.

- **Note:** equal to `payment.type` is no note; a "; " + `payment.type` at the end is cut.
- **Directions (the note for the courier):** the same ending is cut, also when the customer typed nothing. The first part before " | " is the flat again (the box "Daire"). It is cut only when it equals the order's `entrance`, where the flat arrives, or `floor`, which are in the address already; otherwise it stays, because it may be the customer's own text. A repeated value alone is no directions.
- Everything else stays as the customer wrote it, also a text with the payment words in the middle. The raw payload is stored as it came.

The note was the only place that said "Kapıda", so the payment itself says it now: [food-platforms.md](food-platforms.md#trendyol-go-payment-and-meal-cards-was-354), "Money still to be collected".

Orders stored before this keep their texts: there is no migration, and a repeated dispatch with the same texts neither writes nor announces a change. If something else in the order changed, that is written and the two texts still stay. A note or directions that Yemeksepeti itself changed are read by these rules.

### Meal cards in payment.type (WAS-378)

A meal card must not show as "Kredi Kartı". **The words are Wasla's guess:** the contract calls `payment.type` free text that "may change" and lists no value, no public document names a meal card there, and no real Yemeksepeti meal card order has been seen. The two orders captured with a payment at the door both say "Kapıda Kredi/Banka Kartı". `YemeksepetiPaymentText` reads whole words, in either case and with I, İ, ı and i as one letter:

| `payment.type` | `pending` | `paid` |
| --- | --- | --- |
| One known brand | `MealCard` with the brand, and the form only when the text also says kart/card, kod/code or mobil/mobile: "Kapıda Multinet", "Kapıda Multinet kartı" | `OnlinePayment` with the brand: "Online Ödeme (Multinet)" |
| "Yemek Kartı", "Meal Card", or two brands | `MealCard` without a brand: "Kapıda yemek kartı" | `OnlinePayment` |
| "Kapıda Kredi/Banka Kartı", cash, online | `CreditCard`, `Cash`, `OnlinePayment` | `OnlinePayment` |
| Nothing Wasla knows | `Unknown`: the screens show "—" and the receipt has no payment line | `OnlinePayment` |

- **Brands:** Multinet, Pluxee or Sodexo, Edenred or "Ticket Restaurant" ("Ticket" alone is none), Setcard, Metropol, Paye or Payekart, Tokenflex, iWallet. A card in the brand's own name ("Setcard") is not a form.
- **Learning the real words.** A text with a word Wasla does not know is logged once, for a new order only, as the warning `Unknown words in a Yemeksepeti payment.type`, also when the method was read from its other words ("Kapıda Falan Kart" is still `CreditCard`). The log has the text alone: at most 40 characters, with every digit as `#`. The text is never shown to a user.
- Storage and texts are those of Trendyol GO's meal cards ([food-platforms.md](food-platforms.md#trendyol-go-payment-and-meal-cards-was-354)). An order stored before this is corrected only when Yemeksepeti delivers it again.

The short code, the pre-order flag, the planned times, the door code, the workplace, the VAT, the discount and the unavailable-item wish are information: a missing, blank or unreadable value leaves the order without it and never refuses the order. How they are stored and shown: [../orders/lifecycle.md](../orders/lifecycle.md#pre-orders-requested-time-door-code-vat-discount-and-unavailable-items). Not read: a removed-ingredient marker, because the contract has none.

No discounted Yemeksepeti order has reached Wasla yet, and the amounts of the contract's example do not agree with each other. Whether the product prices have the discount taken off is therefore not known; the screens and the receipt work it out per order ([the rule](../orders/lifecycle.md#pre-orders-requested-time-door-code-vat-discount-and-unavailable-items)).

**Paid toppings are beside `paidPrice`, not in it.** In the four real orders captured by 2026-12-31 the products and their toppings, nested ones included, added up to `price.subTotal`, and `grandTotal` was that with `vatTotal` on top. Two of the four had paid toppings. The contract says that `unitPrice` leaves toppings and VAT out, and describes `subTotal` as the total before the VAT, the fees and the discount. The mapper stores the amounts as they come; what is made of them is [the rule above](../orders/lifecycle.md#pre-orders-requested-time-door-code-vat-discount-and-unavailable-items).

**A paid topping counts for each unit of its product** (test orders of 2026-12-31): two of a menu hold its paid toppings twice in the total. **Not known:** how the topping's own `quantity` counts when it is above 1.

**The VAT comes in two forms** (test orders of 2026-12-31). In earlier orders it stood on top: `subTotal` was the products and toppings, and `grandTotal` that with `vatTotal`. Since the test restaurant's prices contain the VAT, `grandTotal` is the products and toppings, `vatTotal` is inside it, and `subTotal` is net. Both forms exist, so nothing may assume one of them; [the rule above](../orders/lifecycle.md#pre-orders-requested-time-door-code-vat-discount-and-unavailable-items) shows a VAT row only when it explains the total.

After the order is stored, the receiver completes the restaurant's setup if it is not yet connected ([Connecting a restaurant](#connecting-a-restaurant-was-328)). A failure to record that is logged; the order stays stored and acknowledged.

`OrderSyncService.IngestPushedOrderAsync` stores the order through the same `OrderIngestion` as polling:

- Platform + `ExternalOrderId` idempotency;
- the store check;
- Auto Approve and the automatic receipt.

A repeated or concurrent dispatch of the same order updates or leaves the existing order and answers with the same `remoteOrderId`. It never creates a second order. An order whose products have changed since is left as it is, so a repeated dispatch brings nothing back (WAS-375).

`test: true` orders are stored like any other. Test orders must go to a test tenant, never to a live restaurant's tenant.

### The wish for a missing product

`products[].itemUnavailabilityHandling` is what the customer wants when a product is missing. It is a wish that Wasla shows and acts on ([lifecycle.md](../orders/lifecycle.md#on-yemeksepeti)), not a limit of the platform: the middleware took products out with each of the three values below ([what was seen](#taking-products-out-of-an-order-was-375)).

yemeksepeti.com keeps the choice for each product, but in every order seen until 2026-12-31 all products carry one value:

| The customer chose | Arrives for every product as |
| --- | --- |
| "Take it out" for every product | `REMOVE` |
| "Cancel the whole order" for every product | `CANCEL_ORDER` |
| Different choices for different products (seen in two test orders) | `CALL_CUSTOMER_AND_REPLACE` |

So `REMOVE` and `CANCEL_ORDER` can be taken at their word, and `CALL_CUSTOMER_AND_REPLACE` can also mean that the choices differ. `REDUCE_QUANTITY` was never seen. A topping can carry a value of its own (seen once); Wasla does not read it.

### Orders for an unknown Remote ID

A dispatched order for a Remote ID that no setup holds (a retired one included) belongs to no known restaurant. It is refused like any other miss and stored in no tenant database. After the middleware JWT check, its identifiers go to `YemeksepetiUnroutedOrders` in CentralDb for operators:

- the Remote ID of the path;
- the middleware's order id (`token`);
- the order code (`code` or `shortCode`);
- the Yemeksepeti restaurant code (`platformRestaurant.id`);
- the test flag, and when it arrived.

Never the customer, the address, the items or the body. The middleware retries, so a repeated delivery of the same order counts on the same row. A failure to record it is logged and does not change the answer. A refused order for a known Remote ID (inactive connection, a tenant whose connection names another Remote ID) is logged and marks that restaurant ([below](#whether-orders-arrive-was-344)); one for a tenant Wasla Orders does not serve is only logged.

### Whether orders arrive (WAS-344)

The Worker fetches nothing from Yemeksepeti, so its pass cannot say whether orders arrive. Wasla keeps two pieces of evidence for the [Live Screen badge](../orders/live-screen.md#yemeksepeti-in-the-badge-was-344). They count once Yemeksepeti has mapped the restaurant; before that the badge and the Panel say that the setup is under way.

**The check of the public address, shared by every restaurant.** `YemeksepetiWebhookMonitor` in Wasla.Web requests `{YemeksepetiDirect:PublicBaseUrl}/ready` once a minute, the way Yemeksepeti reaches Wasla: DNS, TLS, Nginx, then Wasla.Api. Only the receiver's own `204` counts: Nginx answers the base address itself with 200, and 502 while Wasla.Api is stopped.

- It calls only Wasla's own address, never Yemeksepeti or Delivery Hero. It sends no secret and names no restaurant, follows no redirect, uses no proxy and gives up after 5 seconds.
- Two failed checks in a row, or no good one for 3 minutes, count as not working. After Web starts, the checks come every 10 seconds until the first good one, for at most 12 checks, because Web may be up before Wasla.Api.
- It is not a provider exchange, so the [capture](food-platforms.md#provider-exchange-capture) writes no file for it. Wasla.Api logs these requests at Debug. Web logs one Error when the address stops working and one Information line when it works again.
- The result lives in Web's memory: no table, and no dependence on the Worker.
- It runs on the server itself. It does not see an outage of the whole server, nor one between Yemeksepeti and the server; an outside monitor is WAS-29. It does not show that `YemeksepetiDirect:PluginSecret` is the right one either.
- In Mock mode, or without `PublicBaseUrl`, nothing is requested. In Real mode without it, Web logs one warning at start and every Yemeksepeti connection shows an issue: nothing shows that its orders arrive.

**The last order Wasla did not take, per restaurant.** When an authenticated dispatch for a known Remote ID is answered with 400 or 500, `YemeksepetiOrderFailureRecorder` writes the time to the restaurant's setup, `YemeksepetiRestaurantLinks.LastOrderFailureAtUtc` in CentralDb. The next order Wasla takes for it, a repeated one included, clears it.

- It is written after the answer has been sent, so it neither changes nor delays the answer. If it cannot be written, that is only logged.
- It is in CentralDb, so an unreachable tenant database is recorded too. With CentralDb unreachable nothing can be recorded; the badge then shows an issue anyway while Web cannot read CentralDb either.
- A 401, a Remote ID no setup holds and a tenant Wasla Orders does not serve mark nobody. Neither does a failed status update: its order is already in Wasla.

### Status updates

- `ORDER_CANCELLED` applies a Cancelled observation.
- `ORDER_PICKED_UP` means the order left the restaurant. On a customer pickup it applies a Delivered observation (`DELIVERED`, with `DeliveredAt`): the customer has the order (WAS-320). On any other order, an unknown mode included, it applies an on-the-way observation (`DISPATCHED`), as before.
- Neither moves an order back from a later or final status.
- **The rider at the restaurant (WAS-376).** Only for an order the platform's rider collects that has not left yet; for any other order they are acknowledged and change nothing. They change only what the screens say about the courier ([../orders/lifecycle.md](../orders/lifecycle.md#the-platform-couriers-expected-arrival-was-357)), never the status, a sound or a receipt. Read in the POS Plugin API (`OrderStatusUpdated`) on 2026-12-27:

  | Status | Said |
  | --- | --- |
  | `COURIER_ARRIVED_AT_VENDOR` | "Kurye geldi" |
  | `SHOW_RIDER_WAITING_WARNING` | "Kurye restoranda bekliyor" |
  | `HIDE_RIDER_WAITING_WARNING` | "Kurye geldi" again: the contract has no notice that a rider left |

  The two waiting notices carry `occurredAt`. The newest counts (`Order.CourierWaitingNoticeAt`), so one that arrives late undoes nothing. `riderWaitingWarnings` (`waitingStartsAt`, and `waitingFeeAppliesAt`, from when a waiting fee applies) is not read; the contract does not say who pays it or how much. **Not verified:** none of the three has been seen, on staging or in production.
- **The result of a product modification (WAS-375).** `PRODUCT_ORDER_MODIFICATION_SUCCESSFUL` and `PRODUCT_ORDER_MODIFICATION_FAILED`: [Taking products out of an order](#taking-products-out-of-an-order-was-375).
- Other statuses are acknowledged and change nothing.
- They are applied even when the tenant's Yemeksepeti connection is inactive (an internal state; no restaurant switch sets it, WAS-343): the order already exists, so a cancellation or a pickup is never answered `404` and lost. A new order on an inactive connection is refused.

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
- Once the setup is mapped the store is locked (WAS-347): another restaurant on Yemeksepeti is a [store change request](store-change-requests.md). Applying it retires the setup and starts a new one for the new link or code with a new Remote ID, which the connection takes as its store id; the operator then sends and maps it as for a new restaurant.
- The generic connection path (the platform connection form and `POST /api/platform-connections`) neither creates nor edits a Yemeksepeti connection. It answers `PlatformConnections.Yemeksepeti.ConnectsByLink`. Activating, deactivating and removing work as for any connection.
- The services are `IYemeksepetiConnectionService` (the restaurant's side) and `ICentralAdminYemeksepetiService` (the operator's side, with the list of [orders for an unknown Remote ID](#orders-for-an-unknown-remote-id)).

### The restaurant's page

`/platform-connections/yemeksepeti` (`YemeksepetiConnectionController`, Owners only, Figma 2812:5535):

- Without a Yemeksepeti connection it is the form: one field, the restaurant's link or code. It has no credential, store id, Remote ID or password field, and the browser is told not to fill it in.
- With one it shows the four steps (`YemeksepetiSetupSteps`): "Talep alındı", "Yemeksepeti tanımlıyor", "İlk sipariş bekleniyor", "Bağlı".
  - The badge says "Onay bekliyor", "Sipariş bekleniyor", "Hazır" or "Hata".
  - Under the steps: the link the restaurant gave and the request time, or once connected, the time of the last order.
  - A problem names its reason and what to do. When the restaurant fixes it ("Yemeksepeti bu bağlantıyla bir işletme bulamadı"), "Bağlantıyı düzelt" opens the form again with the same Remote ID. While the setup can still be corrected, a "Değiştir" link does the same.
  - Order intake, and removal, as on every connection's page. Order intake has no switch (WAS-343): its row says that the orders always reach Wasla and that a restaurant that does not want orders closes its store on the platform. It offers no Store status link, because Wasla cannot close a Yemeksepeti store yet (WAS-333, WAS-334). The removal dialog names the link, never the Remote ID.
- Once the setup is mapped, a "Mağaza değişikliği" card offers the [store change request](store-change-requests.md) with the new link or code, and shows the latest request's status.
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
  - "Sorun bildir": before mapping "Yemeksepeti bu bağlantıyla bir işletme bulamadı", after it "Sipariş tanınmayan bir Remote ID ile geldi".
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
- The store availability calls (WAS-334) authorize through the same login and cache (`AuthorizeAsync`), so a change to where the credentials come from applies to both.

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
- No delivered report exists: Yemeksepeti confirmed on 2026-12-26 that `order_picked_up` is the last status a restaurant sends ([The restaurant's own courier](#the-restaurants-own-courier-was-319)).
- A `409` on accept (for example an order already cancelled) is reported as a failed action. The contract's retry for `ASSIGNED_TO_TRANSPORT`/`WAITING_FOR_ACKNOWLEDGEMENT` is not implemented.

## Pickup orders (WAS-320)

A pickup order (`expeditionType` `pickup`) is collected by the customer at the restaurant. Wasla stores it as a customer pickup ("Gel Al"), with its pickup code and time ([Storing an order](#storing-an-order)).

**Handover.** When the customer has collected a ready pickup order, the restaurant presses "Picked up by customer" (Orders list, Live Screen, detail panel). `OrderDeliveryPolicy` allows it for a Yemeksepeti customer pickup from `ReadyForPickup` only, and the order goes to `Delivered` without `OnTheWay`. Wasla sends Update Order Status with `{"status":"order_picked_up"}` (`shared-components.yaml`, `OrderStatusUpdateRequest`, title `order_picked_up`: the status is the only field) to the order's `callbackUrls.orderPickedUpUrl`:

- The contract: "Status `order_picked_up` is only allowed to be used for vendor delivery and pickup orders" (`middlewareExternalApi.yaml`, Update Order Status). The client refuses an Own Delivery Order (a Delivery Hero rider) and an order whose stored payload shows no order type, before any request or credential. For a vendor-delivery order the same status reports that the restaurant's own courier left ([below](#the-restaurants-own-courier-was-319)).
- The callback address passes the same check as accept and reject (`Platform:Yemeksepeti:CallbackBaseUrl`, else the login host; `https` only, no user info), and the stored payload's `token` must be the order's id. The bearer token is the same middleware login.
- Answers: the contract lists 200, 400 (`INVALID_ORDER_STATUS`, `ORDER_NOT_FOUND`, `INVALID_REQUEST`), 401, 403, 409 and 500. A 2xx is success; anything else fails the action.

**Never sent twice (recorded call).** Before the call, under the order action claim, Wasla writes and commits `Order.ProviderCallTarget = Delivered` with `ProviderCallStartedAt`. Then:

| Outcome | What Wasla does |
| --- | --- |
| 2xx | Records `Delivered` and clears the record in one conditional write; one `ChangeVersion`, one notification |
| Failed before sending (the client refused the order or its callback, missing credentials) or refused for its authentication (401, 403) | Clears the record; the action fails with `Orders.OrderActionFailed` and may be tried again |
| Anything else: no answer, a timeout, another HTTP answer | Keeps the record; the action answers `Orders.ProviderStepUnconfirmed` ("the result could not be confirmed; Wasla will not send it again; check the platform's panel") |
| A later press while the record names `Delivered` and the order is still `ReadyForPickup` | Refused with `Orders.ProviderStepUnconfirmed` before any request |
| Provider success, then the local write fails | The record stays, so a retry is refused the same way |

An order left with an unconfirmed handover waits for the middleware: `ORDER_PICKED_UP` makes it `Delivered`, `ORDER_CANCELLED` makes it `Cancelled`. Wasla shows no special state for it beyond the refusal message. Whether Delivery Hero sends `ORDER_PICKED_UP` after a vendor's own `order_picked_up`, and whether it closes an uncollected pickup order by itself, is not documented (the second is asked in WAS-70).

**Mark ready.** "Ready" on a pickup sends nothing to the middleware ([Mark ready](#mark-ready-was-338)), so a pickup goes New → Preparing → ReadyForPickup → Delivered with two provider calls: `order_accepted` and `order_picked_up`.

**Not verified:** no handover has been sent to the staging or production middleware. The tests use an in-memory middleware (`YemeksepetiDirectReceiverTests`) and a recording handler (`YemeksepetiDirectUnitTests`).

## The restaurant's own courier (WAS-319)

A Vendor Delivery Order (`expeditionType` `delivery`, `riderPickupTime` null or empty) is carried by the restaurant's own courier. When the courier leaves, the restaurant presses "Courier left" on the Orders list, and the order goes `ReadyForPickup` → `OnTheWay`. Yemeksepeti's answers of 2026-12-26 settle the meaning: `order_picked_up` is sent when the restaurant's courier leaves, and neither side ever reports the delivery.

- **Courier left** sends `{"status":"order_picked_up"}` to the order's `callbackUrls.orderPickedUpUrl`, with the same callback, token and answer rules as the pickup handover above (`MarkShippedAsync`). An order without that address skips the event, as the contract says, and still moves on in Wasla. The client refuses every other order type before any request or credential.
- The call is recorded before it is made (`ProviderCallTarget = OnTheWay`) and never sent twice. The middleware's own `ORDER_PICKED_UP` settles a lost answer; Wasla expects it for these orders too and does not depend on it.
- **Delivered** sends nothing. The restaurant may press it for any delivery on the way, a Delivery Hero rider's too; otherwise Wasla closes the order one hour after it left. An `ORDER_CANCELLED` that arrives later wins. The rules are in [lifecycle.md](../orders/lifecycle.md#a-delivery-no-platform-reports-was-319).

**Not verified:** no departure has been sent to the staging or production middleware. That Yemeksepeti sends `ORDER_PICKED_UP` for an own-courier order is accepted, not observed; the first real one is the check. The tests use an in-memory middleware (`YemeksepetiDirectReceiverTests`) and a recording handler (`YemeksepetiDirectUnitTests`).

## Mark ready (WAS-338)

"Ready" (Preparing → ReadyForPickup) depends on the order type the stored dispatch body shows (`YemeksepetiOrderType`):

| Order type | What Wasla sends | Why |
| --- | --- | --- |
| Own Delivery Order (`delivery.riderPickupTime` set, a Delivery Hero rider) | `POST` to the order's `callbackUrls.orderPreparedUrl` (`/v2/orders/{token}/preparation-completed`), without a body; nothing when the order has no such address | "Mark an order as prepared": "The endpoint should only be used when the order is delivered by Delivery Hero riders"; "In cases when the URL is not present, you should skip this event" (`middlewareExternalApi.yaml`). The contract defines no request body |
| Pickup, Vendor Delivery Order | Nothing; the order becomes ready in Wasla only | `orderPreparedUrl`: "Only applicable for orders that are being handled by Delivery Hero riders" (`pluginOrder.yaml`). No rider waits for them |
| No order type in the stored body | Nothing; the action fails before any request | Not a documented shape, so no guess |

- The prepared address passes the same callback check as accept, reject and the handover, with the same login token.
- Answers: 200 `{"code":"OK"}`, 401, 404, 409 `INVALID_ORDER_STATUS` (for example an order already cancelled), 500. A 2xx is success; anything else fails the action and the order stays Preparing.
- The call is [recorded before it is made](../orders/lifecycle.md#recorded-provider-calls-was-320): an answer that is lost is never followed by a second call, and the rider's pickup (`ORDER_PICKED_UP`, which moves the order on the way) or a cancellation settles the order. Trendyol GO's Mark ready is not recorded and keeps its behavior.
- Before WAS-338 the button failed on every Yemeksepeti order (`NotSupportedException`); production logged that on 2026-12-22.
- **Open:** the contract asks integrators to check with their local contact whether the endpoint applies (asked to Yemeksepeti). The test restaurant's first delivery order had `riderPickupTime` null and an address, the shape of a Vendor Delivery Order, so "Ready" sends nothing for such an order. If Yemeksepeti's own rider orders arrive in that shape in Türkiye, their riders are never told the food is prepared; this needs Yemeksepeti's confirmation.
- A Vendor Delivery Order then waits in Ready until its courier leaves ([The restaurant's own courier](#the-restaurants-own-courier-was-319)).
- **Not verified:** no `preparation-completed` has been sent to the staging or production middleware. The tests use an in-memory middleware and a recording handler.

## Taking products out of an order (WAS-375)

"Modify Order Products" of the POS Middleware API and "Update Order Status" of the POS Plugin API (read 2026-12-26 and 2026-12-31). What Wasla makes of it, with the states, the one repetition and the rules of what may go, is in [lifecycle.md](../orders/lifecycle.md#on-yemeksepeti).

**The request.** `YemeksepetiFoodPlatformClient.RemoveItemsAsync` sends one `POST` to the order's `callbackUrls.orderProductModificationUrl`, with the same login and the same address check as accept and reject:

```json
{"modifications":{"products":[{"id":"…","remoteCode":"…","modification":{"type":"REMOVAL"}}]}}
```

- `id` and `remoteCode` are the product's own from the stored order. The client checks the line's name and quantity, and sends nothing when they differ, when an id names two lines, or when nothing would be left.
- The contract requires both. A product without a `remoteCode` is therefore never asked for (`YemeksepetiProducts.CodesOf`), and the dialog says why. The same holds for two lines with one `id`, with a reason of its own. A restaurant is registered with "Menü Mapping: Evet veya Hayır", normally "Hayır" for Wasla, which has no product codes. Every product of the test restaurant had a `remoteCode`; whether it is there without a mapping is not known.
- Fewer of a product is `{"type":"CHANGE","properties":["quantity"]}` with `quantity` as the number that is **left**, a text above "0", as in the contract's example. `Platform:Yemeksepeti:ReduceQuantityEnabled` lets it through; it is off.
- A single topping cannot be taken out in Wasla.
- By the contract only after the accept, and one modification at a time: "Make sure you receive the response … before making a new request". A change sent together with the accept is possible there; Wasla does not do it.

**Its answer.** 202 (the request was taken over), 400, 401, 404, 500, and 409 when another modification is running or the order's state does not allow it.

**The result** comes as a status update to the plugin endpoint:

| Status | Carries | Wasla |
| --- | --- | --- |
| `PRODUCT_ORDER_MODIFICATION_SUCCESSFUL` | `updatedOrder`, the order in the shape of the dispatch, "mandatorily sent" | Takes its `products`, `price` and `discounts` (`YemeksepetiChangedOrder`). Products are matched by `id`, then by name and unit price. An order that cannot be read in every part Wasla needs is not used at all, and the log says which part, never its content |
| `PRODUCT_ORDER_MODIFICATION_FAILED` | An error code in `message`, for example `INVALID_TOTAL_PRICE_CHANGE`, `UNKNOWN_PRODUCT_ID`, `PARTIAL_REMOVAL_NOT_ALLOWED` | Logs the code as a warning. The screens say only that Yemeksepeti did not accept it |

**What the updated order leaves out of a product.** No real updated order was seen yet, so Wasla does not take silence for a change. For a product with the same `id`, once in the stored and once in the updated order (`YemeksepetiChangedOrder.KeepWhatIsLeftOut`):

| Field | Missing or null | Explicitly empty |
| --- | --- | --- |
| `comment`, `remoteCode`, `itemUnavailabilityHandling` | The stored value stays | The stored value stays. Taking another product out is no reason to empty them, and a note about an allergy that vanishes does more harm than one that stays too long |
| `selectedToppings` | The stored toppings stay | No toppings: they are part of the price, which is the notice's too |
| Quantity, prices, total | Never carried over: the updated order is then not used | The same |

A product that comes with a new `id` keeps nothing, because nothing says that it is the same one.

**Seen** (test restaurant, 2026-12-31). One `REMOVAL` for each choice, each once, after the accept, and **outside Wasla**. Each was answered with 202 and followed by `PRODUCT_ORDER_MODIFICATION_SUCCESSFUL`:

| The product's choice | The notice came | Also seen |
| --- | --- | --- |
| `REMOVE` | After about two seconds | The 202 has an empty body |
| `CALL_CUSTOMER_AND_REPLACE` | After three seconds | The lower total on Yemeksepeti's side |
| `CANCEL_ORDER` | In the same second | The other product stays, and the order is not cancelled |

Wasla's own screens have not taken a product out of a real order yet.

**Cancelling an accepted order** is not possible in Wasla: `order_rejected` with `ITEM_UNAVAILABLE` applies before the accept only. The dialog says so for a `CANCEL_ORDER` product. Before the accept the order is rejected as always, with that reason.

**What a real order still has to show.** Each needs the owner's own yes:

1. The body of that notice: whether `updatedOrder` is there and has the dispatch's shape, whether the products keep their `id`, their notes and their toppings, and what total, VAT and discount it states. Until then the order may end in "total not known".
2. A removal through Wasla's own screens, for each of the three choices, with a paid topping, a discount and a second product taken out afterwards.
3. The first real restaurant's order: whether its products have a `remoteCode` without a menu mapping. Without it no product can be taken out in Wasla.
4. A refusal: which code comes, and whether a 409 comes instead.
5. A request for a product that is already out: the case of the one repetition.
6. Whether the middleware sends the notice again when Wasla does not answer it.
7. An order with `REDUCE_QUANTITY`, and fewer of a product (`CHANGE`), before `ReduceQuantityEnabled` goes on.
8. The new amount for an order that is paid at the door.

## Settings

| Key | Where | Meaning |
| --- | --- | --- |
| `Platform:Yemeksepeti:BaseUrl` | `wasla.env` | The middleware of the credentials' environment, for the login. Default: staging, `https://integration-middleware.stg.restaurant-partners.com`. The example file has the production host |
| `Platform:Yemeksepeti:CallbackBaseUrl` | `wasla.env` | The one https origin that accept and reject may go to, when it is not the login host. Empty by default. In Real mode the hosts refuse to start with a value that is not an https origin |
| `Platform:Yemeksepeti:TokenPath` | committed | `/v2/login` |
| `Platform:Yemeksepeti:PluginUsername`, `:PluginPassword` | `secrets.env` | Wasla's plugin username and password for the middleware login, for every restaurant (WAS-328). Read by Web, Api and Worker (accept and reject run in each). Secrets; never logged or shown |
| `Platform:Yemeksepeti:ReduceQuantityEnabled` | optional | Lets the restaurant take some units of a product out when the customer chose `REDUCE_QUANTITY` for it (WAS-375). Default off: it was never tried. Read by Web and Worker |
| `YemeksepetiDirect:Enabled` | `wasla.env` | Receiver on or off (default off) |
| `YemeksepetiDirect:MaxBodyBytes` | optional | Default and maximum 1 MiB |
| `YemeksepetiDirect:PluginSecret` | `secrets.env` | The JWT secret. A secret; never logged |
| `YemeksepetiDirect:PublicBaseUrl` | committed (Web, Production), `wasla.env` | The receiver's public address, `https://api.wasla.tr/webhooks/yemeksepeti`, which Wasla.Web checks (WAS-344). Must be https (http only on loopback) without user info, query or fragment, or Web refuses to start. Empty by default elsewhere |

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

**The release that brings WAS-375 (taking products out).** It has no switch: with the release every Yemeksepeti restaurant has the button. So the first removal through Wasla's own screens is made on an order of the test restaurant, with the owner's yes, before the release reaches any other restaurant. What to look at is listed under [What a real order still has to show](#taking-products-out-of-an-order-was-375).

**Not yet verified:**

- Reject and cancellation with a real order, and an accept through `CallbackBaseUrl` itself.
- The middleware's IP allow-list.
- Each further step needs the owner's approval.

**Tests:**

- `YemeksepetiDirectReceiverTests`: the real Api pipeline over SQLite, Real mode against an in-memory middleware for accept and reject; the `ready` answer, and which failed orders mark which restaurant (WAS-344).
- `YemeksepetiWebhookMonitorTests`: the check of the public address against a local server. `YemeksepetiOrderIntakeTests`: the badge's rule and its reader. `YemeksepetiSetupScreensTests`: Platform connections, the Panel and the Live Screen say the same about each setup status, over HTTP in Real mode. `LiveScreenYemeksepetiBadgeBrowserTests` (headless Chromium): the four situations in one open page, and the badge at 390 to 1,280 px, right to left and dark.
- `YemeksepetiDirectUnitTests`: token, mapper, settings, client.
- Taking products out (WAS-375): the tests named in [lifecycle.md](../orders/lifecycle.md#taking-a-sold-out-product-out-of-an-order-was-375).
- `YemeksepetiConnectionWebTests` (the real tenant pipeline: the form in four cultures, every state, correction, roles, antiforgery, another tenant, Help), `YemeksepetiSetupStepsTests` and `YemeksepetiConnectionBrowserTests` (headless Chromium: layouts at 1440 and 390 px, Arabic right to left, both themes, badge contrast) cover the restaurant's page.
- `YemeksepetiConnectionAdoptionTests` and `CliAdoptYemeksepetiConnectionTests` cover the move of a connection made before WAS-328: plan, apply, a second run, a partial run, refusals, and output without a credential.
- `AdminYemeksepetiSetupsWebTests` covers the operator's pages over real HTTP: four cultures, the steps, a stale step, the unknown-Remote-ID list, sign-in and antiforgery.
- `YemeksepetiSetupRulesTests`, `YemeksepetiConnectionServiceTests` and `CentralAdminYemeksepetiServiceTests` (WAS-328): the link or code, the generated Remote IDs, the restaurant's request and correction, two restaurants never sharing a Remote ID, no credential in a restaurant's row, the operator's steps, over SQLite. SQLite does not prove SQL Server locking.
