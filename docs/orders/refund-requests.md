# Refund requests (WAS-379)

A customer can ask Trendyol GO for a refund after delivery. The restaurant has four hours to answer. Wasla reads these
requests, tells the restaurant, lets it accept or reject each product, and shows what became of them.

What is known about the platform comes from its documentation (read 2026-12-28 and 2026-12-31), its integration team's answer
of 2026-12-29 and one trial on its Stage the same day, made with a script and not through Wasla. **No production account has
been called, and Wasla's own calls have run only against tests and the mock.**

## Reading

- **Client.** `IPlatformRefundClient` (`Wasla.Integrations`), an optional capability like the branch client. Trendyol GO has
  `TrendyolGoRefundClient`: `GET /integrator/claim/meal/suppliers/{supplierId}/claims`, through `TrendyolGoStoreMenuTransport`
  with a limiter of its own (40 requests in 10 seconds; the platform documents 50). Yemeksepeti has none. A value of an
  unexpected type is missing and never costs the page its other requests, also on a page larger than the reader's buffer.
- **Worker.** `OrderRefundWorker`, a hosted service of its own, every five minutes, two tenants at a time. For each active
  connection: the requests that wait (`itemStatuses=WaitingInAction`), then every request of the last three days, whatever its
  state. Once an hour it asks by order number for open requests of the last 30 days that neither list named.
- **Off by default.** `OrderRefunds:Enabled`, for Wasla.Worker (reading) and Wasla.Web (answering); both services read the same
  `wasla.env`. While it is off nothing is asked, nothing can be answered and the screens show nothing.
- **Isolation.** A failure is logged and touches no order, no sync state or badge of the connection and no other tenant. A
  refused call (401, 403, 404, another 4xx) rests that connection's refund reads for an hour.
- **Whose request.** One seller account can hold several stores. Wasla asks for the connection's own store and keeps no
  request that names another. One that names no store is kept only with an order of this database.

## Storing

`OrderRefundRequests` and `OrderRefundItems` (tenant migration `AddOrderRefundRequests`), unique by the platform's ids. The
state is **per product**, because the platform keeps it there. The platform's last word always wins, except that a read which
began before an answer from Wasla could show never takes it back; an unchanged request writes nothing.

- **The order** is found by its package, by a package the platform replaced (WAS-375), and last by the order number when
  exactly one order of the last 30 days has it. A waiting request without an order is kept and named by the platform's
  number; a finished one is not kept.
- **The product's name** comes from the stored order, by the platform's line id. When that does not name it, the screens say
  that it is unknown.
