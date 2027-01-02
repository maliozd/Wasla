# Order lifecycle

**Owns:** canonical order statuses, operator transitions, provider calls, Worker sync upsert/merge, and note field semantics.

**Does not own:** Live Screen UI ([live-screen.md](./live-screen.md)), frontend module layout ([../frontend/architecture.md](../frontend/architecture.md)), live receipt print status ([../architecture/realtime.md](../architecture/realtime.md)).

---

## Purpose

Document how Wasla stores and advances restaurant orders from platform sync and operator actions. Source is authoritative; this file does not invent a state machine beyond what the code enforces.

---

## Current implementation

### Canonical statuses

`Wasla.Domain.Enums.OrderStatus` (`src/Wasla.Domain/Enums/OrderStatus.cs`):

| Value | Enum |
| --- | --- |
| 0 | `New` |
| 1 | Retired (was `Accepted`, see below); never reused |
| 2 | `Preparing` |
| 3 | `ReadyForPickup` |
| 4 | `OnTheWay` |
| 5 | `Delivered` |
| 6 | `Cancelled` |
| 7 | `Failed` |

Raw platform strings remain on `Order.PlatformStatus`. Mapping into these values is `DefaultOrderStatusMapper` (`src/Wasla.Infrastructure/Platform/Mapping/DefaultOrderStatusMapper.cs`), per platform (Yemeksepeti, Trendyol GO, plus mock/legacy labels). Unknown Trendyol strings default to `New` with a warning log. Which Trendyol GO strings are known, and how they are compared, is the provider's list `TrendyolGoPackageStatus`; the mapper decides the status each one means.

### Acceptance starts preparation (WAS-185)

Accepting an order means starting to prepare it. The restaurant's workflow is New → Approve → `Preparing` → Mark ready → `ReadyForPickup` → `OnTheWay` → `Delivered`, with no waiting step between approval and preparation and no Start preparing action.

