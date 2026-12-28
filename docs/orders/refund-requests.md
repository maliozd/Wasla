# Refund requests (WAS-379)

A customer can ask Trendyol GO for a refund after delivery. The restaurant has four hours to answer. Wasla **reads** these
requests, tells the restaurant and shows what became of them. Part 1, described here, has no call that accepts or rejects a
request: the answer is given in Trendyol GO's own panel.

Nothing here has been seen with a real account yet. Everything about the platform comes from its documentation (read
2026-12-28).

## Reading

- **Client.** `IPlatformRefundClient` (`Wasla.Integrations`), an optional capability like the branch client. Trendyol GO has
  `TrendyolGoRefundClient`: `GET /integrator/claim/meal/suppliers/{supplierId}/claims`, through `TrendyolGoStoreMenuTransport`
  with a limiter of its own (40 requests in 10 seconds; the platform documents 50). Yemeksepeti has none. A value of an
  unexpected type is missing and never costs the page its other requests, also on a page larger than the reader's buffer.
- **Worker.** `OrderRefundWorker`, a hosted service of its own, every five minutes, two tenants at a time. For each active
  connection: the requests that wait (`itemStatuses=WaitingInAction`), then every request of the last three days, whatever its
  state. Once an hour it asks by order number for open requests of the last 30 days that neither list named.
- **Off by default.** `OrderRefunds:Enabled` (Wasla.Worker). While it is off nothing is asked and the screens show nothing.
- **Isolation.** A failure is logged and touches no order, no sync state or badge of the connection and no other tenant. A
  refused call (401, 403, 404, another 4xx) rests that connection's refund reads for an hour.
- **Whose request.** One seller account can hold several stores. Wasla asks for the connection's own store and keeps no
  request that names another. One that names no store is kept only with an order of this database.

## Storing

`OrderRefundRequests` and `OrderRefundItems` (tenant migration `AddOrderRefundRequests`), unique by the platform's ids. The
state is **per product**, because the platform keeps it there. The platform's last word always wins; an unchanged request
writes nothing.

- **The order** is found by its package, by a package the platform replaced (WAS-375), and last by the order number when
  exactly one order of the last 30 days has it. A waiting request without an order is kept and named by the platform's
  number; a finished one is not kept.
- **The product's name** comes from the stored order, by the platform's line id. When that does not name it, the screens say
  that it is unknown.
- **Customer data.** The customer's note and photo links are kept only beside an order that still has its customer data, and
  go with it 30 days after the order ended ([lifecycle.md](lifecycle.md#customer-data-is-removed-30-days-after-the-end-was-369)).
  Photos are links to the platform; Wasla loads and stores none.

## Time and state

`OrderRefundRules` is the one place for both.

- The time runs four hours from the opening, or from Wasla's first read when that was earlier, so a platform clock that runs
  ahead never promises more time than there is.
- `Waiting`, `TimeIsUp` (still waiting at the platform, no result known), `UnderReview` (the restaurant rejected it),
  `NotDecided` (a state Wasla does not know), `Accepted`, `Rejected`, `PartlyAccepted`.
- `WaitingForSellerRefund`, which the documentation shows only in an example of a product that is sent again, is `NotDecided`.
- A store that moved to Uber Eats gets requests that are already accepted. They are shown as information, without a notice.

## Screens

Everyone who sees orders sees refund requests; nobody has a button in them. A failed read (`IOrderRefundReader` answers null)
shows the screens without them.

| Where | What |
|-------|------|
| Live Screen | A quiet toast, without sound and blinking (`orders-refund-notice.js`): the request with the least time, "Talebi aç" and close. Closed or opened it becomes a chip in the counts row and comes back once when one hour is left. The toast for an order about to be cancelled (WAS-367) goes first. Not shown during order training |
| Orders and Panel | A line above the page for every waiting request, whatever the date filter shows (`_OrderRefundStrip`), and a mark beside the order's status (`_OrderRefundMark`) |
| Order details | The box `_OrderRefunds` in the side window, the page, the Live Screen's dialog and Focus: the time left or the result, the customer's reason, note and photo links, the products and the amount |

The time counts down in the browser from the seconds the server names (`orders-refund-time.js`). The Live Screen gets the
waiting requests with each snapshot (`refunds`); there is no live notice of their own. An open Orders page or Panel shows new
requests after a reload.

The customer's reason is translated by its number (`Orders.Refund.Reason.*`); for a number Wasla does not know the platform's
own words are shown.

## Not known from the documentation

From which moment the four hours run and what happens after them; whether products of one request can be answered separately;
what `WaitingForSellerRefund` asks of the restaurant; the time zone of `createdDate` (read as UTC, like the package times).

## Release

1. Apply `AddOrderRefundRequests` to every tenant database before the new Web and Worker start.
2. Set `OrderRefunds__Enabled="true"` for Wasla.Worker when someone can look at the first answers, and compare one request with
   Trendyol GO's panel: its time, its products and its result.

Turning it off again stops the reading. What is stored stays and is no longer updated.

## Tests

`Platform/TrendyolGoRefundClientTests`, `Refunds/*` (rules, Worker, reader, SQL Server, browser and
`order-refund-notice.test.js`), and `Orders/OrderCustomerDataRemovalTests`. The browser tests save the screens as PNG files when
`WASLA_TEST_SCREENSHOTS` names a folder.