- **Customer data.** The customer's note and photo links are kept only beside an order that still has its customer data, and
  go with it 30 days after the order ended ([lifecycle.md](lifecycle.md#customer-data-is-removed-30-days-after-the-end-was-369)).
  Photos are links to the platform; Wasla loads and stores none. Stage named photos without a host (2026-12-29). Wasla guesses
  none: it remembers that such photos exist (`OrderRefundItems.HasPhotosWithoutLink`, removed with the note), and the box sends
  the reader to the platform's panel.

## Answering

`OrderRefundAnswerService` (`IOrderRefundAnswerService`), from `POST /orders/{id}/refunds/{requestId}/answer` with the policy
`CanAnswerRefundRequests`: Owner, Manager and Cashier. Kitchen and Viewer only see the request.

- **A choice for every product, sent once.** Trendyol GO answers products, not requests: `PUT …/claims/{id}/accept` and
  `…/unresolve` decide only the products they name, and a rejection carries one reason and one note. Without a note the reason's
  own words go along, because the documentation does not say that the note may be missing. Products are matched by their id;
  their order differs between two reads.
- **The request is read first.** Nothing is sent unless exactly the products the person answered still wait, for the amount
  they were shown, and the time is not up.
- **Rejections go first**, one call for each reason, and the request is read again after each. The rest is accepted only when
  every rejection took effect and it still waits. A surprise therefore never gives money away; what was taken by then stays
  and is shown.
- **One at a time.** `OrderRefundAnswerLock`, an application lock in the tenant database, is held from the first read to the last.
  A second person or a second press is refused at once.
- **No call is repeated.** The answer is stored before it leaves: what, the reason, who and when, on the product's row
  (`OrderRefundItems.Answer…`, tenant migration `AddOrderRefundAnswers`), with the result `Unclear`. The note is not stored.
  A clear refusal (4xx, but not 408, which the platform may have applied) settles it, otherwise only a read does: at once, then
  after one and three seconds, then the Worker. A
  read that began at least two minutes after the sending and still shows the product waiting gives the answer up (`NotGiven`),
  and the buttons return. An answer that would wait longer than 30 seconds for its turn after a throttled call is given up
  unsent. After that, and after a 429, nothing is read: the answer is known not to have been given.
- **"You rejected it" needs Wasla's own record.** When nobody answers, the platform rejects by itself, with the same data as a
  restaurant's rejection (seen on Stage). A lost rejection counts as given only when the product was decided after the sending
  and before the time was up; otherwise the screens say "rejected" without saying by whom.
- **A store that moved to Uber Eats** gets its requests already accepted, so there is nothing to answer. If the platform refuses
  an answer with its plain-text 404, the request offers none again (`StoreMoved`).
- **Mock mode** answers through `MockTrendyolYemekRefundClient`. The Worker and Web are two processes, so it keeps its invented
  requests in the machine's temporary folder; services with a private one do not see each other's.

## Time and state

`OrderRefundRules` is the one place for both.

- The time runs four hours from the opening, or from Wasla's first read when that was earlier, so a platform clock that runs
  ahead never promises more time than there is.
- The Stage panel counted 24 hours. The owner decided to keep the documented four (2026-12-29); Wasla refuses an answer after
  them.
- `Waiting`, `AnswerUnclear` (an answer was sent and has no known result), `TimeIsUp` (still waiting at the platform, no result
  known), `UnderReview` (the platform decides, after a rejection or because nobody answered),
  `NotDecided` (a state Wasla does not know), `Accepted`, `Rejected`, `PartlyAccepted`.
- `WaitingForSellerRefund`, which the documentation shows only in an example of a product that is sent again, is `NotDecided`.
- A store that moved to Uber Eats gets requests that are already accepted. They are shown as information, without a notice.

## Screens

Everyone who sees orders sees refund requests. A failed read (`IOrderRefundReader` answers null)
shows the screens without them.

| Where | What |
|-------|------|
| Orders and Panel | A line above the page for every waiting request, whatever the date filter shows (`_OrderRefundStrip`), and a mark beside the order's status (`_OrderRefundMark`) |
| Order details | The box `_OrderRefunds` in the side window, the page, the Live Screen's dialog and Focus: the time left or the result, the customer's reason, note and photo links, the products and the amount, and who answered from Wasla |
| The same box, for who may answer | A choice for each product (`_OrderRefundAnswer`), the reason under a rejected one, what goes back to the customer, and "Send answer" in the order's action bar (`_OrderRefundSend`), or in the box when an order has two requests to answer. The button is off until every product has a choice; a line says what is missing |

`orders-refund-answer.js` asks once before it sends (`_OrderRefundShell`): the products, the amount, and for a rejection an optional
note. It sends the amount it showed, and the server compares it. When the platform could not be read, or someone else was
answering, nothing was sent, and the choices, reasons and note stay. Choices stay when the order is read again meanwhile. After
every answer the order, the list and the line above it are read again. While an answer is unclear the page looks again once a
minute, and when the time ends the choices go.

The time counts down in the browser from the seconds the server names (`orders-refund-time.js`). The Live Screen gets the
waiting requests with each snapshot (`refunds`); there is no live notice of their own. An open Orders page or Panel shows new
requests after a reload.

The customer's reason is translated by its number (`Orders.Refund.Reason.*`); for a number Wasla does not know the platform's
own words are shown.

## Not known

Whether production counts four hours or 24; what a second answer to an answered product and an answer after the time return;
whether production sends photo addresses that can be opened;
whether a rejection without the restaurant's own note is taken (Wasla always sends one); whether the customer sees the note; what
`WaitingForSellerRefund` asks of the restaurant; the time zone of `createdDate` (read as UTC, like the package times).

## Release

1. Apply `AddOrderRefundRequests` and `AddOrderRefundAnswers` to every tenant database before the new Web and Worker start.
2. Set `OrderRefunds__Enabled="true"` when someone can look at the first requests. It turns on reading **and** answering. Compare
   the first request with Trendyol GO's panel (its time, its products, its photos) before it is answered, and its result afterwards.

Turning it off again stops the reading and the answers. What is stored stays and is no longer updated.

## Tests

`Platform/TrendyolGoRefundClientTests`, `Refunds/*` (rules, Worker, reader, answers, roles over HTTP, SQL Server, browser,
`order-refund-notice.test.js` and `order-refund-answer.test.js`), and `Orders/OrderCustomerDataRemovalTests`. The browser tests save the screens as PNG files when
`WASLA_TEST_SCREENSHOTS` names a folder.