- **Every acceptance moves a New order to `Preparing`:** manual approval, auto-approval (both `OrderActionService.TryApproveAsync`) and a provider-side acceptance seen by synchronization. Acceptance statuses map to `Preparing`: Trendyol GO `Picking` (the seller accepted the package with the `picked` call; Trendyol GO has no separate preparation status), the Turkish mock label `Onaylandı`, and the legacy lowercase Yemeksepeti mock strings `confirmed` / `accepted`. Yemeksepeti `RECEIVED` stays `New`: it is the order arriving, not an acceptance. Raw provider strings stay on `Order.PlatformStatus` unchanged.
- **There is no `Accepted` status.** `OrderStatus` and the API's `OrderStatusDto` no longer have it. Its value 1 is retired and never reused, and every other value keeps its number, so stored rows and API values keep their meaning. The Web and API status filters match the requested status exactly: Preparing returns only `Preparing` orders, and the API refuses `status=1` or `status=Accepted` with HTTP 400 like any unknown value. No migration ran. Orders and practice orders (`GuidedDemoSession`) stored as `Accepted` before WAS-185 were test data, deleted separately before the rollout. A row still holding 1 is in no active status: no screen lists it as active and no action applies to it.
- **Acceptance stays a business event.** Removing the status does not remove acceptance: the provider accept call (`IFoodPlatformClient.AcceptOrderAsync`), `Order.AcceptedAt`, the receipt setting (`AutoPrintReceiptOnAutoApprove`) and the receipt-on-acceptance pipeline (`IOrderReceiptCreationService.TryCreateOnOrderAcceptedAsync`) are unchanged. Since WAS-178 that pipeline creates the order's first receipt only ([synchronization.md](synchronization.md#new-order-automation-after-a-stop-was-178)).
- **Milestone and receipt:** `AcceptedAt` is set when a New (or newly inserted) order reaches preparation, and never moved afterwards: Mark ready and the later steps keep it. The automatic kitchen receipt is created once per acceptance: after a successful manual approval (`OrdersController.Approve`), after a successful auto-approval (`OrderAutoApproveService`), or by synchronization when a New or inserted order's merged status reaches preparation. An operator approval and a sync observing the same acceptance never both win, because the conditional write lets only one move the order out of `New`. The automatic receipt is the order's first receipt: it is created only while the order has no receipt job in any status, and a receipt the acceptance owed but that was not created, because the process stopped or the database refused it, is created by the Worker's recovery (WAS-178, WAS-401). An operator's approval creates its receipt even when the page that sent it is closed or reloaded meanwhile. When automatic receipts are on, the statement that moves the order also stores that the receipt is owed. An order over one hour old gets no automatic approval, and an old acceptance found only after a gap gets no automatic receipt (WAS-345, [synchronization.md](synchronization.md#age-limit-for-automation-was-345)).

### Preparation time sent with an accept (WAS-356)

Trendyol GO is told how long the kitchen needs when an order is accepted. Until 1 January 2027 Wasla always sent 0. Since the owner's decision of that day it sends the restaurant's own average. Accepting stays one tap: nobody is asked per order.

- **The setting.** Order settings, "Average preparation time", for the Owner and the Manager (`TenantManagerOrOwner`), one per business, in whole minutes: `TenantOperationalSettings.TrendyolGoPreparationMinutes`. The row is shown only when the business has a Trendyol GO connection. The list offers steps of five minutes, and the value in use when it is another one.
- **None chosen.** The column is null, and 20 is sent (`TrendyolGoPreparationTime.DefaultMinutes`). The page shows the value that is sent, this one included. The branch's own average, which Trendyol GO's store answer carries (`averageOrderPreparationTimeInMin`), is not used: Wasla does not keep it, and an accept makes no extra provider call.
- **Range.** 5 to 120 minutes, kept by the server (`UpdateTenantOrderSettingsCommandValidator`). It is Wasla's own choice, because Trendyol GO documents no limit. It keeps 0 out.
- **Who sends it.** Every Trendyol GO accept reads the setting right before its call (`OrderActionService.PreparationMinutesAsync`): the operator's Approve, Auto Approve, and the accept that is repeated [after a partial cancellation](#the-order-goes-on-in-a-new-package) when the old package stated no time. A change applies from the next accept on.
- **Other platforms get 0**, "none stated", as before. Yemeksepeti's client works out its own [acceptance time](../integrations/yemeksepeti-direct.md).

What Trendyol GO does with the value is in [food-platforms.md](../integrations/food-platforms.md#trendyol-go-preparation-time-was-356). Tests: `AcceptPreparationTimeTests`, `OrderItemRemovalTests`, `PreparationTimeSettingWebTests`, `preparation-time-settings.test.js`, `TrendyolGoPreparationMinutesMigrationSqlServerTests`.

### Order entity notes

`src/Wasla.Domain/Entities/TenantDb/Order.cs`:

- `CustomerNote` — order-level instruction from the end customer (delivery/prep request). Normalized and capped at 2000 characters on sync.
- Item instructions use `OrderItem.Notes` (`src/Wasla.Domain/Entities/TenantDb/OrderItem.cs`), not `CustomerNote`.
- `CustomerAddressDirections` (nullable, 500 characters) — directions to the delivery address as the platform sent them (WAS-330): Trendyol GO `address.addressDescription`, Yemeksepeti `delivery.address.deliveryInstructions` without the payment words it adds, shown as "Kuryeye not" ([WAS-394](../integrations/yemeksepeti-direct.md#payment-words-in-the-note-and-the-directions-was-394)). Never a provider placeholder text, and none for an order without a delivery address.
- `CustomerCallCode` (nullable, 32 characters) — the code to enter after dialling `CustomerPhone` (Trendyol GO `address.pinCode`, WAS-330). For Trendyol GO, `CustomerPhone` is the platform's call-centre or pool number, never the customer's own; see [food-platforms.md](../integrations/food-platforms.md#trendyol-go-customer-address).
- Both are trimmed, blank becomes null and longer values are cut to the column on sync. Orders stored before WAS-330 have neither; they are never backfilled, and an order gets them only when a sync stores a provider change of it.

End-customer fields (`CustomerName`, `CustomerPhone`, `CustomerAddress`) refer to the restaurant’s buyer, not the SaaS tenant.

### Address parts and location (WAS-365)

Beside the text in `Order.CustomerAddress`, an order the restaurant delivers keeps the parts of its delivery address as the platform sent them. All are nullable columns of `Order`; `ExternalAddressParts` (`src/Wasla.Integrations/Platform/Dtos/ExternalAddressParts.cs`) holds the rules and lengths.

| Field | Characters | Yemeksepeti `delivery.address` | Trendyol GO `address` |
| --- | --- | --- | --- |
| `CustomerAddressStreet` | 300 | `street` | none |
| `CustomerAddressHouseNumber` | 64 | `number` | none |
| `CustomerAddressBuilding` | 255 | `building` | `apartmentNumber` |
| `CustomerAddressEntrance` | 64 | `entrance`, only beside a filled `flatNumber` | none |
| `CustomerAddressFloor` | 64 | `floor` | `floor` |
| `CustomerAddressFlat` | 64 | `flatNumber`, otherwise `entrance`, where the flat arrives ([WAS-394](../integrations/yemeksepeti-direct.md#the-address-text-and-the-flat-was-394)) | `doorNumber` |
| `CustomerAddressArea` | 200 | `deliveryArea` | `neighborhood` |
| `CustomerAddressMainArea` | 200 | `deliveryMainArea` | `district` |
| `CustomerAddressCity` | 200 | `city` | `city` |
| `CustomerAddressPostcode` | 64 | `postcode` | `postalCode` |
| `CustomerAddressLatitude`, `CustomerAddressLongitude` | `decimal(9,6)` | `latitude`, `longitude` | `latitude`, `longitude` |
| `CustomerAddressMapUrl` | 1000 | not sent | not sent |

- **Every field is optional.** A missing, blank or unreadable part is null, and so is one longer than its column: it is never cut. No part is read out of a free text. For Trendyol GO that leaves the street and the house number empty, and in practice the building, floor and flat too ([food-platforms.md](../integrations/food-platforms.md#trendyol-go-customer-address)).
- **Location.** Both coordinates or none: numbers within ±90 and ±180, not 0/0, rounded to six decimals. An unusable location is dropped and the order is kept. Wasla asks no map service.
- **Map link.** An `https` link is kept when a platform client passes one. Neither platform sends one (checked 2026-12-27), so the column stays empty.
- **None** for an order the platform's courier delivers, a pickup, or a Trendyol GO placeholder address.
- **They follow the address text.** Every observation that changes the order writes all of them again, so a part it lacks is cleared. A changed part is a change of the order even when the text stays the same.
- **Not shown.** No screen, receipt or API answer contains them yet. They are personal data like the address, under the same visibility rules, and are never logged.
- **Stored orders.** The tenant migration `AddOrderAddressParts` only adds the columns and reads no stored payload. An order stored earlier gets its parts if the platform delivers it again; for Trendyol GO that includes the orders still inside the polling window at the first poll after the release. Reverting drops the values. Apply it only with the owner's approval.

Tests: `Platform/ExternalAddressPartsTests`, `Platform/YemeksepetiOrderFieldsMapperTests`, `Platform/TrendyolGoPackageContractTests`, `Orders/OrderSyncUnchangedShortCircuitTests` and `Orders/OrderAddressPartsMigrationSqlServerTests`.

### Customer data is removed 30 days after the end (WAS-369)

Owner's decisions of 2026-12-27. Thirty days after an order ended, the personal data of the person who ordered goes for good and the order stays for history and reports. The number of days stands in one place, `OrderCustomerDataRetention.PeriodDays`. **The removal is off** until `OrderCustomerDataRemoval:Enabled` is set in Wasla.Worker; what has to happen first is in [linux-vds-runbook.md](../operations/linux-vds-runbook.md#removing-order-customer-data-was-369).

| | |
| --- | --- |
| **Removed** from the order | `CustomerName`, `CustomerPhone`, `CustomerCallCode`, `CustomerAddress` with its [parts and location](#address-parts-and-location-was-365), `CustomerAddressDirections`, `CustomerDoorCode`, `CustomerNote`, `CashGiven` (what the customer of the own order page said they would hand over), `PickupCode`, `RawPayloadJson`, and `OrderItem.Notes` |
| **Removed** from every stored receipt of the order | The same data inside `PrintJob.PayloadJson` (`ReceiptPayloadCustomerData`); the rest of the receipt stays |
| **Removed** from what the Trendyol GO webhook pilot left | The body of each `ProviderWebhookEvent`, 30 days after it was received. Nothing writes these rows since WAS-175; the table goes in a later release. Webhook events are stored in CentralDb without a body or anything about the customer |
| **Kept** | Order numbers and codes, earlier package ids (`OrderPreviousPackages`), platform, items with options and amounts, products taken out of the order, totals, payment method, times, statuses, how the order ended, `UpdatedAt` and `ChangeVersion` |

- **When.** An order ended when it became Delivered, Cancelled or Failed. Its end is `DeliveredAt` or `CancelledAt`. Without either, `UpdatedAt` counts, its last change, so the data can go late but never early.
- **Courier deliveries stay whole** ([WAS-373](#courier-deliveries-was-373)). `Couriers`, `DeliveryTrips`, `Deliveries` and `DeliveryEvents` hold nothing of the customer: ids, times and fixed choices, and the courier's own name as the only text.
- **Refund requests stay** ([refund-requests.md](refund-requests.md)) without what the customer wrote and the links of their photos (`OrderRefundItems.CustomerNote`, `CustomerPhotosJson`, `HasPhotosWithoutLink`). A later read does not bring them back.
- **Open orders are never touched,** however old they are. The count (below) shows those older than 30 days apart.
- **The mark.** `Order.CustomerDataRemovedAt` holds when it happened. A marked order is never selected again.
- **Nothing brings it back.** A later payload of the platform is compared and stored as if it had no customer (`OrderIngestion.WithoutRemovedCustomerData`): its status, amounts and times apply, and one that only repeats the customer is no change.
- **Who still needs the raw message.** Only the provider calls for accept, reject, ready, courier left and delivered read `RawPayloadJson`, and each of them requires an open order first.
- **Screens.** "Müşteri bilgisi 30 gün sonra silindi." (`Orders.CustomerDataRemoved`) stands in place of the customer and the address in the order details and in the Dashboard's recent orders. The Live Screen shows no order this old. A search for a name or phone no longer finds the order; a search for its number does. The Api answers with empty customer fields.
- **Printing.** A reprint is built from the order, so it prints without the customer. Print Bridge shows an old receipt the same way.
- **How it runs.** `OrderCustomerDataWorker`, a hosted service of its own in Wasla.Worker, every night at 05:00 Turkey time for at most two hours; what is left waits for the next night. It takes every restaurant on Wasla Orders, inactive ones too, one after another; one that fails is logged and does not stop the others. Each order is one short transaction that finds its rows by the order's own key, so it holds no lock an incoming order needs. A stop leaves whole orders done and the rest due.
- **Counting first.** The CLI's `count-order-customer-data` counts what is due per restaurant and changes nothing ([cli.md](../operations/cli.md#data-protection)).
- **An inactive restaurant's database** gets the new column only from `migrate-tenant --include-inactive`; until then the count and the nightly run report that restaurant.
- **Elsewhere.** Provider capture files have their own 30 days ([food-platforms.md](../integrations/food-platforms.md)). Backups keep the data until they are deleted ([linux-vds-runbook.md](../operations/linux-vds-runbook.md#backups-and-restore)). Print Bridge stores no customer data on the restaurant's computer, except the receipt files of its test mode, which its service deletes 30 days after they were written ([print-bridge.md](../integrations/print-bridge.md#programdata)).
- **New data.** A new column of an order or its items, a new receipt property or a new table with an order's id fails `OrderCustomerDataRemovalTests` until someone decides whether it is removed.
- **Rollout.** The tenant migration `AddOrderCustomerDataRemovedAt` adds the nullable column and the filtered index `IX_Orders_OrderedAt_CustomerDataKept`, and changes no order. Reverting it drops the marks: a late payload could then store a customer again, and removed data does not come back. Apply it only with the owner's approval.

Tests: `Orders/OrderCustomerDataRemovalTests`, `Orders/OrderCustomerDataRemovalSqlServerTests` ([testing.md](../operations/testing.md#sql-server-concurrency-tests)), `Orders/OrderSyncUnchangedShortCircuitTests` (a late payload), `Web/OrderCustomerDataRemovedWebTests`, `Web/OrderCustomerDataRemovedBrowserTests` and `Cli/CliOrderCustomerDataTests`.

### Fulfillment mode (WAS-318)

`Order.FulfillmentMode` (`OrderFulfillmentMode`, `src/Wasla.Domain/Enums/OrderFulfillmentMode.cs`) records who takes the order to the order customer:

| Value | Enum | Meaning |
| --- | --- | --- |
| null | — | Unknown: every order stored before the column existed, practice orders, and orders whose payload does not say |
| 1 | `PlatformCourier` | The platform's courier collects the order at the restaurant and delivers it |
| 2 | `RestaurantCourier` | The restaurant delivers it with its own courier |
| 3 | `CustomerPickup` | The customer collects it at the restaurant ("Gel Al"); no courier is involved |

- **Source.** Each provider client reads it from the payload ([food-platforms.md](../integrations/food-platforms.md#fulfillment-mode-was-318)).
- **Written by ingestion** (`OrderIngestion`): on insert from the payload, and on every later full observation (polling, the read a Trendyol GO webhook event asks for, a repeated Yemeksepeti dispatch) that states one. An observation that does not state it keeps the stored value, so a known mode never becomes unknown, and the absence of a mode is not a change. A stated mode that differs from the stored one is a change like any synchronized field (one update, one `ChangeVersion`, one live notification). Status-only observations never touch it.
- **Orders stored before WAS-318** keep null until an observation states their mode. For Trendyol GO that is the next poll that returns the package: each such order is updated once, as after `PlatformModifiedAt` arrived. Yemeksepeti orders are pushed once, so an older one stays unknown. Nothing is backfilled from stored payloads.
- **Shown.** A `CustomerPickup` order carries a "Gel Al" marker (`Orders.Fulfillment.Pickup`, with `Orders.Fulfillment.PickupHint` as its tooltip and spoken text) beside its platform on the Orders list, the order details page, the details the Live Screen loads, and every Live Screen layout (Board card and summary line; as plain words on a List line and, with the pickup time in the list and beside the waiting time in the panel, in Focus). The server pages use `_OrderFulfillmentBadge`; the Live Screen draws the same marker from the snapshot's `fulfillmentMode` (`orders-live-store.js`). Courier orders, unknown modes and practice orders show nothing. The receipt does not print it yet: that changes the receipt payload and Print Bridge's formatter and needs a Print Bridge release.
- **Delivery steps.** `OrderDeliveryPolicy` decides per order (see [Operator transitions](#operator-transitions-orderactionservice)).
- **Pickup code and time (WAS-320).** `Order.PickupCode` (at most 64 characters) and `Order.PickupAt` hold what the provider sent for a pickup (Yemeksepeti `pickup.pickupCode` when not empty, `pickup.pickupTime`). They follow the same rule as the mode: set on insert, updated by an observation that states them, never cleared by one that does not. A pickup has no delivery address, so the screens show these in its place: Order Detail shows the code and the time beside the current step on the order-path page, and above the products in the side window and on a phone; the Live Screen detail shows them as one row beside the bag icon of the "Gel Al" marker. The panel row is left out when the provider sent neither.
- **Rollout.** The tenant migration `AddOrderFulfillmentMode` only adds the nullable column `Orders.FulfillmentMode` (`int`) and writes no data; reverting it drops the column and every recorded mode. Apply it only with the owner's approval.

### Order number and short code (WAS-353)

A platform gives an order up to two codes for people, and neither of them identifies it. The identity is `ExternalOrderId` ([Idempotency and parent row](#idempotency-and-parent-row)). The main code people read is Wasla's own number; the platform's codes stand below it ([Wasla's own order number](#waslas-own-order-number-was-358)).

| Field | Trendyol GO | Yemeksepeti |
| --- | --- | --- |
| `Order.ExternalOrderCode` | The long `orderNumber`; the short code, then the package id, only when the package has no number | `code`, or `shortCode` ([../integrations/yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md#storing-an-order)) |
| `Order.ShortOrderCode` | The short `orderCode`, for example `1E1`, `047` or `4D5AC` | `shortCode`, when it is at most 32 characters |

- **Text, unchanged.** The code keeps its leading zeros and letter case. Codes repeat over time, so the column has no unique index and nothing looks an order up by it to change it.
- **Stored orders.** An order stored before the column existed has none; the migration backfills nothing. If a sync fetches the order again and the package states the code, the order is updated once like any changed order: one new `ChangeVersion`, so one refresh of open Live Screens, and no approval or receipt, because its status does not change. An order no sync fetches again keeps only its number. A package without the code keeps the stored one.
- **Search.** The Orders search finds an order by its number as before (any part of it) and by its whole short code, in any letter case. Orders with exactly the searched code come first, whatever the sort, because three characters also occur inside numbers, package ids and phone numbers. Both hold when the receipt template hides the customer's name.
- **Reads.** The Orders list, the order details, the Live Screen snapshot (`shortOrderCode`, beside `displayNumber`, which stays the number), the Dashboard's recent orders and the receipt history carry the code. `ShortOrderCodes.ApartFrom` leaves it out when it equals the order code, so an order without a number does not carry the same code twice. The Api responses are unchanged.
- **Receipt.** The payload carries `shortOrderCode` beside `externalOrderCode`, which stays the number. Print Bridge prints both below Wasla's own number.
- **Shown** only below Wasla's own number. An order without one shows the platform's number alone, as before WAS-358.

### Pre-orders, requested time, door code, VAT, discount and unavailable items

What a platform may state beyond the order itself. Yemeksepeti states them ([yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md#storing-an-order)); Trendyol GO states only the discount ([food-platforms.md](../integrations/food-platforms.md#trendyol-go-delivery-fee-and-discounts-was-355)), and the mock providers none of them.

| Field | Meaning |
| --- | --- |
| `Order.IsPreOrder` | The customer ordered for a later time. False when the platform does not say |
| `Order.ExpectedDeliveryAt` | When the customer expects the delivery (UTC) |
| `Order.CourierPickupAt` | When the platform's courier collects the order (UTC) |
| `Order.CustomerDoorCode` | The intercom name or door code of the address, at most 255 characters. A longer one is absent, never cut |
| `Order.VatAmount` | The platform's total of all taxes |
| `Order.DiscountAmount` | The sum of the discounts on the whole order, positive. Null when there is none |
| `OrderItem.UnavailabilityHandling` | What the customer wants when the item is not available: remove it, reduce the quantity, call and replace it, or cancel the order |

- **One rule for all.** They are set on insert and updated by an observation that states them. One that does not state them keeps what is stored and is no change. An item's wish belongs to its item, so when another change of the order rewrites the items, it is as that payload states it. A value that cannot be read is absent and never refuses the order.
- **The requested time** (`OrderRequestedTime.For`) is the one time a screen shows: `PickupAt` for a "Gel Al" pickup, the courier's time when the platform's courier collects the order and it is known, otherwise the expected delivery time. A pickup without `PickupAt` shows none.
- **Pre-order marker.** "Ön sipariş" with the requested time in Türkiye time, and with the date when that is not today: on the Orders list and every Live Screen layout. The order details, the Live Screen dialog included, say it with the time in a row above the items. A normal order has no marker; its requested time is shown only in the details and, with whose time it is, in the [Focus panel](live-screen.md#focus-layout).
- **Door code** stands under the address with its label, on the details. It is never part of the address text.
- **Discount and VAT** have rows in the totals, the discount first and with a minus, only when they explain why the lines and the fees do not add up to the total, to within one cent per line (`OrderTotalRows.For`). The platform's total stays the authority, and nothing is recalculated. The rows are the first of these that fits:
  1. none, when the lines and the fees already reach the total: the prices include the VAT and have any discount taken off;
  2. the discount alone, when the prices include the VAT;
  3. both, when the prices are net;
  4. the VAT alone, when there is no discount or the lines already have it taken off;
  5. none, when these amounts do not explain the difference.
- **Paid extras count with the lines, once.** A Trendyol GO line already has its extras in its amount ([food-platforms.md](../integrations/food-platforms.md#trendyol-go-extra-and-removed-ingredients-was-352)). A Yemeksepeti line does not ([yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md#storing-an-order)), so `OrderTotalRows.For` adds the prices of its options, and only there. The amount beside a product is what its line adds to the total, the extras included (`OrderTotalRows.LineAmounts`, WAS-408), on every screen of an order and on the receipt, with each extra's own price under it. What is stored, the Api's answers and the [product report](reporting.md#products-was-198) keep the platform's amount. The rule runs when an order is read, so orders stored earlier have their rows too.
  - **More than one of a product.** In test orders an extra counted for each product ([yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md#storing-an-order)), but the total decides: both counts are tried, and the one that reaches the order's total is used. If both do, it is the one that needs every discount and VAT amount the platform stated.
  - **When the total does not tell**, there is no discount or VAT row, and the receipt has no subtotal. The dialog that takes a product out then counts an extra for each product.
- **A delivery fee the total does not contain (WAS-355).** When no row above fits with the delivery fee and one fits without it, the total does not contain the fee. Its row then reads "Teslimat Ücreti (toplama dahil değil)", on every platform, and says nothing about who collects it. When nothing fits, the fee has its usual row, as the platform stated it.
- **Unavailable items.** What the customer chose, worded as their wish ("Müşteri: ürün yoksa çıkarılsın"), because it read like an instruction from Wasla: once, beside the "Biten ürünü çıkar" button, when all items share it, otherwise under each item that has one. The receipt does not print it. Wasla removes, replaces and cancels nothing by itself. On Yemeksepeti the wish decides whether the restaurant has to call the customer before it [takes the item out](#on-yemeksepeti). How the customer's choice arrives: [yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md#the-wish-for-a-missing-product).
- **No effect on the automation.** Auto Approve, the automatic receipt, the age limit, the sounds and the late marking treat a pre-order like any other order. An accepted pre-order moves to Preparing and its automatic receipt prints at once, however far away its time is (owner's decision of 2026-12-26).
- **On the receipt.** A pre-order has a large block with its time near the top, which no setting hides. The door code stands under the address, and the discount and VAT rows above the total, under the settings of the address, the discount and the subtotal. A delivery fee the total does not contain stands below the total. The unavailable-item wish is not printed ([print-bridge.md](../integrations/print-bridge.md#dates-theme-and-accessibility)).
- **Stored orders.** Nothing is backfilled. An order stored earlier gets the values once if the platform delivers it again.
- **Rollout.** Two tenant migrations only add columns. `AddYemeksepetiOrderDetails` adds five on `Orders` (`IsPreOrder` with the default 0, the others nullable) and the nullable `OrderItems.UnavailabilityHandling`. `AddOrderDiscountAmount` adds the nullable `Orders.DiscountAmount`. Neither reads a stored payload. Reverting them drops the values. Apply them only with the owner's approval.

Tests: `Platform/YemeksepetiOrderFieldsMapperTests` (each field present, missing and malformed), `Platform/YemeksepetiDirectReceiverTests` (a dispatched order end to end and repeated), `Orders/OrderSyncUnchangedShortCircuitTests` (stored once, no rewrite, stated changes), `Orders/OrderRequestedTimeAndVatTests`, `Orders/OrderTotalRowsWithExtrasTests` (paid extras of both platforms, from the payload to the rows and the receipt), `Orders/OrderDetailFieldsReadTests`, `Web/OrderPaymentBrowserTests` (the fee inside and outside the total), `Orders/OrderAutomationAgeTests` (approved and printed at once), `Orders/YemeksepetiOrderDetailsMigrationSqlServerTests`, `Orders/live-screen-coordinator.test.js` and `Web/OrderDetailFieldsBrowserTests`. For the receipt: `Orders/ReceiptPayloadPreOrderTests` and `ReceiptPreOrderTests` in Print Bridge.

### The platform courier's expected arrival (WAS-357)

`OrderCourierArrival` says when the platform's own courier is expected at the restaurant, that none is assigned yet, or that it is near, has arrived or waits (WAS-376). No status, sound, receipt, report or automation reads it. Trendyol GO states the estimate, the missing courier and that it is near ([food-platforms.md](../integrations/food-platforms.md#trendyol-go-couriers-expected-arrival-was-357)); Yemeksepeti that it has arrived and waits ([yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md#status-updates)).

| Field | Meaning |
| --- | --- |
| `Order.CourierArrivalState` | `Estimated`, `NotAssigned`, `Nearby`, `AtRestaurant`, `Waiting`, or null when the platform said nothing usable |
| `Order.CourierArrivalEarliestAt`, `CourierArrivalLatestAt` | The two times of an estimate, UTC; null otherwise |
| `Order.CourierWaitingNoticeAt` | When the newest applied waiting notice happened, UTC (WAS-376) |

- **Shown** (`OrderCourierArrival.For`) only for an order with the fulfillment mode `PlatformCourier`, only while it is Preparing or Ready, and an estimate only until the latest time has passed.
- **Arrived and waiting** come from notices of their own (`OrderIngestion.ApplyCourierNoticeAsync`), decided under the row lock and only while the order has not left: a late or repeated one brings nothing back after the pickup. An order's own payload never clears them.
- **Written** when the state changes or one of the times moves by at least a minute (`OrderIngestion.CourierArrivalTolerance`), measured against what is stored. A smaller shift writes nothing and notifies nobody, also when `PlatformModifiedAt` moved with it; that time alone is a change only without such a shift. Any other change of the order brings the newest estimate with it.
- **A package without an estimate clears the stored one**, unlike the optional fields above: the package says what holds now.
- **Rollout.** The tenant migrations `AddOrderCourierArrival` and `AddOrderCourierWaitingNotice` (WAS-376) add three and one nullable columns to `Orders` and read no stored payload. Reverting them drops the values. Apply them only with the owner's approval. An order stored before it gets the values when a poll next fetches it. The Api's answers are unchanged.

Tests: `Platform/TrendyolGoPackageContractTests` (each state and malformed values), `Orders/OrderCourierArrivalTests` (the rule and the reads), `Orders/OrderSyncUnchangedShortCircuitTests` (what is written), `Orders/OrderCourierArrivalMigrationSqlServerTests`, `Platform/YemeksepetiDirectReceiverTests` (the courier notices), `Orders/live-screen-courier-arrival.test.js` (the countdown) and `Web/OrderCourierArrivalBrowserTests`.

### Wasla's own order number (WAS-358)

Every new order gets the restaurant's own number, whatever platform it came from. It is the large code on every screen and on the receipt, with the platform's codes below it (`47`, then `10000032505 · 1E1`). Platforms and couriers do not know it, so it is never shown without the platform's codes. The one exception is a line of the Live Screen's List (owner, 2026-12-31): it has the number and the platform's logo, and the codes are in its tooltip and in the dialog the line opens.

**The setting.** Order settings, "Order number", for the Owner and the Manager (`TenantManagerOrOwner`), stored in `TenantOperationalSettings`:

| `OrderNumberingMode` | Choice | What it does |
| --- | --- | --- |
| 0 `KeepCounting` | Keep counting (default) | The numbers never restart; each belongs to one order for good |
| 1 `RestartDaily` | Start from 1 every day | The first order after 05:00 Turkey time gets 1. The numbers stay short, and the same number comes back the next day |

- **The restart hour is fixed** at 05:00 Turkey time (`OrderNumbering`), so a night's orders share one numbering day. It is not a second setting.
- **A change starts at the next 05:00**, in both directions, and changes no number already given. The row holds the choice (`OrderNumbering`), what applies until then (`OrderNumberingUntilChange`) and the moment (`OrderNumberingChangesAtUtc`); no job runs at 05:00. The settings page shows the date and time while a change waits. Choosing what applies now takes the waiting change back.
- **Back to counting on**, the numbers continue above the highest number the restaurant has ever had, daily numbers included.
- **Saved on its own.** `POST /orders/order-settings/numbering` carries only the numbering and writes no other setting, and the save of the other settings (`POST /orders/order-settings`) never writes the numbering. That save, too, writes only the settings its form names (automatic approval, automatic receipt, copy count), and the pages send the changed one alone. So a page opened before Auto Approve was turned off elsewhere does not turn it on again when the numbering is changed there.

**The number.** `Order.WaslaOrderNumber` and `Order.WaslaOrderNumberSequence` (0 for counting on, otherwise the numbering day as `yyyyMMdd`), both set or both null.

- **Given once**, when Wasla first stores the order (`OrderNumberAssigner`, called by `OrderIngestion` for polling and webhooks alike). A daily number belongs to the day in which Wasla stores the order, not the platform's order time. The orders of one fetch are stored, and so numbered, oldest first ([synchronization.md](synchronization.md#after-the-fetch)). No later write changes it.
- **One sequence per restaurant**, shared by all platforms, from 1. `OrderNumberCounters` keeps the last number of each sequence apart from the orders, so a rejected, cancelled or deleted order does not free its number.
- **In the insert's transaction.** Every assignment first writes the counting-on row and holds its lock until the order is committed, so orders of one restaurant are numbered one after another in every process. A refused duplicate or a failed insert rolls back and uses up no number ([synchronization.md](synchronization.md#concurrent-first-observations)).
- **Never an identity.** Nothing finds an order by it to change it. The unique index `IX_Orders_WaslaOrderNumber` (number and sequence) is the last guard: a clash is an error of that order's insert, never read as "this order already exists".
- **A counter behind the stored numbers.** Only a manual data repair or a partial restore can leave `OrderNumberCounters.LastNumber` below the highest `WaslaOrderNumber` of its `Sequence`. Every new order of the restaurant then fails on the unique index, and a failed insert gives its number back, so this goes on (failed syncs, and an error answer to every pushed order) until the counter is raised; Wasla does not repair it by itself. Repair: set `LastNumber` of that sequence to its highest stored number, adding the row if it is missing, and `LastNumber` of sequence 0 to at least the highest number of all sequences.
- **Two open orders can share a daily number** around 05:00: yesterday's 12 and today's 12. The platform's codes and the order time tell them apart.
- **Orders stored earlier have none.** Nothing is backfilled. They look as before on every screen and receipt.
- **Practice orders** are not orders: training shows a sample number and uses up none. Orders of the mock providers are stored orders and get numbers.
- **The development reset** deletes the orders and starts the numbers from 1.

**Where it shows.** `OrderCodeDisplay` (Application) decides the main code and the codes below it, and leaves out a second platform code that equals the first; `orderCodes` in `orders-live-store.js` does the same for the Live Screen snapshot (`waslaOrderNumber`). It covers the Live Screen (cards, summary rows, Focus, the detail panel), the Orders list, the order details, the Dashboard's recent orders, the receipt history and the confirmation dialogs. Links and labels that name an order for screen readers say all its codes. The codes read left to right in Arabic too. The Api's order answers carry the number as `waslaOrderNumber`, a field of its own, null for an order without one (WAS-359): `GET /api/orders`, `GET /api/orders/{id}`, `GET /api/dashboard/summary` and `GET /api/dashboard/today`.

**Search.** The Orders search also finds an order by its whole own number (digits without a leading zero: `047` is a platform's short code). Orders with exactly that number come first, newest first, because a daily number comes back; then orders with exactly that short code; then the rest.

**Receipt.** The payload carries `waslaOrderNumber`. Print Bridge prints it on the order line and the platform's codes on the next line ([print-bridge.md](../integrations/print-bridge.md#dates-theme-and-accessibility)). A Print Bridge released before WAS-358 skips the property and keeps printing the platform's number, so screens and paper show different main codes until it is updated: plan its release together with this one.

**Rollout.** The tenant migration `AddWaslaOrderNumber` adds the two order columns, the three settings columns and `OrderNumberCounters` with its first row, and numbers no stored order. Reverting it drops every number and the choice, and applying it again starts from 1. Apply it only with the owner's approval.

**Tests.** `OrderNumberingRulesTests` (both sides of 05:00 and of midnight, the waiting change, search terms), `OrderNumberingIngestionTests`, `OrderNumberingSqlServerTests` ([../operations/testing.md](../operations/testing.md#sql-server-concurrency-tests)), `OrderNumberPagesWebTests`, `OrderNumberScreensBrowserTests`, `OrderSettingsBrowserTests`, `order-numbering-settings.test.js`, `live-screen-coordinator.test.js`, and `ReceiptWaslaOrderNumberTests` in Print Bridge.

### Order times (WAS-125)

Every time is stored as a UTC instant and converted only for display.

| Field | Meaning | Set by | Shown |
| --- | --- | --- | --- |
| `CreatedAtPlatform` (nullable) | When the order was created on the platform, as the provider reported it (Trendyol GO `packageCreationDate`) | Sync, from a plausible provider value only; a later payload without one keeps the stored value | Order details: "Created on platform", or "Not sent by the platform" |
| `PlatformModifiedAt` (nullable) | The provider's latest modification time (Trendyol GO `packageModificationDate`) | Sync, like `CreatedAtPlatform` | Order details, when present |
| `ReceivedAt` | When Wasla first stored the order | Insert only; synchronization never changes it | "Received in Wasla" (`Orders.ReceivedAt`, `Orders.Details.Received`) |
| `UpdatedAt` | When Wasla last wrote a change (sync or operator); unchanged polls do not write it | Every real change | Order details: "Last updated in Wasla" |
| `OrderedAt` (stored computed column, indexed) | The operational order time: `COALESCE(CreatedAtPlatform, ReceivedAt)` | The database | "Order time" (`Orders.OrderTime`) on Orders, Dashboard, Live Screen and details |

- **Primary time.** Orders (column, default sort `orderedAt` newest first, date filter), Dashboard (today's figures and latest orders), Live Screen (card time, elapsed time, order within a group, today's counts), the API Dashboard and the order report ([reporting.md](./reporting.md)) all use `OrderedAt`. Sorting by `receivedAt` is still accepted and sorts by `ReceivedAt`.
- **Recovery imports.** An order Wasla received at least 10 minutes after it was placed (`OrderUiHelper.ReceivedSeparatelyAfter`) shows its import time on a second line under the order time on Orders and in the Live Screen detail panel. A recovery poll that imports yesterday's orders at 02:19 therefore lists them at yesterday's time and does not count them as today's.
- **Fallback.** Without a provider creation time (a provider that sends none, an implausible value) the import time stands in under its own label, "Received in Wasla", with a hint that the platform sent no order time. It is never shown or stored as the provider's time.
- **Plausible provider times** (`OrderIngestion.PlausibleProviderTime`): not before 2000-01-01 and at most 5 minutes after Wasla's clock (`ProviderClockTolerance`). Others are dropped with a warning that names the platform and the external order id only. Clients never substitute the server's clock: Trendyol GO maps a missing or non-positive epoch to null, Yemeksepeti accepts only epoch milliseconds or a date with an explicit offset, and mock updates send no creation time.
- **Time zone.** Wasla has no tenant time zone yet. Display and local-day boundaries use `TimeZoneHelper.ResolveTurkeyTimeZone()` (`Europe/Istanbul`) on the server and `Intl.DateTimeFormat` with that zone on the Live Screen. A per-tenant zone needs a tenant setting first; until then every tenant is treated as Türkiye.
- **Orders date filter.** `startDate` and `endDate` are Türkiye-local days in invariant Gregorian `yyyy-MM-dd`, the format a date input submits, in every UI language (`OrdersReceivedAtQueryRange.ParseWebQueryStrings`). The start day counts from its local midnight; the end day runs up to, not including, the next local midnight. Without either date the page shows today; one date leaves the other side open. The shortcuts Today, Yesterday and Last 7 days (six days ago through today, the report presets' days and names) are links that set both parameters, keep every other filter and return to page 1 (WAS-324); they are no parameter of their own. A value that is not such a date from 2000-01-01 on (no order time is earlier), an end day whose next local midnight cannot be represented in UTC (9999-12-31), or an end before the start, shows a localized message (`Orders.InvalidStartDate`, `Orders.InvalidEndDate`, `Orders.InvalidDateRange`) and lists nothing; the query never runs with fewer bounds than were supplied (WAS-130). The API keeps its own `DateTime` parameters (`FromApiDateTimes`), which still swap an inverted range.
- **Legacy rows.** Orders stored before WAS-125 keep the `CreatedAtPlatform` value their client stored: Trendyol GO's `packageCreationDate`; the mock's synthetic time; for Yemeksepeti, possibly the server clock at fetch time (its old fallback), which cannot be told apart and is shown as the order time. The migration only clears values before 2000 (a missing Trendyol GO value was stored as 1970-01-01), so those orders fall back to their import time. No other backfill runs.
- **First poll after deploying.** Stored orders have no `PlatformModifiedAt` yet, so each one the provider returns again is updated once (new `ChangeVersion`, one live notification). After that, a change of the provider's modification time alone is an update too.
- **Provider clock ahead.** A creation time more than 5 minutes ahead of Wasla's clock is dropped, so the order shows its import time; if a later poll's value is plausible, the order time moves to it.
- **Receipts** print the time Wasla received the order under the "received" label (`ReceiptLabelLocalizer.Received`), which is what it is; they are unchanged.

### Milestone times

`AcceptedAt`, `ReadyAt`, `OnTheWayAt`, `DeliveredAt` and `CancelledAt` are set once, when the order first reaches that status, and are never moved afterwards. `ReadyAt` is the entry into `ReadyForPickup` and `OnTheWayAt` the entry into `OnTheWay`, when the order left with a courier (WAS-201). A status the order skipped has no time. An order the customer collects has no `OnTheWayAt`: its handover is `DeliveredAt`.

Each time has a source beside it (`AcceptedAtSource`, `ReadyAtSource` and so on, `OrderMilestoneSource`), written by the same statement or save as the time and the status:

| Source | Meaning | The time |
| --- | --- | --- |
| `OperatorAction` (1) | An operator took the step in Wasla | Exact: when Wasla stored the step, after the provider's answer |
| `ObservedBySync` (2) | A poll or a webhook showed the status, recently enough to date it (below) | When Wasla saw the change, so later than the change itself |
| `AutomaticApproval` (3) | Wasla's automatic approval accepted the order; only `AcceptedAt` can have it | Exact, but no person took the step |
| `AutomaticCancellation` (4) | Wasla cancelled an own-channel order [nobody answered](#orders-without-a-provider-was-411); only `CancelledAt` can have it | Exact, but no person took the step |
| null | Unknown: there is no time, or it was stored before sources were recorded | May be an import time; it must not be used to measure a duration |

- **Operator actions** and the automatic approval (`OrderActionService`) set them to the time of the action. A refused or unanswered provider call stores no time. When sync stores the status first, during the operator's provider call, the time and its source are sync's.
- **Synchronization** sets them to the time Wasla saw the change, and only when the fetched window proves the change is recent (`OrderSyncService.MilestoneObservationLimit`, 15 minutes). That holds for a current-pass window that starts at the checkpoint and is at most 15 minutes long, which is normal polling: five minutes before the checkpoint to now. A change found in such a window happened inside it, because the earlier windows that moved the checkpoint did not see it.
- **Not dated (left null):** the first sync of a connection (it looks back an hour), the hot window fetched ahead of a history gap, every backfill window, and a current window longer than 15 minutes after a short outage. This covers an order first imported already accepted (`Preparing`), Delivered or Cancelled during recovery, and an order Wasla already had that changed status during an outage. No provider field dates the change: Trendyol GO `packageModificationDate` is the latest modification of any kind, not the delivery or cancellation time.
- **Closed by Wasla (WAS-319):** a Yemeksepeti delivery Wasla [ended on its own](#a-delivery-no-platform-reports-was-319) keeps `DeliveredAt` null, because nobody knows when it was delivered. When the platform's cancellation later wins over a Delivered only Wasla recorded, `DeliveredAt` is cleared: the order was not delivered. This is the one case in which a stored milestone is removed, together with its source.
- **Effects of null:** a Delivered order without `DeliveredAt` is not shown as "recently delivered" on the Live Screen (`OrderReadService.GetLiveScreenSnapshotAsync` omits it); order details show no accepted time; the API returns null.
- **Order Detail steps.** The steps of the order-path page and the side window show a time only where the order stores one: `CreatedAtPlatform` (without one, `ReceivedAt`), `AcceptedAt`, `DeliveredAt` and `CancelledAt` (owner's decision of 2026-12-24, option A). Preparing has no time of its own. Ready and the courier's pickup show none: `ReadyAt` and `OnTheWayAt` are stored since WAS-201 for the report's [stage times](./reporting.md#times-was-202) (WAS-202); no other screen or API reads them. There is no status history table. See [../frontend/design-system.md](../frontend/design-system.md#order-detail-side-window-and-order-path).
- **Rows stored before this rule** keep the times they have. Orders a recovery poll imported already Delivered, Accepted or Cancelled carry the import time there (for example the three Pilavcı Rahim orders imported on 17 October 2026 at 02:19/02:21). They cannot be told apart from live-observed times, so no data is changed.
- **Data boundary of `ReadyAt`, `OnTheWayAt` and the sources (WAS-201).** They exist for each tenant only from the moment the tenant migration `AddOrderMilestoneSources` is applied and a release containing this code runs against it. No backfill runs: earlier orders keep their times with an unknown source, and no ready or on-the-way time. An order in progress at that moment gets only its later steps. The implementation date is not that moment; the production date is recorded here when the release is deployed. Reverting the migration drops the seven columns and what they hold, and leaves `AcceptedAt`, `DeliveredAt` and `CancelledAt`.
- Yemeksepeti and the mock clients ignore the planned window. For them the same rule uses the window computed from the checkpoint, which is accurate in normal polling.

### How an order ended (WAS-200)

These are stored separately and must not be read as one:

| Concept | Field | Meaning |
| --- | --- | --- |
| **Outcome** | `InternalStatus = Cancelled` | The order ended without delivery. The existing status: rejections are stored as `Cancelled`, and no status was added |
| **Who initiated it** | `CancellationOrigin` (nullable) | As far as Wasla knows. Null is **unknown** |
| **Why** | `CancellationReasonPlatform` + `CancellationReasonCode` (nullable, both or neither) | The platform's own numeric reason code and the platform whose list it belongs to; for the restaurant's own channel, [Wasla's own number](#orders-without-a-provider-was-411). With origin `OperatorRejected` or `OperatorCancelled` it is the reason the operator chose; with any other origin it is the reason the provider reported. Null is **no reason known** |
| What Wasla merely observed | `PlatformStatus` | The provider's raw status text. It is overwritten by the latest report and says nothing durable about who ended the order |

`OrderCancellationOrigin` (`src/Wasla.Domain/Enums/OrderCancellationOrigin.cs`):

| Value | Written when | What it does and does not claim |
| --- | --- | --- |
| null | Anything else | Unknown. Every order that ended before the migration, and every provider status whose meaning is not verified: Yemeksepeti, Trendyol GO `Returned`, the mock labels |
| `OperatorRejected` (1) | `OrderActionService` rejected a New order and the provider, where the order has one, accepted | An operator acted through Wasla. Carries the validated reason where the platform has a list |
| `OperatorCancelled` (2) | `OrderActionService` [cancelled an accepted Trendyol GO order](#cancelling-an-accepted-order-was-302) and the provider accepted, or the order was seen cancelled after a call without an answer; or an accepted order of the own channel, which has no provider | An operator acted through Wasla. Carries the validated reason |
| `RestaurantOnPlatform` (3) | Sync saw Trendyol GO `UnSupplied` on an order not already Cancelled | Trendyol GO documents the status as cancelled by the restaurant, so the restaurant origin is known. Who did it, and whether it was a rejection or a cancellation, are **not**: it may be the provider's panel, or a Wasla rejection whose local save was lost. A report must not count it as a known cancellation |
| `ProviderOrCustomer` (4) | Sync saw Trendyol GO `Cancelled` on an order not already Cancelled | Trendyol GO documents the status as not originating from the restaurant. That can be the order customer, the courier or the provider. It **never** claims the customer |
| `NotAnswered` (5) | The Worker cancelled an own-channel order that was still New [ten minutes after it was placed](#orders-without-a-provider-was-411) (WAS-417) | Nobody answered the order in time. It is no rejection and has no reason |

Rules (source: `OrderActionService`, `OrderCancellationOrigins`, `ProviderCancellationReasons`, `OrderIngestion.ApplyProviderCancellation`):

- **Written with the status.** An operator rejection or cancellation stores its origin and reason in the same conditional `UPDATE` that sets `Cancelled`, after the provider accepted and with no transaction open during the provider call. A sync-observed origin is part of sync's update of the status, under its row lock. A database check (`CK_Orders_CancellationMetadata`) refuses an origin on an order that is not Cancelled, and a reason without an origin or for another platform than the order's.
- **A refused action leaves nothing.** A missing or unsupported reason, a provider refusal or a failed provider call stores neither status nor metadata. Only reasons `OrderRejectReasons` accepted for the stored order's platform are stored.
- **Only the write that makes the order Cancelled records anything.** Later reports never change it: a provider echo, a repeated or stale poll, or a different later status keep what is stored, and `PlatformStatus` still follows the provider. An order that ended unknown stays unknown even if a later poll reports `UnSupplied`, because that poll cannot show the order was not ended earlier by something else.
- **Provider reasons are stored only with a known origin.** The write that records a Trendyol GO `Cancelled` or `UnSupplied` also stores `cancelInfo.reasonCode`, with its platform, when the code is on the documented Meal list. A missing, null or malformed value, or a code the list does not have, stores no reason and leaves the origin and the status as they are. A code the list does not have is logged, as a number, so a change in the provider's list can be noticed. `reason` and any other provider text are never read into these fields.
- **A cause is not a person.** A reason code can name a cause, such as the customer asking, a courier problem, an accident or a technical failure. It does not say who pressed cancel, and it does not change the origin.
- **Provider reasons are not operator reasons.** `ProviderCancellationReasons` lists what Wasla may record from Trendyol GO. `OrderRejectReasons` lists what an operator may send, and it stays 621, 622, 623 and 627. No provider code becomes selectable.
- **Echo during the action.** If sync stores the provider's `UnSupplied` while the operator's reject call is still in flight, the action loses the status write as before and still answers `Orders.InvalidStatusForAction`; it then replaces that origin and any reason the provider reported with the operator's rejection and reason, because the provider accepted this action's own seller cancellation. Cancelling an accepted order does the same with its own origin and answers as done, because the order is cancelled. It replaces nothing else: an unknown origin, or `ProviderOrCustomer`, stands, because replacing them would be a guess.

#### Trendyol GO Meal provider reasons: what is documented and what is not

Checked on 2026-11-09 in the official Meal documentation at developers.tgoapps.com. Every fixture in the tests has this documented shape with synthetic values.

| Source | What it establishes |
| --- | --- |
| Meal "Paket Modelleri" | `Cancelled` is a cancellation not originating from the restaurant; `UnSupplied` is one by the restaurant. "Restaurant Kaynaklı İptal Nedenleri" lists 621, 622, 623, 624, 626, 627. "Diğer İptal Nedenleri" lists the reasons the platform may return |
| Meal webhook "Event Types and Event Payloads" | `cancelled` and `unsupplied` carry `cancelInfo` with a numeric `reasonCode` and a text `reason` (samples: 601 and 621) |
| Meal "Sipariş Paketlerini Çekme" | The package has a `cancelInfo` field, shown as `null` in both samples. The populated object is not shown there, so reading it the same way as the webhook payload is an inference |
| **Not Meal:** announcement "Sipariş Paketlerini Dönme Servisindeki Yeni Alanlar" (14.07.2023) | It is under the Hızlı Market tab and links the Grocery packages service. Its `reasonType` and sample code 664 are Grocery contract, so Wasla reads no `reasonType` and 664 is not on the Meal list |

No real Meal cancellation has been inspected for `cancelInfo`. Everything above is documented support, not live verification: a real package may leave it null, and then the order keeps its origin with no reason.

| Path | What it receives | What is recorded when it makes the order Cancelled |
| --- | --- | --- |
| Polling (`TrendyolGoFoodPlatformClient`) | The package, with `cancelInfo` | Origin from `packageStatus`; reason from `cancelInfo.reasonCode` |
| Webhook `cancelled` for a stored order (`unsupplied` only while the connection is inactive) | `status` and `cancelInfo` | Origin from `status`; reason from `cancelInfo.reasonCode`. Without one, still a supported status-only observation |
| Webhook for an order not stored, or with an unexpected `status` | Reconciled from the packages call | As for polling; the event's own `cancelInfo` is not used |
| Yemeksepeti middleware cancellation (`ORDER_CANCELLED`), mock clients | No reason in the notice | Nothing beyond what their status proves |

The list's meanings, grouped by Wasla for reading (the provider publishes no such categories, and no category is stored):

| Reading | Codes |
| --- | --- |
| Restaurant reasons | 621 supply problem, 622 store closed, 623 store cannot prepare, 624 high demand or no courier and 626 outside the area (own-courier sellers only), 627 order confusion |
| Customer | 604 customer asked to cancel, 605 late and no longer wanted, 606 customer asked and the seller agreed |
| Address and order details | 601, 602, 607 address; 608 cash on delivery balance; 609, 610 items and notes; 611 long delivery estimate |
| Fraud | 69, 603, 681, 682 |
| Not accepted | 625 |
| Courier, road and goods | 641 accident, 642 high demand or no courier, 643 road closed, 644, 645, 648 courier, 647 goods damaged |
| Technical | 661 admin down, 662 courier app down, 663 seller panel down |

What this cannot promise, because the remote action and the local write are not one transaction:

- Provider accepted, local write failed: the order stays New, and the operator's reason is lost. A later poll records `RestaurantOnPlatform`, with a documented code if the provider reports one.
- A provider call that timed out but took effect: Wasla reports the reject as failed and stores nothing; the later poll records the same.
- Both are recorded honestly as what the provider reported, never as an operator rejection.
- Cancelling an accepted order reads the order after a call without an answer, so there the second case is left only when the order cannot be read either.

A reason is recorded only with the status write. If the first observation of a cancellation has no usable code, a later report does not add one.

How reports group these fields, their denominators and what the page shows are in [reporting.md](./reporting.md#how-cancelled-orders-ended-was-200). There, `OperatorRejected` is a known rejection, `OperatorCancelled` and `ProviderOrCustomer` are known cancellations, and a null origin and `RestaurantOnPlatform` are unknown: the latter has a known origin but no known outcome.

**Rollout boundary.** Reliable data starts for each tenant when the tenant migration `AddOrderCancellationOrigin` is applied and a release containing this code runs against it. No backfill runs: every order that ended before that moment keeps null, and a report must show those as unknown. The implementation date is not that moment; the production date is recorded when the release is deployed. Reverting the migration drops the three columns and what they hold.

### Idempotency and parent row

- Idempotency key = SHA-256 Base64 of `"{Platform}:{ExternalOrderId}"`, stored as `Order.IdempotencyKey`.
- Upsert looks up by that key (`OrderIngestion.IngestPackageAsync`). Two callers inserting the same new order at once leave one row, and only the winner runs the new-order side effects ([synchronization.md](./synchronization.md#concurrent-first-observations)).
- On update, the parent `Order` row is kept: same `Id`, same entity identity; `CreatedAt` is not rewritten by the update path (only domain timestamps such as `AcceptedAt` / `ReadyAt` / `OnTheWayAt` / `DeliveredAt` / `CancelledAt` / `UpdatedAt` change when a real update runs).

### Operator transitions (`OrderActionService`)

HTTP surface: `Wasla.Web` `OrdersController` under `/orders/{id}/…` (approve, reject, cancel, mark-ready, hand-to-courier, mark-delivered). Implementation: `src/Wasla.Infrastructure/Services/OrderActionService.cs`. The former `start-preparing` route and `MarkPreparingAsync` were removed with WAS-185.

| Current status required | Action | Next status | Provider call |
| --- | --- | --- | --- |
| `New` | Approve | `Preparing` (sets `AcceptedAt`) | `AcceptOrderAsync` |
| `New` | Reject | `Cancelled` (sets `CancelledAt`, and [how the order ended](#how-an-order-ended-was-200)) | `RejectOrderAsync` |
| `Preparing` or `ReadyForPickup`, Trendyol GO only | [Cancel](#cancelling-an-accepted-order-was-302) (WAS-302) | `Cancelled` (sets `CancelledAt`, and how the order ended) | `RejectOrderAsync` |
| `Preparing` | Mark ready | `ReadyForPickup` (sets `ReadyAt`) | `MarkInvoicedAsync` with the stored order (shared name; means ready for all platforms). Yemeksepeti sends `preparation-completed` for a Delivery Hero rider's order only, and nothing for a pickup or vendor-delivery order (WAS-338) |
| `ReadyForPickup`, a customer pickup the restaurant completes (WAS-320, WAS-315) | Picked up by customer | `Delivered` (sets `DeliveredAt`) | `MarkDeliveredAsync` with the stored order (Yemeksepeti `order_picked_up`, Trendyol GO `manual-delivered`), [recorded before it is made](#recorded-provider-calls-was-320) |
| `ReadyForPickup`, the restaurant's own courier (WAS-319) | Courier left | `OnTheWay` (sets `OnTheWayAt`) | `MarkShippedAsync` with the stored order (Yemeksepeti `order_picked_up`, Trendyol GO `manual-shipped`), [recorded before it is made](#recorded-provider-calls-was-320) |
| `ReadyForPickup`, any other courier | — (no restaurant action) | `OnTheWay` via provider sync | — |
| `OnTheWay`, the restaurant's own courier on Trendyol GO (WAS-319) | Mark delivered | `Delivered` (sets `DeliveredAt`) | `MarkDeliveredAsync` (`manual-delivered`), recorded before it is made |
| `OnTheWay`, any Yemeksepeti delivery (WAS-319) | Mark delivered | `Delivered` (sets `DeliveredAt`) | None: the order ends [in Wasla alone](#a-delivery-no-platform-reports-was-319) |
| `OnTheWay`, Trendyol GO's courier or an unknown mode there | — (no restaurant action) | `Delivered` via provider sync | — |

For an order the platform's courier carries, Mark ready is the restaurant's last action that the platform hears about. The platform reports that courier's pickup (`OnTheWay`, Yemeksepeti `ORDER_PICKED_UP`, Trendyol GO `Shipped`) and, on Trendyol GO, the delivery (`Delivered`); both arrive through provider synchronization and webhooks, and the status merge below applies them. `POST /orders/{id}/hand-to-courier` and `POST /orders/{id}/mark-delivered` refuse the steps the platform reports with `Orders.PickupReportedByPlatform` / `Orders.DeliveryReportedByPlatform` (HTTP 400, client key `ordersInvalidStatusForAction`) before any provider call or status change; see `OrderDeliveryPolicy`.

**Per order (WAS-318).** `OrderDeliveryPolicy` (`src/Wasla.Application/Orders/OrderDeliveryPolicy.cs`) decides from the order's platform and its [fulfillment mode](#fulfillment-mode-was-318):

| Mode | Courier left (`RefuseCourierPickup`) | Delivered (`RestaurantCompletesFrom`) |
| --- | --- | --- |
| Platform courier, unknown | Refused on every current platform: the platform reports it | Trendyol GO: refused, the platform reports it. Yemeksepeti: from `OnTheWay`, in Wasla alone (WAS-319) |
| Restaurant courier (WAS-319) | From `ReadyForPickup` on both platforms (`RestaurantReportsCourierSteps`) | From `OnTheWay`: Trendyol GO is told, Yemeksepeti has no such report |
| Customer pickup | Refused: a pickup has no courier | From `ReadyForPickup`, without `OnTheWay`, on a platform whose completion call Wasla sends (`RestaurantCompletesPickup`): Yemeksepeti `order_picked_up` (WAS-320) and Trendyol GO `manual-delivered` (WAS-315) |

The Delivered command reads the order inside the order action claim and takes its starting status from the policy, so the status check, the single-winner write and the refusals stay as described below. A pickup order on a platform without the call is refused exactly as before: `Orders.InvalidStatusForAction` while it is `ReadyForPickup`, `Orders.DeliveryReportedByPlatform` when the platform has reported it `OnTheWay`. The screens show "Picked up by customer" (`Orders.MarkPickedUp`) only where the policy allows it: the Orders list and detail panel ask `OrderLifecycleActionsModel.CanCompletePickup`, and the Live Screen reads `restaurantCompletesPickup`, which the server sets in the snapshot. Its confirmation follows the employee's preference like Mark ready.

**The restaurant's own courier (WAS-319).** The Orders list, the order's side window and page, and the Live Screen show "Courier left" (`Orders.HandToCourier`, Turkish "Yola çıktı") on a ready order and "Mark delivered" (`Orders.MarkDelivered`, "Teslim edildi") on an order on the way, where the policy allows them. A server-rendered screen opts in with `OrderLifecycleActionsModel.OffersCourierSteps` (the Orders list, the side window and the order page, the Live Screen's detail modal and its Focus panel), and the Live Screen's own cards read the answer from the snapshot ([live-screen.md](live-screen.md#lifecycle-actions-on-live-screen)). Both follow the employee's confirmation preference. The Mark delivered button carries `data-order-variant`, which picks the text of the question: `delivery` says that the platform is told, `delivery-in-wasla` that the order ends in Wasla only. When nobody presses "Courier left", the order stays Ready; a late press works.

#### Orders without a provider (WAS-411)

An order of the restaurant's own channel (`FoodPlatform.OwnChannel`) has no provider, so nobody outside Wasla is told about its steps. `FoodPlatforms.HasProvider` is the one rule for it:

- **Approve, Reject, Mark ready and Picked up by customer are Wasla's own writes.** They need no `PlatformConnection` and no store check, and they call no provider. Everything else is the same as for a platform order: the action claim, the conditional write, the milestones, one `ChangeVersion` and one notification per step.
- **A customer pickup** ends from `ReadyForPickup`. **The restaurant's own courier** (WAS-420) has both steps, Courier left and Mark delivered. An order with another mode, or none, has neither.
- **Reject takes one of Wasla's own four reasons** (WAS-419, `OrderRejectReasons`): 1 too busy, 2 item unavailable, 3 closed, 4 other. It is stored with the order like a platform's (`CancellationReasonPlatform` is `OwnChannel`) and sent to nobody. The operator reads `Orders.RejectReason.OwnChannel.{id}`; the sentence meant for the customer is `OwnChannel.Reason.{id}` (`OrderRejectReasons.CustomerTextKey`, which also has one for an order nobody answered). The ids are stored, so a number never changes its meaning. Code 2 counts as [out of stock](reporting.md#products-of-cancelled-orders-was-281) in the reports.
- **Automatic approval does not apply** (WAS-413): the order is stored without an `AutoApproveState` and waits for the operator.
- **Cancelling after approval** (WAS-417) is the [same action](#cancelling-an-accepted-order-was-302) as for a Trendyol GO order, from `Preparing` and `ReadyForPickup` and with the four reasons above, as one write without a provider call. Taking a product out is refused.
- **An order nobody answers is cancelled** (WAS-417). Still `New` ten minutes after it was placed (`OrderAcceptDeadline.TimeToAccept`, the time the Live Screen [warns about](live-screen.md#time-left-to-accept-a-new-order-was-367)), it is cancelled by the Worker's next pass over the restaurant (`UnansweredOrderCanceller`, called by `OrderSyncService` before it looks at the connections), so a restaurant without any connection is served too. One conditional write per order, only while it is still New: an approval or rejection that came first stands, and a later one is refused. It sets `CancelledAt` with the source `AutomaticCancellation` and the origin `NotAnswered`, without a reason, and its automatic receipt is no longer owed; one `ChangeVersion` and one notification. At most 50 orders per pass, oldest first. A failure is logged, waits for the next pass and never stops the restaurant's synchronization. While the Worker does not run, nothing cancels the order, and it can still be approved. The order's details say "Cevaplanmadığı için iptal edildi", and the reports count it as a cancellation, [not as a rejection](reporting.md#how-cancelled-orders-ended-was-200).
- **An automatic receipt it still owes** is made up by the Worker like any other order's ([synchronization.md](synchronization.md#new-order-automation-after-a-stop-was-178)), also for a restaurant without an active connection (WAS-413).
- **It cannot be connected as a platform.** The platform filters of Orders and Reports offer it to a business that has the right (WAS-412, `PlatformFilterOptions`).
- **Its name** (WAS-414) is "Web Sipariş" (`Orders.PlatformOwnChannel`, translated on screens, the same in every receipt language) beside a shop sign in place of a logo ([design system](../frontend/design-system.md#platform-logos-in-badges)). What the screens say of its steps names no platform: the lifecycle buttons carry the order's platform (`data-order-platform`), and `orders-actions.js` asks with the channel's own texts; the courier steps in the order's details do the same through `DeliveryText.ToldKey`.

Customers place such an order on the restaurant's [own order page](own-channel.md).

#### A delivery no platform reports (WAS-319)

Yemeksepeti has no delivered report in either direction (its answer of 2026-12-26: `order_picked_up` is the last one, and it closes the order itself after a time it does not state). `OrderDeliveryPolicy.DeliveryIsKnownOnlyToWasla` names these orders: every Yemeksepeti order that is not a customer pickup, whoever carries it. For them Delivered is Wasla's own record (owner's decisions of 2026-12-26):

- **The restaurant may end it.** Delivered from `OnTheWay` writes the status with no provider call. It needs no connection and no store check, because nothing is sent, so an order whose connection was removed or changed its store can still be ended.
- **Otherwise Wasla ends it one hour after it left** (`ClosesOnItsOwnAfter`). The Worker's pass over the restaurant (`UnreportedDeliveryCloser`, called by `OrderSyncService` before it looks at the connections) closes `OnTheWay` orders whose `UpdatedAt` is at least an hour old. `UpdatedAt` is the time the order left or of a later change, so an order can close late but never early. `OnTheWayAt` is not used for it, because a departure that sync could not date has none. Each order is one conditional write that checks the status and the hour again, with one `ChangeVersion` and one notification; at most 50 orders per pass, oldest first. A failure is logged, waits for the next pass and never stops the restaurant's synchronization. The first pass after the release also closes the Yemeksepeti orders that were already on the way. Without this, orders would stay on the way for ever and be missing from the reports, which count Delivered orders.
- **A departure whose answer was lost** ([recorded call](#recorded-provider-calls-was-320)) stays Ready and is never sent again. The restaurant said that its courier left, so the hour counts from that call.
- **An order whose package came back undelivered does not close** (WAS-373): neither while it waits nor while it is given again. Sent out again, its hour counts from that departure (`Deliveries.DepartedAt`), not from the order's times.
- **A later cancellation wins.** `ORDER_CANCELLED` after such a Delivered makes the order Cancelled and clears `DeliveredAt` (see [Sync status merge](#sync-status-merge)). A pickup's completion was reported to the platform and stays.

Trendyol GO is not part of this: it reports its own courier's delivery, takes the restaurant courier's `manual-delivered`, and no order of it closes on its own.

#### Recorded provider calls (WAS-320)

A lifecycle step whose provider call must never be sent twice is recorded before the call. Today that is the pickup handover and the own courier's delivery on Trendyol GO (`MarkDeliveredAsync`), the own courier's departure (`MarkOnTheWayAsync`, WAS-319) and Yemeksepeti's Mark ready (WAS-338); the Trendyol GO Mark ready call is not recorded and keeps its behavior. A recorded step whose client sends nothing (a Yemeksepeti pickup made ready) records and clears in the same action. Inside the order action claim:

1. A conditional write, committed on its own, sets `Order.ProviderCallTarget` to the step's status and `ProviderCallStartedAt`, while the order is still in the required status. If the record already names this step, the provider is not called and the action answers `Orders.ProviderStepUnconfirmed` (client key `ordersProviderStepUnconfirmed`).
2. The provider call. Success: the transition's conditional write records the status and clears the record (every transition clears it). A failure that certainly did not change the order on the provider (the client refused before sending, the same rule as the automatic approval's; or a 401 or 403 answer) clears the record and fails with `Orders.OrderActionFailed`, so the operator may try again. Any other failure (no answer, a timeout, another answer) keeps the record and answers `Orders.ProviderStepUnconfirmed`.
3. If the local write fails after the provider accepted, the record stays: the next press is refused the same way and never calls the provider again.

Only a provider status settles an order with an unconfirmed step (for a Yemeksepeti pickup, the middleware's `ORDER_PICKED_UP` or `ORDER_CANCELLED`; for a rider order made ready, `ORDER_PICKED_UP` moving it on the way, or `ORDER_CANCELLED`; for a Trendyol GO order, the next poll or webhook that reports the package `Shipped`, `Delivered` or cancelled). The one exception is a Yemeksepeti own-courier departure, which Wasla [closes after an hour](#a-delivery-no-platform-reports-was-319). A record left on an order that has since moved on is ignored. The tenant migration `AddOrderPickupAndProviderCall` adds `ProviderCallTarget`, `ProviderCallStartedAt`, `PickupCode` and `PickupAt` as nullable columns and writes no data.

Rules observed in source:

- Wrong current status → fail (`Orders.InvalidStatusForAction`).
- Provider failure → local status is **not** advanced.
- An automatic accept whose result is unknown (WAS-178): Approve and Reject are refused with `Orders.AutoApproveUnconfirmed` (HTTP 400, client key `ordersAutoApproveUnconfirmed`) before any provider call, also for an order whose automatic call was started by a process that has since stopped. The screens show a note instead of the two buttons; only a provider status observed by sync settles the order ([synchronization.md](synchronization.md#new-order-automation-after-a-stop-was-178)).
- An automatic approval still pending (WAS-178, `Due`): an Approve or Reject that has passed its checks ends it under the order's claim before the provider call, whatever the call's outcome, so a failed accept or reject is never followed by an automatic accept. If that write fails, the provider is not called.
- Reject cancels the whole order on the provider, with the operator's reason where the platform has reasons (`OrderRejectReasons`, `src/Wasla.Application/Orders/OrderRejectReasons.cs`). Trendyol GO has 621, 622, 623 and 627. Yemeksepeti has Wasla's ids 1 to 5 for five documented Delivery Hero reasons (WAS-306, [yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md#accept-and-reject-waslaintegrations)). The restaurant's own channel has [four of Wasla's own](#orders-without-a-provider-was-411). A platform without a list would take no reason and keep its reject unchanged.
  - **Choosing.** Every Reject button (Orders table, Live Screen board, Live Screen detail modal, the order-path page, the side window) carries the order's platform and goes through `orders-actions.js`. For a platform with reasons it opens the one reject dialog of the page (`_OrderRejectDialog.cshtml`): only that platform's reasons, none preselected, then Reject. Confirming without a reason shows a localized message and posts nothing; Cancel and Escape post nothing. A Reject inside the Live Screen detail modal closes that modal first, because Bootstrap does not stack modals; focus then returns to the order's details button. Bootstrap ignores `hide()` while a modal is still fading in or out, so the flow follows each modal's own events: a detail modal still opening finishes opening and is then closed, and only then does the reject dialog open. Reject, Cancel or Escape on the reject dialog settles the outcome once: clicked while it is still opening, it closes as soon as it has opened, and later clicks while it fades change nothing, so one confirmation posts once. Platforms without reasons use the shared confirmation dialog (see [Confirmations](#confirmations-was-119)) and post no body.
  - **Checking.** `POST /orders/{id}/reject` takes `reasonId` as a form field (antiforgery and `CanManageOrders` as before). `OrderActionService` reads the order from the signed-in tenant's database, checks the status, then checks the reason against the stored order's platform, before choosing a connection or calling the provider. A missing reason fails with `Orders.RejectReasonRequired`, a reason the platform does not offer (or any reason for a platform without reasons, or a value that is not a number) with `Orders.RejectReasonNotSupported`; nothing changes and no provider is called.
  - **Provider.** `RejectOrderAsync(connection, order, reasonId)` gets the stored order and the checked reason. Trendyol GO sends the package's item ids and the reason ([Trendyol GO reject](../integrations/food-platforms.md#trendyol-go-reject)) and refuses, before any request, a stored package without a complete item id list. Yemeksepeti sends the reason's Delivery Hero code to the reject callback stored with the order, and refuses, before any request, an order without one on the configured callback host. A refused or failed provider request fails with `Orders.RejectFailed` and the order stays `New`. Concurrent and repeated rejects follow the order action claim and the conditional status write below: one provider call, later requests get `Orders.InvalidStatusForAction`.
- Connection selection: the tenant's active `PlatformConnection` for the order's platform, used only while it still has the store the order was imported under; otherwise the action fails with `Orders.StoreNotConfirmed` before any provider call ([The store an order was imported under](#the-store-an-order-was-imported-under-was-241)).
- Legacy `TryUpdateStatusAsync` only allows changes while status is still `New` and does **not** call the provider (older path; approve/reject/lifecycle methods are the operational API).

There is no free-form transition graph in code beyond the rows above.

### Cancelling an accepted order (WAS-302)

"Siparişi iptal et" ends an order that the restaurant has already accepted and cannot make after all.

| Rule | |
| --- | --- |
| Platforms | Trendyol GO, and the restaurant's own channel, where the write alone cancels the order ([no provider](#orders-without-a-provider-was-411)). A Yemeksepeti order has no such action and the server refuses one: after the accept the platform takes only delivery reasons, none that a kitchen has |
| Statuses | `Preparing` and `ReadyForPickup`. A New order is rejected; one that has left or ended is refused with `Orders.InvalidStatusForAction` |
| Not while | A [removal](#taking-a-sold-out-product-out-of-an-order-was-375) has no known end or the order waits for its new package (`OrderItemRemovals.UnconfirmedKey`), or a departure or handover [has no answer](#recorded-provider-calls-was-320) (`Orders.ProviderStepUnconfirmed`) |
| Who | `CanManageOrders`, like Reject |
| Reason | One of the platform's four of a rejection (`OrderRejectReasons`), chosen in the reject dialog with its own words; nothing is preselected |

`POST /orders/{id}/cancel` takes `reasonId` (`IOrderItemRemovalService.TryCancelAcceptedAsync`, `OrderActionService.Cancel.cs`; the rules are in `OrderCancellations`). It uses the order's claim and the connection and store checks of the other actions, and sends the [call of the reject](../integrations/food-platforms.md#trendyol-go-reject) with every unit of the stored package, with no transaction open. Then:

- **Accepted.** One conditional write sets `Cancelled` with `OperatorCancelled` and the reason, clears an accept that the platform is still owed for a new package (`PackageStepDue`), and ends an open [courier delivery](#courier-deliveries-was-373). It matches the order while it is Preparing or Ready with the package that was named, so a poll that makes it ready meanwhile changes nothing. When a poll stored the platform's own report first, the operator's origin and reason replace it ([Echo during the action](#how-an-order-ended-was-200)).
- **Refused** (4xx, 401, 403, or refused before sending): the order stays as it is, `Orders.CancelFailed`.
- **No usable answer** (timeout, lost connection, 5xx): the order is read after 2 and after 5 seconds, and the request is never sent again by itself. Cancelled there: recorded as above. Unchanged: `Orders.CancelFailed`, and the operator may press again. It cannot be read: `Orders.CancelUnconfirmed`, which says that no answer came. The order stays as it is, and the next poll records a cancellation as `RestaurantOnPlatform`, because it cannot tell whose it was.

The button is a quiet text under the products, in the order's side window and page, the Live Screen's dialog and the Focus panel (`_OrderItemRemovalOpen.cshtml`), away from the next step. The Board's and the List's cards have none. A receipt that was printed or waits behaves as for every other cancelled order.

**What is known about the platform.** Its documentation does not say that this call is taken after the accept. The stage API took it for a `Created`, a `Picking` and an `Invoiced` package (2026-12-27, test orders). It was never seen with a real order, and not on stage through this action.

Tests: `Orders/OrderCancelAcceptedTests` (form post, provider request, answers, polls, courier delivery, roles and the button, over a fake store), `Orders/OrderItemRemovalSqlServerTests` (several people cancelling and removing at once), `Web/OrderItemRemovalBrowserTests` (the button and the dialog on every screen).

### Taking a sold-out product out of an order (WAS-375)

When a product is sold out the restaurant takes it out of the order instead of rejecting the whole order. It moves no status. **The platform decides:** the lines, their quantities and the total change only with what the platform reports next.

| Rule | |
| --- | --- |
| Platforms | Trendyol GO ([the request](../integrations/food-platforms.md#trendyol-go-partial-cancellation-was-375)). Yemeksepeti, with [rules of its own](#on-yemeksepeti) ([the request](../integrations/yemeksepeti-direct.md#taking-products-out-of-an-order-was-375)) |
| Statuses | `New` and `Preparing`; on Yemeksepeti only `Preparing`. The Trendyol GO stage API also takes it for a ready package; Wasla does not offer it there |
| Who | `CanManageOrders`, like Reject |
| What | One or more lines with a number of units each, in one request; on Yemeksepeti whole products, [some after a call to the customer](#on-yemeksepeti). At least one unit stays: taking out everything is a rejection of a New order, and of an accepted one a [cancellation](#cancelling-an-accepted-order-was-302), on Yemeksepeti on the platform's own side |
| Again | After an accepted removal has arrived, after a refusal, and after a try that did not work. Never while an earlier request has no known end or the order waits for its new package |

`GET /orders/{id}/remove-items` reads the dialog with the order's lines as they are, `POST /orders/{id}/remove-items` sends the choice (`IOrderItemRemovalService`: `OrderItemRemovalService` with `OrderActionService.ItemRemoval.cs`) as `lines[]`, `quantities[]` and `itemsToken`, a fingerprint of the lines the dialog was drawn with: a choice made on other lines is refused. The service uses the order's claim, the connection and store checks and the refusal of an order whose automatic accept is unknown, like the other actions, and [records the request before the call](#recorded-provider-calls-was-320), in columns of its own because it has no target status.

| `Order.ItemRemovalState` | Meaning | Ends |
| --- | --- | --- |
| `Calling` (1) | The provider is being asked | With the answer. A process that stopped leaves it |
| `Accepted` (2) | The provider accepted | When the order moves to its new package. When a complete poll five minutes later still shows every unit: `NotDone` |
| `Refused` (3) | A 4xx answer to the first request: the order is unchanged | With the next request |
| `Unconfirmed` (4) | No usable answer, and the order could not be read either | With the new package, or with the first complete poll that has read everything up to 5 seconds after the request: then `NotDone` |
| `Checking` (5) | No usable answer; Wasla reads the order | As below. A process that stopped leaves it, like `Calling`; the same poll ends both |
| `NotDone` (6) | The order was read after the last request and still has every unit | With the next request |
| `AmountsUnknown` (7) | Yemeksepeti only: the products are out, but the notice had no order that can be read, so what the order costs now is not known | With a later notice that has one |

Yemeksepeti uses `Calling`, `Checking` and `Unconfirmed` [in its own way](#on-yemeksepeti), and never `Accepted` and `NotDone`.

A request that certainly reached nothing (refused before sending, 401, 403) leaves no state, and the operator may try again. After five minutes in `Calling`, `Checking` or `Accepted` the screens say that the result is not known (`OrderItemRemovals.WaitsFor`).

#### No usable answer

Owner's decision of 2026-12-27 for a timeout, a lost connection or a 5xx answer on Trendyol GO. All of it happens in the operator's press, under the order's claim:

1. Wasla reads the order, after 2 and after 5 seconds. When the units are out, it is done.
2. When every unit is still there, the same request is sent once more: the same package and the same unit ids, never units looked up again. An accepted request closes its package, so the second one cannot take anything else out.
3. Whatever the second request answers, a 4xx too, the order is read again and decides.
4. Still unchanged: `NotDone`. The order says "Ürün çıkarılamadı" with "Yeniden dene" (`POST /orders/{id}/remove-items/retry`), which asks for the same products while the order still has them as they were.
5. The order cannot be read: `Unconfirmed`. The Worker's polls settle it, and the Worker never sends the request.

An accepted request is followed by the same two readings, so the change is usually on the screen when the dialog closes. The dialog waits at most 8 seconds; after that the order shows "kontrol ediliyor" and the result comes as a message. Reading back is one attempt without the retry pipeline (`ReconcileConnectionAsync` with `retry: false`). A client whose orders cannot be read by time (the mock) skips it. Whether a request may be sent twice is a rule of each platform (`OrderItemRemovals.ResendsWithoutAnAnswer`).

#### The order goes on in a new package

Trendyol GO [closes the package and opens a new one](../integrations/food-platforms.md#trendyol-go-partial-cancellation-was-375) for what is left. In Wasla it stays one order (`OrderIngestion`):

- **Matching.** An unknown package joins an order of the same platform, store and order number when every one of its units is the order's own. Only an order that is New, Preparing or Ready takes one, or one on the way whose old package is known to be closed. A delivered, cancelled or failed order never does. Same number but other units: it is stored as an order of its own and logged as a warning.
- **What moves.** `ExternalOrderId` and the idempotency key. The order keeps its id, Wasla number, times and status; `CreatedAtPlatform` stays the first package's (`PackageReplacedAt`). The old id goes to `OrderPreviousPackages` (platform ids and the preparation time only, no customer data), so a late report of the old package finds its order, changes nothing and never becomes another order. Because an order's key can change now, it is looked up in two reads, the id by the key and then the row (`OrderIngestion.FindByKeyAsync`); one read of both deadlocks with the move. What an old package or a late status of it says is dropped when the order has moved before the writer gets its row, so products that are gone do not come back.
- **What changed.** `OrderItems` holds only what is left, so totals, reports and every reader of the items stay as they were. What is gone is added to `RemovedItemsJson`, with what it added to the total when that is more than its unit price (`amount`, a product with paid extras, from WAS-408 on), `ItemsChangedAt` is set, and `TotalBeforeItemsChanged` once. It counts the same when somebody took the product out on the platform's panel, because the kitchen has to know either way. An open request ends, whatever its answer was.
- **The closed package.** `UnSupplied` with only some units cancelled is no cancellation: it sets `PackageClosedAt`, the order stays as it is and nobody can take out more until the new package has come. After five minutes the screens say that the result is not known. `UnSupplied` with every unit cancelled cancels the order as before. A closed package that Wasla has never seen is skipped; its new package is the order.

**Telling the platform again.** The new package is a new order there, and one that nobody accepts is cancelled. So an order that was already accepted owes the accept (`PackageStepDue`), and "ready" after it when the kitchen had finished. It is sent right after the press, or by the Worker after the poll that found the package:

- With the preparation time the old package stated, otherwise [the restaurant's setting](#preparation-time-sent-with-an-accept-was-356), as with every accept.
- At most three times by itself, at least 20 seconds apart, counted on the order before each call (`PackageStepTries`), so a restart does not begin again. Before each repetition the package is read, and it is sent only while the platform still shows it as not accepted; when it cannot be read, nothing is sent and no try is used up.
- After the third failure the order says "Trendyol Go'ya ulaşılamadı, sipariş iptal olabilir" with "Şimdi bildir" (`POST /orders/{id}/tell-platform`), above every other notice about its products.
- "Hazır" pressed while the accept is owed is kept in Wasla, and both are sent in their order. "Yola çıktı" and later steps are refused until the platform knows of the package, because it would refuse them.
- An order whose package was replaced while an accept was on its way owes the accept as well.
- The follow-up takes the order's [action claim](#concurrent-actions-was-104) only when a step is owed. A press that meets a claim is refused, so one taken for nothing would refuse a restaurant's press.

#### On Yemeksepeti

Owner's rules of 2026-12-31. The platform reports the result in a notice of its own (`OrderItemRemovals.ResultComesAsANotice`), and an order cannot be read, so nothing here looks at the order.

**What may go, and after what.** Yemeksepeti takes a product out whatever the customer chose for it. The choice (`OrderItem.UnavailabilityHandling`) decides what the restaurant does first. `OrderItemRemovals.UnitsFor` is the one place of this rule, for the dialog, the service and the Worker. A product goes always as a whole: with 2 of it, both.

| The customer's choice | The dialog says | In Wasla |
| --- | --- | --- |
| `Remove` | "Yemeksepeti'ne göre müşteri, ürün yoksa çıkarılmasını istiyor." | Goes at once, with the normal confirmation |
| `CallCustomerAndReplace` | "Yemeksepeti'ne göre müşteri aranmak istiyor." | Goes after a call |
| `CancelOrder` | "Yemeksepeti'ne göre bu ürün yoksa müşteri siparişi istemiyor." | Goes after a call. The dialog also says that an accepted order cannot be cancelled as a whole in Wasla and that this is arranged with Yemeksepeti |
| None, or a word Wasla does not know | "Yemeksepeti müşterinin isteğini bildirmedi." | Goes after a call |
| `ReduceQuantity` | "Yemeksepeti'ne göre müşteri, eksikse olan kadarını istiyor." | Stays, until the switch `Platform:Yemeksepeti:ReduceQuantityEnabled` is on; then some of its units may go, never all. **Off, because it was never tried** |
| Any of them, for a product without the platform's own code (`remoteCode`) | The choice, and that Yemeksepeti did not send its code | Stays. Wasla sends nothing and makes no code up |
| Any of them, for a product that stands on two lines under one `id` | The choice, and that Yemeksepeti cannot be told which line is meant | Stays |

The sentences name Yemeksepeti as their source, because it sends "call me" for every product when the customer chose differently for each ([what arrives](../integrations/yemeksepeti-direct.md#the-wish-for-a-missing-product)). For a product that stays, the reason stands before the choice, and the line has no box: a switched-off one looked as if it could be ticked. When nothing can go there is no box at all.

**What a line shows** (WAS-402), on both platforms. The same product can be in an order twice, so its toppings and its note stand on the line, and the note again in the question that follows, with the look of the note in the order's details (`wasla-od-item__note`). The amount is what the line adds to the order's total, with its paid extras (`OrderTotalRows.LineAmounts`, by the count of the rows above the total). It is the amount that stands beside the product on every screen. The question names the new total only when the lines and the fees reach the total exactly, so not with a discount or a VAT on top of the prices.

**After a call.** The dialog shows the customer's phone, and "Devam" opens once the person has ticked "Müşteriyle konuştum, ürünü çıkarıyorum". The tick is checked on the server (`customerAgreed`): a request without it is refused when any of its products needs it, and one tick covers all of them. It is about the products chosen when it was set: choosing another one that needs a call clears it. A repetition does not ask again. Nothing records who ticked it. The phone is the one that everybody who may open the order sees in it; without a number the row is left out and the tick stays.

**A new order** has the button too. Its dialog lists the products with the customer's choices, which help to decide between accepting and rejecting, and says one of two things:

- A product can go and another one stays: the order has to be accepted first. When one of the choices is `CancelOrder` it also says that an accepted order cannot be cancelled as a whole in Wasla.
- Nothing could be taken out after the accept either (one product, or none that may go): not to accept the order when a product is missing, but to reject it, with the button to the order's own rejection. After the accept Wasla could neither change nor cancel it.

**From the press to the result.**

1. The request is recorded (`Calling`), then sent. Its answer decides nothing: a 202 only says that it arrived. No answer and a 5xx are treated the same. A 4xx to a first request is a refusal (`Refused`) and is not repeated, a 409 included. A request that was never sent, a refused login included, leaves no state.
2. The press waits up to 5 seconds for the notice, so the dialog usually closes with the result. Otherwise the order says "Yemeksepeti'nin cevabı bekleniyor".
3. No notice for a minute (`OrderItemRemovals.NoticeWaitsFor`): the Worker sends the same request once more (`Checking`, recorded before it is sent). This is the only one Wasla ever sends by itself. It is not sent when the order has left preparation, when the choice no longer fits the order, or more than five minutes after the first request, for example after a long stop.
4. No notice for another minute: `Unconfirmed`. The order says "Yemeksepeti'den cevap gelmedi" with "Yeniden dene". From then on only a person sends the request again. It names whole products or the number that is left, so a repetition takes nothing else out.

**The notices** (`OrderIngestion.ApplyItemChangeAsync` and `RefuseItemChangeAsync`, called by the receiver) work under the order's row lock and need no claim, so one is applied while a press still waits:

- **Done, with the updated order.** Its products and amounts (total, delivery fee, VAT, discount) replace the stored ones, in the stored payload too. Everything else of the order stays, whatever the notice leaves out: the customer, the address, the times, the callback addresses of the later steps, the status. A product that stays also keeps its note, toppings, code and choice when the notice leaves them out ([the rule](../integrations/yemeksepeti-direct.md#taking-products-out-of-an-order-was-375)). What is gone, the notice on the screens and the receipt are the same as for Trendyol GO. The order's id never changes, so nothing is accepted again.
- **Done, without an order that can be read** (missing, another order's, or a product, a quantity, a line price or the total that cannot be read). The products that were asked for are taken out of the lines, and no amount is guessed: `AmountsUnknown`. Every screen of the order says "Belli değil" for the total, and the receipt has no amounts below its lines. The Panel's latest orders say so too. The stored total stays the earlier one, and the reports, the Panel's sums and the API count that. No other product can be taken out of such an order in Wasla. A later notice with a readable order brings the amounts.
- **Not done.** After one request it is a refusal. After a repeated one it may belong to either request, and the other may have worked, so the order stays "no answer".
- **About another product.** Somebody may take a product out on Yemeksepeti's own screen while a request is open. The order changes, and the request ends only for the products that are out: it stays open for those the order still has, at their new places, and the Worker's repetition names only them.
- **Late, repeated, in between.** The same notice again changes nothing and ends no newer request. A notice older than the order, and the order dispatched once more as it was placed, never bring a product back. A cancelled order stays as it is. A notice nobody asked for counts only with a readable order.

Two cases stay open:

- When the first request worked after its repetition was sent, and a person at once asks for another product, a late "not done" for the repetition shows that new request as refused. Its own "done" still changes the order.
- After a request that got no answer (`Unconfirmed`) only the same request can be sent again. No other product can be taken out of that order in Wasla until a notice comes, because by the contract the earlier modification may still be running. Whether an order can stay like this for long has to be seen with real orders.

**The receipt.** A printed receipt then shows products that are gone. With automatic receipts on, the same write sets `ChangedReceiptDue`, and a new receipt is created after the commit; the Worker's recovery creates it later when the process stopped or the old one was still being printed. An old receipt that Print Bridge has not taken yet is cancelled in the same transaction, so the kitchen gets one paper. Nothing is printed for a change found after a gap (WAS-345) or once the order has left the kitchen. With automatic receipts off, the screens ask for a new one. A receipt that follows an earlier one is [marked as changed](../integrations/print-bridge.md#dates-theme-and-accessibility), whoever printed it.

**On the screens.** The button stands under the products in the Live Screen's dialog and Focus view, the side window and the order page (`_OrderItemRemovalOpen`). An accepted order whose only product has to stay has none, on either platform (`OrderDetailResult.OffersItemRemoval`, WAS-404): its dialog could only say no. A new order keeps it, because there the dialog leads to the rejection. One box above the products says how it stands (`_OrderItemChange`, `OrderItemChange.For`). Products that are gone stay at their old place, struck through. The Board and the List: [live-screen.md](live-screen.md#products-taken-out-of-an-order-was-375).

**An open order page and side window learn the answer by themselves** (WAS-399, `orders-item-answer.js`), on both platforms. While the box says that something is on its way (`Waiting`, `Checking`, `Accepted`), they look at the order when the live connection says that it changed, and every 10 seconds while the page is visible: a Kitchen user or a Viewer has no live connection on these screens, a notice can be lost, and nothing announces that five minutes have passed. When the box, the status or the products are no longer what the screen shows, the screen reads its order again, and the window the list behind it too. The look itself is never shown, so a slow answer cannot bring an older state back.

- It ends with the answer, with "no answer", when the window closes, and after ten minutes in any case. After "no answer" only a live notice brings a late one. An order that waits for nothing is not looked at.
- A dialog or the history open over the order, a running action and a pressed button hold the new state back until they are over. The scroll position stays. So does the focus; when its control is gone it goes to the order's heading, never to the next action.
- An ended session is said ("Oturum süresi doldu"), and the looking ends.

**Rollout.** Yemeksepeti needs no migration: `AmountsUnknown` is a new number in an existing column. A process of an earlier version that reads it shows no notice, so Web, Api and Worker are released together. The Yemeksepeti part has no switch, so its [first use after the release](../integrations/yemeksepeti-direct.md#release-and-verification) is on the test restaurant. The tenant migration `AddOrderItemRemoval` adds eleven nullable columns, `ChangedReceiptDue` (false) and `PackageStepTries` (0) with three filtered indexes to `Orders`, and the table `OrderPreviousPackages`. It reads no stored order.

Seen on the stage API with test orders, outside Wasla (2026-12-27): a subset in three statuses, a second removal, and the new package. Through Wasla's own screens, with Web and Worker (2026-12-28): a unit and a whole product out of an accepted order, a second removal, a removal before the accept, the accept of each new package by itself, "ready" on it, the changed receipt as a stored job, and a full cancellation; all with orders for the platform's courier. The same removal or accept sent a second time was answered with 200 and changed nothing. Not verified: production, a store that moved to Uber Eats, how long Trendyol GO waits for the accept of a new package, whether it also sends the `unsupplied` webhook for a part ([handled](../integrations/trendyol-go-meal-webhook-stage-pilot.md)). The mock client accepts and never returns the changed order.

Yemeksepeti: tested only against a fake. What a real order still has to show is listed with [the request](../integrations/yemeksepeti-direct.md#taking-products-out-of-an-order-was-375).

Tests for Yemeksepeti: `Orders/YemeksepetiItemRemovalTests` (the press through Web, the notices through Wasla.Api and the Worker's pass over one database), `Orders/YemeksepetiItemRemovalSqlServerTests` (people, Workers and notices at once), `Platform/YemeksepetiChangedOrderTests`, `YemeksepetiDirectUnitTests` (the request) and the Yemeksepeti part of `Web/OrderItemRemovalBrowserTests`. For Trendyol GO and both: `Orders/OrderItemRemovalTests` (form post, provider request, polls, new packages, repeated steps and receipts end to end over a fake store that replaces packages like the stage API), `Orders/OrderItemRemovalRulesTests`, `Orders/OrderItemRemovalSqlServerTests` (migration, several people and several readers at once), `Orders/order-item-removal.test.js`, `Web/OrderItemRemovalBrowserTests`, `ReceiptChangedOrderTests` in Print Bridge.

### Courier deliveries (WAS-373)

Orders the restaurant's own couriers carry (Wasla Kurye, a paid module). **It is closed for every business:** every operation of `IDeliveryService` except closing an undelivered order first asks `ICourierModuleGate`, which is open only for a business with a courier package. The package, adding couriers, their phones and removing them, and the restaurant's [screens for giving orders](couriers.md#giving-orders-to-couriers) (WAS-384) are in [couriers.md](couriers.md). A restaurant without couriers works as before: a status change reads that the order has no delivery and writes nothing more.

**Records** (tenant database, migration `AddCourierDeliveries`):

| Table | One row is |
| --- | --- |
| `Couriers` | A courier's name and phone number, and when the restaurant removed them. Not a panel user: no `AppUser`, role or panel access |
| `DeliveryTrips` | One round of a courier, from leaving with the first package until none of its packages is on the way. At most one is open per courier |
| `Deliveries` | One order given to one courier. It points to the order and copies nothing of it. An order given again gets a new row with the next `Attempt` |
| `DeliveryEvents` | What happened to a delivery, who did it (a user, the courier, the platform, Wasla) and when. Rows are only added; no customer data |

**States** (`DeliveryStatus`). They do not replace the order's status:

| Delivery | Set by | The order |
| --- | --- | --- |
| `Assigned` | The restaurant gives the order to a courier | Stays `ReadyForPickup`: giving is not leaving |
| `Withdrawn` | The restaurant, before the courier left, also by removing the courier | Unchanged; can be given again |
| `Refused` | The courier, with a reason, before leaving | Unchanged; can be given again |
| `OnTheWay` | The courier starts the trip with the packages they marked, or the restaurant does | `OnTheWay`, or still `ReadyForPickup` when the platform did not answer |
| `Delivered` | The courier or the restaurant | `Delivered`, once its own step succeeds |
| `Undelivered` | The courier or the restaurant, with a reason; [removing a courier](couriers.md#cutting-a-phone-and-removing-a-courier) who is out sets `CourierRemoved` | Unchanged, so normally `OnTheWay` |
| `Cancelled` | The order was cancelled | `Cancelled` |

**Rules** (owner's decisions of 2026-12-27):

- **What can be given.** A `ReadyForPickup` order whose mode is `RestaurantCourier` on a platform whose courier steps the restaurant reports (`OrderDeliveryPolicy.RestaurantReportsCourierSteps`), or an order whose package came back undelivered. An unknown mode cannot. Several orders are decided one by one: one that is already taken does not stop the others.
- **One order, one courier.** Of simultaneous assignments the first wins and the others get `AlreadyWithCourier`, in every process: each one updates the order's row first, so the next one waits and then finds the delivery. The unique filtered index `IX_Deliveries_OrderId_Open` is the last guard.
- **Leaving and delivering are the order's own steps** (`IDeliveryOrderSteps`, implemented by `OrderActionService`), with the same claim, policy, milestone times and [recorded provider call](#recorded-provider-calls-was-320). There is no second path to a platform. Each package leaves on its own, so one refused package does not stop the others.
- **The platform certainly refuses the departure** (not sent, 401 or 403): the delivery stays `Assigned` with `PlatformRefusedAt`. The courier tries again, or leaves the package behind (`Refused`, reason `PlatformRefused`), and the order can be given again.
- **The platform does not answer** (any other failure): the package goes. The order stays `ReadyForPickup` with its recorded call, the delivery is `OnTheWay`, nothing is sent again, and the order cannot be given to somebody else. If the process stopped before it recorded this, the delivery is still `Assigned`; it can then not be taken back or refused, and the next press records the departure without a call.
- **The delivery is recorded first, then reported.** `Delivered` stands whatever the platform answers. When Trendyol GO certainly refuses the report, the order stays `OnTheWay` and the restaurant's Mark delivered, or a repeated report, sends it again; without an answer nothing is sent again and a platform status settles the order. After an unanswered departure the order waits for the platform too, and a Yemeksepeti order closes after its hour.
- **Undelivered.** The order keeps its status, and [the one-hour closing](#a-delivery-no-platform-reports-was-319) stops for it. Given again, it leaves without a second report to the platform, and `OnTheWayAt` keeps the first departure.
- **An undelivered order nobody closes stays open** for as long as nobody decides, with a [quiet notice](couriers.md#an-undelivered-order-until-somebody-closes-it), and an open order keeps its [customer data](#customer-data-is-removed-30-days-after-the-end-was-369).
- **Closing an undelivered order** (`CloseUndeliveredAsync`) makes it `Failed` in Wasla alone: it is not counted as a sale and no platform is told, so on Trendyol GO the restaurant ends it in the provider's panel. It also works while the courier package is closed (owner, 2026-12-28), for a tenant that Wasla Orders serves. If the platform later reports it cancelled or delivered, that wins.
- **The order leads.** Every writer of an order status (`OrderActionService`, `OrderIngestion`, `UnreportedDeliveryCloser`, `UnansweredOrderCanceller`) calls `DeliveryRecords.FollowOrderAsync` in its own transaction. So the restaurant's "Courier left" and "Mark delivered" move the delivery when the courier's phone does not work, a status from the platform wins, and a delivery never pushes the order back. A cancellation after a recorded delivery makes the delivery `Cancelled` and clears its time, as on the order.
- **Times.** `DepartedAt` and `DeliveredAt` are set only when a person reported the step. A delivery the platform or Wasla itself moved has none. A step taken with the order's own buttons names no user in the history.
- **Locks.** A step on an existing delivery takes the order's [action claim](#concurrent-actions-was-104), so it never crosses a provider call; an overlapping step gets `Busy`. Its transaction locks the order's row, then the courier's, then the trip and the delivery, always in that order. Reads that decide something run under the order's lock too. Every change raises the order's `ChangeVersion` once and publishes one `OrderChanged`. `UpdatedAt` moves only when the order itself changes.

**Who may.** The caller checks it: `CanManageOrders` for the restaurant's steps, the courier's own sign-in for a courier's. The service refuses a courier another courier's delivery, and a removed courier every delivery, as `NotFound`.

**From the courier's phone** ([courier-app-api.md](courier-app-api.md), WAS-428) the same operations run, each once per operation number. A report at the door waits ten seconds in `CourierOperations` and can be taken back. Until then the delivery stays `OnTheWay` and no platform is told; then Wasla.Worker records it with [the time the courier pressed](courier-app-api.md#when-the-courier-pressed), or the time it arrived when the phone does not know it, and runs the order's own step. `DeliveredAt` of the order gets the same time, but never one before `OnTheWayAt`, and a trip ends with the latest of its packages, not with the one recorded last.

**Not built yet:** the phone app, giving orders on the Live Screen, notifications, photos, location, the delivery report, and a courier taking a package by its number.

**Rollout.** `AddCourierDeliveries` adds the four empty tables and changes no existing one. Reverting it drops them with everything they hold. It must be applied before this code runs, because every status change reads `Deliveries`. Apply it only with the owner's approval.

Tests: `Deliveries/DeliveryServiceTests` (rules, SQLite), `Deliveries/DeliveryConcurrencySqlServerTests` and `Deliveries/CourierDeliveriesMigrationSqlServerTests` ([../operations/testing.md](../operations/testing.md#sql-server-concurrency-tests)). No real platform has been called with them.

### Confirmations (WAS-119)

The browser's native `confirm()` is gone from tenant pages. `WaslaConfirm` (`wwwroot/js/wasla-confirm.js`, `Shared/_WaslaConfirmDialog.cshtml`, on both tenant layouts) is one accessible Bootstrap dialog. Opening or dismissing it (Cancel, Escape, the close button, the backdrop) sends nothing.

| Action | Asks |
| --- | --- |
| Approve, Mark ready | Only when the employee's preference is on (the default). The dialog names the setting that stops the question |
| Courier left, Mark delivered, Picked up by customer | Always, on every screen (owner, 2026-12-27). The dialog does not point to the preference, and its first focus is on the confirm button |
| Reject, and cancelling an accepted order (WAS-302) | Always. A platform with reasons uses the reason dialog above; its final button is the confirmation |
| Reprint | Always, because it requests another physical copy. A first print does not ask and can never create another copy: when a receipt finished after the button was drawn, the server creates nothing (`412`) and the button shows Reprint. The server decides this in the same serializable transaction that would insert the job, so a receipt finished by another request while the first one is on its way is seen too |
| Taking a product out of an order (WAS-375) | Always: the second step of its own dialog |
| Token regeneration, device removal, reconnect | Always, on the Print Bridge pages |
| Device disable and enable | No (reversible) |
| Practice orders | No, and the preference does not apply |

The preference is one row per employee in the tenant's own database (`UserOrderActionPreferences`), read and saved through `GET`/`POST /order-action-preference` for roles with `CanManageOrders`. No row means confirmations are on. Its switch is in the Live Screen settings menu and, for the Owner and the Manager, in Order settings (`/settings/orders`, WAS-301): one record, two places to change it. Pages read it on load and when the tab becomes visible again. It changes no lifecycle rule, permission or automation.

An order action's dialog closes when confirmed and the button that started it shows progress; security actions keep the dialog open until the server answers, and it cannot be dismissed meanwhile, because closing a screen cannot cancel a request already sent. Inside the Live Screen detail modal the modal closes first, since Bootstrap does not stack modals; focus returns to the action's button, or to the order's details button when that is gone. The order-path page and the side window of the Orders list read the order again after the action (`orders-detail-page.js`, `orders-window.js`; the window's list row too) and focus moves to the next action, or to the order's heading when there is none. In the window the confirmation opens on top and the window stays.

On the Live Screen a refresh never changes what an open dialog is about: when the action stops being possible, the dialog says so and only Close remains. A dialog open or a request out for an order blocks every other entry point for that order.

**Repeated presses.** An action sent without a question changes what is under the pointer: the order's next step, or the next order moving up. For 3 seconds after the screen shows the change (owner, 2026-12-27) that spot does not start what appeared there (`orders-actions.js`); between the answer and the change, at most 10 seconds, the pressed button sends nothing again either; while somebody keeps pressing, the pause ends 1.2 seconds after the last press at the earliest. The control there is dimmed and has `aria-disabled` meanwhile, so it keeps its focus and size. The same button stays usable after a refusal, a press at another place works at once, and scrolling or choosing another order ends the pause. For the keyboard the spot is the focused control, also after a question answered with Enter or Space (the focus moves on to the next step, and the same key would open and answer its question too); it does not hold back the mouse, any other key ends the pause, and a held Enter starts nothing after its first press. A click without a press (assistive tools) is not held back. This guards against slips only; the server's checks decide what is allowed.

**Orders that move.** On the Board and in the List of the Live Screen an order that arrives, leaves or changes its status moves the others, and a finger already on its way would land on another order's button (owner, 2026-12-31). While an order is pressed the orders stay where they are, for 5 seconds at most (`wasla-press-hold.js`), and the new snapshot is drawn right after. For 0.7 seconds after orders moved, a press counts only for an order that stood in the same place before; one on an order that moved, or has just arrived, starts nothing and opens nothing, and the control there is dimmed as above until a press counts again (`orders-live-press-guard.js`). A press that ends on another order than it began on starts nothing either. An order that did not move takes the press at once, scrolling ends the pause, and a click without a press is not held back. In Focus the next step belongs to the one selected order, so nothing moves there. Checks: `live-screen-press-guard.test.js`, `LiveScreenPressGuardBrowserTests`.

The answer to an order action is reported as it is. A refusal (`Orders.InvalidStatusForAction`) or a provider failure says so, and the Orders list, the order's side window and the order page read the order again. A 401 says that the session ended and a 403 that the permission is missing. No answer, a timeout or a server error is not proof of either outcome: nothing is sent again, the current state is read, and the page reports what it found: done only when the order has that action's result status, still waiting, another status, or unconfirmed when the order cannot be read or is not in what was read. Print requests, Print Bridge token regeneration and device removal follow the same rule: a lost answer is never shown as a failure.

### Concurrent actions (WAS-104)

Of several simultaneous actions on one order (two operators, two tabs, a retried request, an operator and Worker auto-approve), exactly one runs; it calls the provider once, raises `ChangeVersion` once and publishes one `OrderChanged`. This holds across every Web and Worker process that shares the tenant database.

1. **Claim before the provider.** Every action first takes the order's claim: a SQL Server application lock in the tenant database (`sp_getapplock`, resource `Wasla.OrderAction.{orderId}`, session-owned, no wait), held on the action's own connection until it has called the provider and written the result (`OrderActionLock`). An action that finds the claim held is refused at once with `Orders.AnotherStepRunning` (`OrderActionResult.AnotherStepRunningKey`, HTTP 400, client key `ordersAnotherStepRunning`, WAS-383): it reads nothing, calls no provider, writes and publishes nothing, and nothing repeats it. The text says that another step of the order is running and to try again shortly, because the order may still take the step; taking products out and "Şimdi bildir" answer the same. When the claim is free, the status is read and checked inside it, so an action that arrives after the winner finished sees the new status and is refused with `Orders.InvalidStatusForAction` (client key `ordersInvalidStatusForAction`).
2. **Single-winner write.** The status change is a conditional update (`… WHERE Id = @id AND InternalStatus = @required`) in the short transaction that raises `ChangeVersion`. Only the first matching write changes the row, and a status Worker sync applied during the provider call (for example the platform cancelling the order) is never overwritten: the action then returns `Orders.InvalidStatusForAction`, logs a warning and publishes nothing. The transition's timestamp (`AcceptedAt`, `CancelledAt`, `DeliveredAt`) is only set when empty.
3. **No request cancellation after the claim.** Once an action holds the claim, its provider call and local write no longer use the request's cancellation token, so a closed browser tab does not leave a provider change without its local status. The provider HTTP clients bound the call with their own timeouts.

Failure handling:

- **Provider failure:** nothing is written or published and the claim is released; a retry is a new attempt.
- **Process stops while holding the claim:** the lock ends with the database session, so the order is not left claimed. A release that fails discards the pooled connection, which ends the session.
- **Provider succeeded, local write failed** (for example the tenant database is unreachable right after the call): the order keeps its old status, and a later retry calls the provider again. No current provider call carries an idempotency key (Trendyol GO lifecycle calls are plain `PUT`s). For the automatic approval, WAS-178 records the call on the order before making it (`AutoApproveState` `Calling`), so it is never made again and the order is shown as unconfirmed instead ([synchronization.md](synchronization.md#new-order-automation-after-a-stop-was-178)). The pickup handover and the own courier's steps are recorded the same way ([Recorded provider calls](#recorded-provider-calls-was-320)). Other operator actions still record nothing before their call.
- **Worker sync upsert** is not claimed. The conditional write keeps an action from overwriting sync, and sync merges into the status committed when its update transaction locks the order row, so it never overwrites an action committed meanwhile (WAS-123, see [Child replace on real updates](#child-replace-on-real-updates)).

The claim needs SQL Server. SQLite-backed unit tests run without it (the conditional write still applies); any other provider is refused. Tests: `tests/Wasla.UnitTests/Orders/OrderActionConcurrencySqlServerTests.cs` ([../operations/testing.md](../operations/testing.md#sql-server-concurrency-tests)).

### Sync status merge

On existing orders, mapped external status is merged via `MergeInternalStatusForSync` before write:

1. If existing is `Delivered`, keep existing, except that `Cancelled` wins over a Delivered only Wasla recorded (`DeliveryIsKnownOnlyToWasla`, WAS-319).
2. If existing is `Cancelled`, keep existing. If existing is `Failed`, keep it unless the platform reports `Cancelled` or `Delivered`: `Failed` is Wasla's own end of an [undelivered order](#courier-deliveries-was-373), which no platform is told.
3. If incoming is `Cancelled` or `Failed`, take incoming (unless already locked by 1–2).
4. Otherwise compare operational progress ranks (`New` 0 → `Preparing` 2 → `ReadyForPickup` 3 → `OnTheWay` 4 → `Delivered` 5; rank 1 belonged to the retired `Accepted`). Incoming with a **lower** rank is ignored so stale provider/mocks do not undo operator progress.

### Child replace on real updates

When a semantic change is detected, sync opens a transaction and first locks the order row by writing `UpdatedAt`, then reads the row and its items and options again (WAS-123). An operator action, auto-approve or another Worker process may have committed a status or items since sync's first read; the comparison, the merge, the transition timestamps and the receipt rule start from what was read inside the transaction, and the row stays locked until the commit. The lock write keeps a newer `UpdatedAt` written during the wait, and the update's time is taken after the lock and never before the stored `UpdatedAt`, so `UpdatedAt` does not move backwards. If the row read again is already semantically equal to the payload, the transaction is rolled back and the order counts as unchanged: no write, no `ChangeVersion` raise, no notification, no receipt. Otherwise sync updates scalars (including `CustomerNote`, money, platform status, etc.), sets `UpdatedAt`, deletes existing `OrderItemOption` / `OrderItem` rows with `ExecuteDeleteAsync`, then inserts items/options from the provider payload, each with its position in the provider's list (`Sequence`, see [synchronization.md](./synchronization.md#order-upsert)), and `SaveChanges`.

### Unchanged-order short circuit

Implemented in `src/Wasla.Infrastructure/Sync/OrderIngestion.cs`.

Behavior when `IsSemanticallyUnchanged` returns true:

- No mutation transaction
- No child delete/reinsert
- No `SaveChanges` for that order
- No `UpdatedAt` bump
- No `RawPayloadJson` rewrite (raw-payload-only differences are intentionally ignored; payload is diagnostic, not canonical)

For an order whose customer data was removed, the payload is compared and stored without its customer ([WAS-369](#customer-data-is-removed-30-days-after-the-end-was-369)).

Real field/item changes still take the existing update path above (which does rewrite `RawPayloadJson`).

Compared fields include merged internal status, platform status, order code, the short order code (when the payload states it), customer fields (with the address directions and call code, compared as stored: trimmed, blank as null, cut to their columns, and with every [address part](#address-parts-and-location-was-365)), note, money, payment fields (with the [meal card](../integrations/food-platforms.md#trendyol-go-payment-and-meal-cards-was-354)), `CreatedAtPlatform`, `PlatformModifiedAt` and `FulfillmentMode` (when the payload sends them; a missing one keeps the stored value), the [courier's expected arrival](#the-platform-couriers-expected-arrival-was-357) (by state and whole minutes), and item/option multisets (not `Subtotal` / `ExternalItemId`, which are not persisted).

### Platform connections

Sync iterates each tenant's platform connections. Each tenant may have at most one PlatformConnection per platform, so an order action cannot choose among several connections for the same platform. The action loads the active connection for `order.Platform` (an order [without a provider](#orders-without-a-provider-was-411) needs none). If that connection is missing or inactive, the action fails (`Orders.ActionFailed`) and does not call the provider. If it no longer has the store the order was imported under, the action fails with `Orders.StoreNotConfirmed` (next section). `StoreId` identifies the location in the provider and is not part of connection uniqueness. Several restaurant locations are separate tenants. See [../architecture/tenancy.md](../architecture/tenancy.md).

### The store an order was imported under (WAS-241)

An order action reaches the provider only with the store the order belongs to. Before WAS-241 an action used whatever store and credentials the platform's connection had at that moment, so after a store change an open order of the previous store was sent with the new store's identity (for Trendyol GO the new supplier id with the old package id).

- **Recorded once.** When ingestion first stores an order (`OrderIngestion.IngestPackageAsync`: polling and the read a webhook event asks for), it copies the `StoreId` and `SupplierId` of the connection the order was fetched for, as that operation loaded it, into `Order.StoreId` and `Order.SupplierId`. Nothing writes them afterwards: sync updates, status observations, actions and connection edits leave them as they are.
- **Checked before every provider call.** Approve, Reject, Mark ready, Courier left and Mark delivered compare the order's store and supplier with the platform's active connection (`OrderStoreIdentity`): the store must be the same and the supplier must be the same or missing on both sides. Values compare like the ingestion ownership check (`ProviderIdentifier.Same`: trimmed, and two all-digit values as numbers, so `00123` is `123`). A supplier added to or removed from the connection is a change. When they differ, the action fails with `Orders.StoreNotConfirmed` (HTTP 400, client key `ordersStoreNotConfirmed`, a localized message that sends the operator to the platform's own panel): no provider call, and no status, timestamp, `ChangeVersion` or notification. The check comes after the status, reject reason and connection checks, which keep their own messages, and runs inside the order action claim, so simultaneous callers still have one checker and the others are refused as contested ([Concurrent actions](#concurrent-actions-was-104)).
- **Not part of it.** The credentials and the executor e-mail say how Wasla calls the provider, not which store an order belongs to: replacing them keeps that store's open orders actionable, and no order holds anything derived from a secret. The connection id is not part of it either: a store removed and connected again is the same store.
- **What a store change does.** A changed `StoreId` or `SupplierId`, or removing the connection and connecting another store, leaves earlier orders with their own store: Wasla sends no action for them, and the operator finishes them in the platform's panel. The connection then fetches the new store's orders, so those earlier open orders usually stop receiving status updates in Wasla as well. Since WAS-347 the restaurant changes the store itself only before the connection's first connection; after it the Wasla team applies a store change from the restaurant's request, with the same effect on earlier orders ([../integrations/store-change-requests.md](../integrations/store-change-requests.md)). Removing and connecting again stays the restaurant's own step.
- **Orders stored before WAS-241** have no store (`StoreId` null), and every provider action on them is refused the same way, because their store cannot be confirmed (owner decision, 2026-11-25). Nothing is backfilled or inferred from the stored payload, and sync never records a store on them later; it still updates their status like any order's. Finished orders take no action anyway, so only orders that are open when the release is deployed are affected: Approve and Reject on `New`, Mark ready on `Preparing`. The CLI's `seed-print-job` test order has no store either.

**Rollout and rollback.** The tenant migration `AddOrderStoreIdentity` only adds the nullable columns `Orders.StoreId` (`nvarchar(128)`) and `Orders.SupplierId` (`nvarchar(64)`), the lengths of the same `PlatformConnections` columns; it writes no data. Before the release, count each tenant's open orders read-only (`SELECT COUNT(*) FROM Orders WHERE InternalStatus IN (0, 2)`, that is `New` and `Preparing`): from the release on, those are finished in the platform's panel. An older release does not start against the migrated schema ([migration gate](../operations/linux-vds-runbook.md#rollback)), so rolling back means restoring the pre-release backups or reverting the migration first. Reverting it drops both columns and every recorded store; applying it again leaves every order without a store, so actions on all orders open at that moment are refused.

---

## Future

- Every successful lifecycle action and every ingested order change is announced to open Live Screens as an invalidation after its save ([../architecture/realtime.md](../architecture/realtime.md#where-order-changes-are-published-was-24)); the snapshot stays canonical.

---

## Source map

| Concern | Location |
| --- | --- |
| Status enum | `src/Wasla.Domain/Enums/OrderStatus.cs` |
| How an order ended | `src/Wasla.Domain/Enums/OrderCancellationOrigin.cs`, `src/Wasla.Application/Orders/OrderCancellationOrigins.cs`, `src/Wasla.Application/Orders/ProviderCancellationReasons.cs` |
| Order / notes | `src/Wasla.Domain/Entities/TenantDb/Order.cs`, `OrderItem.cs` |
| How a milestone time was obtained | `src/Wasla.Domain/Enums/OrderMilestoneSource.cs` |
| Operator actions | `src/Wasla.Infrastructure/Services/OrderActionService.cs` |
| Taking products out of an order | `src/Wasla.Application/Orders/OrderItemRemovals.cs`, `OrderItemChange.cs`, `src/Wasla.Infrastructure/Services/OrderItemRemovalService.cs`, `OrderActionService.ItemRemoval.cs`; new packages: `src/Wasla.Integrations/Platform/TrendyolGo/TrendyolGoReplacedPackages.cs`, `OrderIngestion.cs`; Yemeksepeti's notices: `src/Wasla.Infrastructure/Platform/Yemeksepeti/Direct/YemeksepetiChangedOrder.cs`, `OrderIngestion.cs` |
| Courier deliveries | `src/Wasla.Application/Abstractions/Deliveries/`, `src/Wasla.Infrastructure/Deliveries/`, `src/Wasla.Domain/Entities/TenantDb/Delivery.cs` (with `Courier.cs`, `DeliveryTrip.cs`, `DeliveryEvent.cs`) |
| Closing a delivery no platform reports | `src/Wasla.Infrastructure/Sync/UnreportedDeliveryCloser.cs` |
| Cancelling an own-channel order nobody answered | `src/Wasla.Infrastructure/Sync/UnansweredOrderCanceller.cs` |
| Fulfillment mode and the per-order delivery policy | `src/Wasla.Domain/Enums/OrderFulfillmentMode.cs`, `src/Wasla.Application/Orders/OrderDeliveryPolicy.cs` |
| The store an order was imported under | `src/Wasla.Infrastructure/Platform/OrderStoreIdentity.cs`, recorded in `src/Wasla.Infrastructure/Sync/OrderIngestion.cs` |
| HTTP actions | `src/Wasla.Web/Areas/Tenant/Controllers/OrdersController.cs` |
| Status mapping | `src/Wasla.Infrastructure/Platform/Mapping/DefaultOrderStatusMapper.cs` |
| Sync upsert / merge / short circuit | `src/Wasla.Infrastructure/Sync/OrderIngestion.cs` (polling caller: `OrderSyncService.cs`) |
