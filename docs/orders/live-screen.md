# Live Screen

**Owns:** Live Screen purpose, routes, Board/List/Focus, snapshot polling, DOM reuse, lazy details, operational attention (sound / browser notifications), and non-regression boundaries versus Orders.

**Does not own:** full order lifecycle rules ([lifecycle.md](./lifecycle.md)), general frontend module map ([../frontend/architecture.md](../frontend/architecture.md)), design tokens ([../frontend/design-system.md](../frontend/design-system.md)), live receipt print status ([../architecture/realtime.md](../architecture/realtime.md)).

---

## Purpose and product split

**Orders (`/orders`) is management / search / history.**

**Live Screen (`/orders/live-display`) is real-time operational handling.**

Current implementation must keep that split. The Live Screen reads one canonical snapshot (`/orders/live-data`). Since WAS-24 a live invalidation (`OrderChanged` over SignalR) makes it read that snapshot as soon as an order is stored or changed (since WAS-403 also when automatic approval or automatic receipts are switched), and polling continues as the safety net ([Live invalidation](#live-invalidation-was-24), [../architecture/realtime.md](../architecture/realtime.md)). Do not turn Orders into a second live kitchen surface.

---

## Current implementation

### Routes and pages

| Route | Role |
| --- | --- |
| `GET /orders` | Management Index: filters, paged table, open Live Screen link |
| `GET /orders/history` | Redirects to `/orders` with query preserved |
| `GET /orders/table` | HTML table partial used after lifecycle actions on Orders (not Live Screen polling) |
| `GET /orders/live-display` | Live Screen page (`LiveDisplay.cshtml`, layout `_OrdersDisplayLayout`) |
| `GET /orders/live-data` | JSON snapshot polled by Live Screen |
| `GET /orders/live-screen` | Legacy HTML card partial; **not** what the Live Screen coordinator polls today |
| `GET /orders/{id}/detail-panel` | Lazy HTML detail for the modal; with `?view=focus` the Focus panel, with `?view=window` the side window of the Orders list |
| `POST /orders/{id}/approve` … `mark-ready` | Lifecycle actions (shared with Orders). Approve moves the order straight to Preparing (WAS-185); after Mark ready the restaurant has a step only where it reports one itself: a pickup's handover (WAS-320), its own courier's departure and the delivery (WAS-319), see [below](#lifecycle-actions-on-live-screen). Otherwise `OnTheWay` and `Delivered` come from provider sync ([lifecycle.md](lifecycle.md)) |

Controller comments that say the UI “still polls the HTML partial” are **stale relative to JS**: `orders-live-store.js` fetches `liveDataUrl` (`/orders/live-data`).

Authorization: Live Screen actions use `CanViewLiveScreen` where applied on those endpoints.

### Snapshot query

`OrderReadService.GetLiveScreenSnapshotAsync`:

- Includes active statuses: `New`, `Preparing`, `ReadyForPickup`, `OnTheWay`. There is no `Accepted` status: approving an order starts its preparation ([lifecycle.md](lifecycle.md#acceptance-starts-preparation-was-185))
- Plus `Delivered` only when `DeliveredAt` is within the last **2 minutes** (null `DeliveredAt` omitted; synchronization leaves it null for a delivery it cannot date, such as one a recovery poll imports, and Wasla leaves it null for a Yemeksepeti delivery it closed on its own, see [lifecycle.md](lifecycle.md#milestone-times)). Orders leave only the Live Screen; they stay on the Orders page and in history.
- Line items: product name, quantity, notes, and the names of the item's options in the provider's order (`OrderItemOrdering`; names only, the surcharges stay in the details)
- Order-level `CustomerNote` (trimmed; whitespace → null)
- `acceptDeadline` (`dueAtUtc`, `warnAtUtc`, `ringAtUtc`) on a New order that is cancelled when nobody accepts it, otherwise null (WAS-367, [below](#time-left-to-accept-a-new-order-was-367))
- `courierArrival` (`state`, `earliestAtUtc`, `latestAtUtc`) when the platform's courier collects the order and has an estimate or is missing, otherwise null (WAS-357, [below](#the-platform-couriers-expected-arrival-was-357))
- `customerAddressDirections` (trimmed; null when none, WAS-330). No view shows it, the name, the address or the door code on a card or a line: the order's dialog does. They stay in the order's content signature, so an open Focus panel is read again when one of them changes. The call code and the phone are not in the snapshot
- Header counters: today’s orders and today’s cancelled orders by order time (`OrderedAt`, Turkey local day; WAS-125), so a recovery import of yesterday's orders is not counted as today's
- A cancellation is not announced: a cancelled order leaves the snapshot (it is not an active status), so its card disappears and only the cancelled counter changes, with no sound or banner. Its receipt, if it was still waiting for Print Bridge, is not printed (WAS-341, [../integrations/print-bridge.md](../integrations/print-bridge.md#job-flow)); a receipt already printed is not recalled. An alert for a cancellation, on screen or on paper, is an open product decision (WAS-341)
- Each order carries `placedAtUtc` (the provider's creation time, or null) beside `receivedAtUtc`. Cards and lines time (elapsed) and sort by the order time: `placedAtUtc`, otherwise `receivedAtUtc`. See [lifecycle.md](lifecycle.md#order-times-was-125)

### Views: Board, List, Focus

On the screen they are "Pano", "Tabela" and "Odak" (Board, Departures and Focus in English). `orders-live-view.js` + `orders-live-store.js`; the List's lines are `orders-live-list.js`:

- Modes: `board` (default), `list`, `focus` (legacy stored value `cards` → board)
- Preference key: `Wasla.liveScreen.viewMode` (overridable via `viewModeStorageKey`)
- **One selected view is materially rendered** into `#ordersLiveScreenHost`. Switching view refreshes that host; unused view trees are not kept as duplicate full DOMs
- Board (3+2, the owner's B2 choice of 2026-12-16, Figma `2687:10436`): New, Preparing and Ready are three working columns of order cards; On the way and Completed (recent Delivered) are summaries beside them from 1,200 px (below the three columns, side by side, from 768 px; stacked on phones). An approved order moves from New straight to Preparing, where its action is Mark ready
- A summary is a box whose heading is one button (`data-board-summary-toggle`, `aria-expanded`, `aria-controls`) with the status name, its live count and a chevron; the count stays when it is closed. On the way starts open and Completed closed; the browser remembers the choice (`localStorage` `Wasla.liveScreen.boardSummaries`, overridable with `boardSummaryStorageKey`). Each order is one line (`.wasla-live-summary-row`, `data-live-layout="board-summary"`): platform, code and elapsed time in one button that opens the same detail modal as Details, and focus returns to that line when it closes. If a live update moved the order while its details were open (On the way to Completed, for example), focus returns to its new line when that line is on the page, and to the heading button of the closed summary that now holds it otherwise; the detail modal never leaves focus on a line that is not shown. An open summary with no orders says "No orders" (`Orders.LiveScreen.EmptyColumn`).
- Board cards grow with their content (no fixed height since 2026-12-16; the earlier 18rem card and its measured "+N" are gone). The reading order follows the approved card: the waiting time (a clock and the elapsed time in a chip) and the order code (one line, ellipsis, full text in the tooltip; the restaurant's own number with the platform's codes on a smaller line below it, or the platform's number alone for an order without one, [lifecycle.md](lifecycle.md#waslas-own-order-number-was-358)) on top with the platform at the end; the products, each with its quantity in its own column (a dark chip from 2), its name (16 px, two lines at most) and under the name the item's options joined by " · " and its note; an ingredient the customer removed has a line of its own with a minus, "- Soğan (çıkarıldı)", between them in the provider's order (`itemOptionLines`, WAS-352); then the order note (up to six lines); then the bottom row: the total (one line), Details (14 px text, 44 px tall) and the next action. Up to eight products are listed; a longer order lists seven and "+N" (`Orders.LiveScreen.BoardItemsHidden`), a count with no measuring. Without an order note a 1 px line separates the products from the bottom row (a note's box already does). New puts Approve (filling the line) before Reject under the total and Details; Preparing puts a compact Mark ready after Details on the same line, 44 px tall; Details and the action move to the next line together when a long total or translation needs it. The status badge is left out in the New, Preparing and Ready columns, where it only repeats the column heading. Every button and the lifecycle, confirmation and reject flows are the same as before. The customer, address and order time are not on the Board card (as before); List and the detail modal show them. The detail modal shows every product, option and note. List, Focus and the detail modal keep their own sizing
- A New order that is about to be cancelled because nobody accepted it is marked on Board, List and Focus and says how long is left: [Time left to accept a new order](#time-left-to-accept-a-new-order-was-367)
- Focus: a list of the orders and the selected order beside it; below 768 px the list or the order; the order is loaded lazily. See [Focus layout](#focus-layout)
- The working columns are at least 18rem wide and the summaries 15 to 18.5rem, so the Board fits a 1,440 px screen with cards of about 352 px (about 496 px at 1,920 px). From 768 px up to the Board's own width (three 18rem columns, about 940 px with the page padding; `max-width: 939.98px`) the Board is wider than the screen. The Board host then fills the screen below the header and scrolls both ways, so its horizontal scrollbar stays on screen instead of under the last card of the longest column (WAS-5). Phones keep the stacked columns and the page scroll; wider screens keep the page scroll
- Each Board column, List group and Focus queue group renders at most one page of orders; see [Large active-order sets](#large-active-order-sets-was-5)
- List: one line per order, like an airport's departures board. See [List layout](#list-layout-tabela)
- A pre-order carries the "Ön sipariş" marker with its requested time, and the date when that is not today ([lifecycle.md](lifecycle.md#pre-orders-requested-time-door-code-vat-discount-and-unavailable-items)): on the Board card's marker line, before "Gel Al"; as plain words in the Focus line, so its time is never cut; as the icon alone on Board summary lines, where the words and the time are read aloud and in the tooltip. The snapshot sends `isPreOrder`, `requestedTime` (`atUtc`, `kind`) and `customerDoorCode`. The marker's date follows the server's day, so it changes at midnight although the order did not. The List shows the time as the line's own time
- A newly arrived order's highlight adds an arrival badge (`Orders.StatusNewBadge`). A List line has none: its section says New, and a newly arrived order that is already Preparing has the highlight's colour. The Board hides the status badge in single-status columns instead, so each card says New once (WAS-129)
- Every order on the Board carries a stripe in its status colour on its leading edge (`wasla-live-screen.css`); in Focus one line runs down the whole group. It stands next to the existing status badge and the column or group header, which leads with its status icon (`images/live-screen/status-*.svg`, the Live Screen set from Figma, drawn as a mask in the column's status colour). A Board heading is paper with the status colour as a 3 px line on top (in dark mode a status-tinted band); Focus group headers are tinted in their status colour
- A Focus line shows one line of products: the first two and the same "+N" as the Board and List (`Orders.LiveScreen.BoardItemsHidden`, the count in Latin digits, no noun to inflect); the full text stays in the button's accessible name and `title`, and the selected order lists every item

### Snapshot coordinator (one poll)

`createRefreshCoordinator` in `orders-live-store.js`:

- Default interval: **10000 ms** (`waslaOrdersOptions.pollingIntervalMs` / `orders-core.js` default). While the live connection is up the interval is **30000 ms** when Web's internal listener is on, and stays **10000 ms** when it is off (WAS-103). Both are rendered by the server (`pollingIntervalMs`, `connectedPollingIntervalMs`, from `LiveScreenPolling`); `setPollingIntervalMs` switches between them ([Live invalidation](#live-invalidation-was-24))
- One in-flight fetch; mutations invalidate and refresh; errors use exponential backoff (cap 30s)
- A read is aborted after `liveDataTimeoutMs` (15 s). A timeout that fires more than 1 s after it was due waited behind a long task on the page, not for the network: the read gets its time back once instead of being discarded (WAS-5)
- **No order to show** (WAS-291): one empty state in every view. When the snapshot's `sync.state` is `NotConnected` it says that no platform is connected, with the link to Platform connections only for whom that page admits (`connectPlatformUrl`); in every other case, an unread status included, it says only that there are no orders to show.
- **First load fails** (WAS-129): until a snapshot has been accepted there is no earlier screen to keep, so a failed read replaces "Loading…" in the orders region with one recovery state (`[data-live-load-error]`, `role="alert"`, written only when its kind changes): "Orders could not be loaded" (`Orders.LiveScreen.LoadFailed`), that the screen keeps trying (`…LoadFailedDescription`) and a "Try again" button (`Orders.LiveScreen.DetailRetry`) that reads at once through the same coordinator. The backoff below keeps retrying meanwhile; the next accepted snapshot replaces the state like any empty state, and focus on Try again moves to the orders region. A signed-out first read (`session`) shows `Orders.LiveScreen.SessionExpired` with a "Reload page" link (`Orders.LiveScreen.ReloadPage`) to the same page instead, and reading stops as before. The header's "showing the last update" line (`Orders.LiveScreen.ConnectionStale`) is used only once something was shown, and the active and cancelled counts show `…` until the first accepted snapshot (like the automation indicators), so a failed first read never claims 0 active orders. Today's count is rendered by the server with the page
- First successful snapshot is the **notification baseline** (no sound/notify for pre-existing IDs), except after the page loaded itself again for a language change: then it goes on from the orders the page before had shown ([below](#following-a-language-change-was-405)).
- Later polls detect new order IDs, then notify **after** render acceptance (notify failure does not roll back the snapshot)

### Incremental DOM reuse

Cards/rows carry `data-live-signature` from `orderContentSignature` (status, display number, platform, the pre-order marker and time, customer fields with the address directions and the door code, note, total, timestamps, item product/qty/notes, and each item's options). Because the options are part of the signature, a provider change to an item's options alone also rebuilds the card. Matching signature → reuse node (time/elapsed updates only when needed). Mismatched layout or signature → replace/rebuild that node.

The Board's "+N" is a count of the products beyond the card's list (more than eight), so rendering reads no layout: no card is measured and no observer follows them. (Before 2026-12-16 the fixed-height card measured its preview; measuring every card with a class change between reads had made the browser lay out the page once per card, WAS-5.)

### Focus layout

Approved design: Figma "Odak görünümü" (page `2651:7`, section `3031:2008`), 2026-12-26 (WAS-360); made easier to read on 2027-01-01 (WAS-409, the owner's yes to the drawings). After seeing it run he had the panel's texts put back to their earlier sizes, a clear order of the texts in a product's lines, an order that grows with the screen, and the list made one step larger. Styles: the Focus section of `wasla-live-screen.css`; sizes are in px, because the root is 14 px on phones.

- **The list has no cards.** Each status group has a tinted heading (icon, name, count) and one 4 px line in its status colour down the whole group. A line shows the order number, the platform and the waiting time; below them the platform's codes (owner, 2026-12-28: what a courier or the platform asks for); then the products on one line, cut with an ellipsis so that they never push the waiting time out of the list; then a pre-order or a "Gel Al" with its time only when the order is one. On the way and Completed show no products. The selected line has the panel's surface and touches it: a warm paper in light mode (`--lf-panel`, `#F8F6F1`; white over most of the screen was tiring, owner, 2026-12-28), `--color-surface-elevated` in the night palette.
- **Every group opens and closes** from its heading (`data-board-summary-toggle`, owner, 2026-12-28); the count stays in a closed heading. Only Completed starts closed. The browser remembers the choice, for On the way and Completed together with the Board's boxes, but never that New was closed.
- **An empty group is its heading alone** (WAS-409), with its count and without a chevron, and a press on it does nothing. New keeps the room of one order (from 768 px on, with "Sipariş yok" in it), so the first order that arrives moves nothing. One thing still can: on a page nobody has pressed since it loaded the browser may refuse the first order's sound, and the warning about that opens above the orders in every view (see Audio and browser notifications). One line has to move the others at some moment; this way it is when the operator approves the only new order, not when one arrives.
- **The panel** (`_OrderFocusPanel.cshtml`): number, platform, status and waiting time; the order time, the platform's codes and "Siparişi aç"; the actions at the top end (print, reject, then the next step; the DOM order, and so the tab order, has the next step first); the order's steps; one soft area for the pickup code and the order note, left out when there is none of them; the products; right under the last one the fees, discount, VAT and total; and the customer, the payment and, for users who may print, the receipt, beside the products from 992 px on and at the bottom below that. An order without an address shows none. Trendyol Go's number to call and its code are never cut: where the column is narrower than the label and the number together, the line breaks between them. While a receipt waits or prints, the receipt line says so in the print button's words. The list and the panel fill the screen below the counters and **only the products scroll**, once they do not fit (below 28rem of height the page scrolls).
- **The products are what the kitchen reads** (WAS-409), and three sizes and three weights say what leads (owner, 2027-01-01): the product and how many (700); then what was asked for, so the product's note, a paid extra and, in red, a removed ingredient (600); then what belongs to the product anyway and the amounts (400, grey). The total is the strongest number. Options stand one below the other. "+", a heavier text and a price say one thing: ordered on top, and paid. An option without a price has no sign, because the platforms do not say whether it belongs to a menu or was chosen for free. The options keep the platform's order, in which a paid extra follows the part it was added to (seen in Yemeksepeti's orders). From five products on a product's options share a line, and nine products fit a 1920 × 1080 screen (with a two-line order note a few pixels scroll).
- **The time that counts** (WAS-409) stands beside the waiting time, after a thin line, and its label says whose time it is. Where the actions leave it no room it starts a line of its own, without the thin line:

  | Order | Label | Time |
  | --- | --- | --- |
  | Yemeksepeti's courier collects it | "Kurye alacak" | `CourierPickupAt`. Never seen filled: the nine deliveries captured until 2026-12-31 had none |
  | "Gel Al" | "Müşteri alacak" | `PickupAt` (Yemeksepeti; Trendyol GO states none) |
  | Any other delivery | "Müşteriye teslim", with "yol dahil" for the restaurant's own courier until it leaves | `ExpectedDeliveryAt` (Yemeksepeti; in those nine about 64 minutes after the order) |
  | Trendyol GO's courier | "Kurye gelecek, tahmini", "Kurye gelmek üzere" between the two times | The [estimate](#the-platform-couriers-expected-arrival-was-357), never seen filled |
  | The courier is near, there, waits or is not assigned | Those words alone, before any time | |

  Beside it: how long is left, in amber from 10 minutes on, and in red how long ago it was. A pre-order's label starts with "Ön sipariş", and one for another day shows its date instead of the time left. Without a stated time there is nothing: Wasla makes no time up, and the preparation time sent on accept (WAS-356) has nothing to do with it. It shows until the order is collected, "Müşteriye teslim" until it is delivered. `focusTimeOf` in `orders-live-store.js` decides, from the snapshot, and writes it with every snapshot like the waiting time. Texts: `Orders.FocusTime.*`.
- **An order opens by itself while none is open** (WAS-404, owner, 2026-12-31): the first one of the list, which is the newest new order, otherwise the newest of the next group. The same rule holds when Focus is opened, when orders arrive, several at once too, and after the open order has left the screen (cancelled, or two minutes after its delivery). A finished order never opens by itself, because it would take the place of the next one that arrives. An order that is open, chosen or opened by itself, is never replaced, whatever arrives. Opening sends nothing, takes no keyboard focus and marks the line in the list as a click does.
- **When it waits.** After the open order has left, or a dialog has closed, the panel stays empty for 3 seconds (`OPEN_PAUSE_MS`, as long as the pause after an action in `orders-actions.js`), so a press meant for what stood there finds nothing instead of another order's buttons. Every press in the empty view starts the 3 seconds again. Nothing opens while a dialog is open or an action is being sent.
- **Steps** are those of Order Detail (`OrderDetailTimeline`), with one arrival step instead of two (`LiveSteps`). Only the arrival, the approval, the delivery and a cancellation have a time; the other steps say who reports them, the platform or the restaurant ("Siz işaretlersiniz", WAS-319), and never show a made-up time. Finished steps are green, the current step's dot and its "Now" line are orange in both themes (owner, 2026-12-26), and the later steps are empty circles.
- **Widths.** From 1400 px (and more than 820 px of height) the list is 414 px; on smaller laptops 364 px with tighter spacing; below 992 px 318 px. **The order grows with the screen** (owner, 2027-01-01), so that it fills the panel: 1.05 times from 1440 px, 1.12 from 1600 px and 1.24 from 1800 px, each only with more than 820 px of height. It is one scale (`zoom` on `.wasla-focus-order`), so the steps between its texts stay; the list keeps its size. There the rows of a long order are closer, from five products on. Below 1440 px the texts have one size, and a phone has a few smaller ones. Below 1200 px the actions take a line of their own and the steps are dots with the current and the next step in words. Below 992 px the time that counts has a line of its own and the customer, the payment and the receipt are at the bottom.
- **Phone (below 768 px).** The list first. An opened order fills the screen: "Siparişlere dön" and "Siparişi aç" at the top, the actions fixed at the bottom, and the restaurant bar and the counters hidden until the list is back. Opening moves focus to "Siparişlere dön"; going back restores the list's scroll position and the focus on the order. No order opens by itself here, because it would cover the list. When the open order leaves the screen, the list comes back after the same 3 seconds, where it was. Parts of the panel that hold texts for screen readers only are positioned, or those texts make the page higher than the screen.
- The order note, the waiting time, the time that counts and the receipt's outcome are kept in step with the snapshot in the open panel (`orders-live-store.js`, `orders-print-status.js`). The receipt's time belongs to the receipt it was rendered with and goes when a newer one is shown.
- Arabic mirrors the layout; codes, phone numbers and amounts keep their own direction.
- Browser checks: `LiveScreenActionColourBrowserTests` (the action and step colours), `LiveScreenCourierStepsBrowserTests` (the steps after Ready in every view) and `LiveScreenFocusBrowserTests` (with the next order that opens by itself, and the phone; it also saves the screens of the approved frames when `WASLA_TEST_SCREENSHOTS` is set).

### List layout (Tabela)

Approved drawing: 2026-12-31 (owner; it replaced the List of cards, which became a tangle with several orders). One order is one line, and 15 orders fit on 1440 × 900. How the top bar and the first lines meet: the owner's choice of 2027-01-01. Rules and drawing: `orders-live-list.js`; styles: the List section of `wasla-live-screen.css`, where every size is a number of `--u`.

- **Sections.** New, Preparing, Ready and On the way, each with its name and count and only while it has an order. Finished orders leave the List. The refund chip stands in the bar in every view.
- **Under the bar** nothing is hard. The bar has no line under it, and what scrolls beneath it fades into the sheet. Then the counts row of the other views, the same elements with the same numbers, here small and grey on the sheet itself without icons, and a little room (`10 * --u`). Both stay when there is no new order. The end of the counts row is free. On a phone the counts wrap when a language needs it.
- **A line** reads: the waiting time, the restaurant's own number, the platform's logo, the first two products and "+N", a few words, and the one next step. Everything else (options, note, total, customer, the platform's codes, reject, print) is in the order's dialog, which a click on the line opens. An order without an own number shows the platform's, small. On the way a line has no products.
- **The waiting time is the column the eye runs down.** While the order is Preparing or Ready it is light under 10 minutes, semibold from 10, bold from 20, and white on a dark ground from 30 (`WAIT_MINUTES`). On the way it stays light: that wait is the courier's.
- **The order of the lines.** The longest wait on top. A line sorts by one fixed moment, since when it waits (`waitsSince`), so a refresh moves nothing; a line moves only when an order arrives, leaves, changes its status or is about to be cancelled. What a press does while lines move: [lifecycle.md](lifecycle.md#confirmations-was-119), "Orders that move".
- **A pre-order** that is accepted shows its requested time as its time, with the day over it when that is not today. It starts to wait 30 minutes before that time (`PRE_ORDER_MINUTES`): until then it stands last, then it goes up as time passes, and at its time it is on the dark ground. Whose time it is ("Müşteriye teslim 19:30", the words of [Focus](#focus-layout)) is in the tooltip and in what a screen reader says. A New pre-order counts from its arrival, as its deadline does, and names the time in its words.
- **About to be cancelled** (WAS-367): from the warning on the order goes to the top of New and says "4 dk kaldı" on red in the place of its waiting time; from two minutes on the whole line is a red bar. It stays 6 px inside its line, like the ring and the colour of an order that has just arrived, so it touches neither the edge of New nor the next line. See [Time left to accept a new order](#time-left-to-accept-a-new-order-was-367).
- **New is the one painted block**, a rounded card in the user's highlight colour (`--lv-new-band`): the default amber is `#F9DC91`, at night the New colour at 38 %. Another colour is mixed in only as strongly as the band's words (4.5:1) and, in light mode, the green Approve button (3:1) allow (`orders-new-order-tones.js`); at night the button has a light edge. An order that has just arrived has the band's colour and the user's effect for the highlight's time, also when it was approved automatically and stands under Preparing. On the red line, at night and on a colour of the user's own, Yemeksepeti's red logo has a small light ground.
- **The words** (`marksOf`). "Not" (an order note or a product's note) and a left-out ingredient ("− Soğan", "+1" for more) always stand there. Of everything else only the most urgent one does, and "+N" counts the rest, which is in the tooltip and the dialog. By urgency: a product removal that failed or that the platform was not told of; a receipt that failed or is stuck; a courier who waits or has arrived; a removal that is under way or done; a courier who is near or not assigned; a waiting receipt; "Gel Al", with the hour the customer comes when the platform stated it and the line's own time is not that hour already ("Gel Al 19:30"); "Ön sipariş". A courier's estimate is not among them: it would change on many lines every minute.
- **The step.** One button per line, Approve green, the others outlined; as high as the line, so a finger cannot miss it. An order with nothing to do has none. An unknown automatic approval says "Kabul doğrulanamadı" in its place.
- **Keyboard and screen readers.** The order's number is the line's button and is named with the whole line as one sentence; the visible parts are not read a second time. Tab goes from it to the step.
- **Sizes.** From 1800 × 1000 px everything is 1.2 times larger, for a screen on the wall. Lines are 48 px high, 63 px in New; up to 820 px of height 44 px and 54 px, so 1366 × 768 shows 14 orders. Below 1024 px a section's name stands over its lines; below 768 px a line folds and keeps its button at the end, and words that do not fit beside the logo take a row of their own.
- **Toasts.** The first lines' buttons are where the other views have their toasts. Here the app's own toasts stand at the bottom centre, the warning toast at the top centre and only for an order that is not wholly on the screen, and a refund request is always the chip in the bar.
- Checks: `live-screen-list.test.js`, `live-screen-coordinator.test.js`, `LiveScreenListBrowserTests` (it saves its screens when `WASLA_TEST_SCREENSHOTS` is set), `LiveScreenPressGuardBrowserTests` and the List's test in `LiveScreenAcceptDeadlineBrowserTests`.

### Large active-order sets (WAS-5)

Unresolved orders never leave the Live Screen by date, so an outage, a test run or a provider problem can leave thousands of active orders. On 14 October 2026 a development tenant had 5,754 (about 5 MB of snapshot) and the page stayed on Loading for minutes.

- Each Board column, List group and Focus queue group renders at most **100** orders (`GROUP_PAGE_SIZE`; `waslaOrdersOptions.liveGroupPageSize` overrides it), the newest ones by order time, the same in every view (the List then shows them with the longest wait on top). Below the column, a line says how many it shows (`Orders.LiveScreen.GroupShowing`, "Showing {0} of {1}") and a button renders the next page (`Orders.LiveScreen.GroupShowMore`). The button is described by that line, keeps focus while there is more, and then moves focus to the first order it revealed. No request is made.
- Nothing is filtered: the snapshot, the header counts and the column counts still hold every active order, and every order is reachable. Revealed pages are kept for the page view, across polls and view switches. A restaurant-sized column (100 or fewer) looks as before, without the control.
- New orders are the newest, so they are on the first page; the sound, notification and highlight rules are unchanged. An order pushed off the first page by newer ones waits behind "Show more", except while its time to be accepted runs out.

Measured in headless Edge on a developer machine with a deterministic copy of that set (5,756 snapshot orders, 3.2 MB; `LargeActiveOrderSeed`, `LiveScreenLargeSnapshotBrowserTests`): before, the first Board frame came 216 s after the response and an unchanged refresh took 154 s; rendering all cards with the overflow fix alone still froze the page for about 40 s after the first frame (`content-visibility: auto` on thousands of cards) or, without `content-visibility`, made every frame take 0.4 to 0.8 s. With paging, the first frame comes about 0.1 s after the response (about 1.4 s after navigation), the page has about 4,300 elements instead of 225,000, an unchanged refresh renders in about 5 ms, and each further page takes 15 to 30 ms up to 1,000 cards. JSON parsing (10 to 30 ms) and the transfer were never the bottleneck. These figures describe one machine and are not a capacity claim.

### Lazy order details

- Board/List: detail modal (`orders-live-detail-modal.js`) loads `/orders/{id}/detail-panel` on demand — **not** one details DOM per card
- Focus: same helper into the focus detail container with cancellation/retry; it asks for `?view=focus` (`detailUrl` in `orders-live-detail-modal.js`). When the open order changes it is read again, and its products stay where the operator scrolled them
- Every link to the order's own page opens a new tab (`target="_blank"`, `rel="noopener noreferrer"`), so the Live Screen stays open; the page is described in [../frontend/design-system.md](../frontend/design-system.md#order-detail-side-window-and-order-path)
- Document-level click delegation (cards are replaced on poll)
- The receipt print action inside an open modal or Focus panel follows the server's print status live (Pending, Printing, the outcome) for users who may print manually, and reads it every 10 seconds only while the live connection is down. Closed details are never polled ([../architecture/realtime.md](../architecture/realtime.md))

### Detail modal layout

The dialog shows the sheet of the Orders list's side window, one content for both, in the approved Figma frame `3091:6871` (page `2651:7`, 2026-12-27). Markup: `_OrderDetailSheet.cshtml` inside the shell in `LiveDisplay.cshtml` (`.wasla-od-dialog`); styles: `wasla-order-details.css`; scripts: `orders-live-detail-modal.js` (opening, closing, loading) and `orders-detail-sheet.js` (the history and the user's place, shared with `orders-window.js`). What the sheet holds is described in [../frontend/design-system.md](../frontend/design-system.md#order-detail-side-window-and-order-path).

- From 768 px: centred, 680 px wide, as high as its order and never closer than 28 px to the screen's edges. Only the middle scrolls; the order's head and the buttons stay. Below 768 px it fills the screen, with "Sipariş Detayı" and Close on the first line.
- Only the dialog has (`OrderDetailSheetPlace.Dialog`): "Siparişi aç" beside the codes, which opens the order's page in a new tab; the unit price of a line with a quantity above one, before the amount and on a phone under it, unless a paid extra counts once for the line and the two would not agree; and, for an order without a platform time, "Sipariş tarihi bilinmiyor" (`Orders.Details.OrderTimeUnknown`) after the time Wasla received it under its own label.
- The focus starts on the order's number and returns to what opened the dialog. The receipt history takes the order's place, and Escape steps back from it, to where the order was scrolled, before it closes the dialog. The second press of the double click that opened the dialog does nothing in it.
- A refresh replaces what is on screen without a loading line and keeps the scroll, the focus and an open history. When a refresh fails the order stays and a message says so.
- Totals: only the authoritative values from the order (`OrderTotalRows`). There is no subtotal row, because the model has no authoritative subtotal.
- The Live Screen does not load `wasla-foundation.css`, so `.wasla-od-dialog` defines the tenant tokens its sheet is drawn with, for both themes.
- The Focus view has its own panel (`_OrderFocusPanel.cshtml`, [Focus layout](#focus-layout)).
- Browser checks: `OrderDetailModalBrowserTests`.

### Lifecycle actions on Live Screen

Same `orders-actions.js` POST + antiforgery path as Orders. A press never reaches another order than the one it was aimed at, although orders move ([lifecycle.md](lifecycle.md#confirmations-was-119), "Orders that move"). A New order whose automatic acceptance has an unknown result (`autoApproveUnconfirmed` in the snapshot, WAS-178) shows a note to check the order on the platform's panel instead of Approve and Reject, on the card, in the detail and in the Orders table (`_OrderLifecycleActions.cshtml`, `fillActions` in `orders-live-store.js`); the server refuses both for it ([lifecycle.md](lifecycle.md#operator-transitions-orderactionservice)). On Live Screen, `liveStore.beginMutation` pauses/invalidates polling until the action completes, then refreshes. Event `wasla:order-action-completed` refreshes open detail UIs. Confirmations and the employee's preference are described in [lifecycle.md](lifecycle.md#confirmations-was-119). The preference is the “Sipariş işlemleri” group of the settings menu, shown to roles with `CanManageOrders`; it saves as it is toggled and shows only stored values.

**The steps after Ready (WAS-320, WAS-319).** The server decides them for each order (`OrderDeliveryPolicy`) and sends the answer in the snapshot; the page only shows it, and a card draws its action again when the answer changes.

| Snapshot field | Order | Action |
| --- | --- | --- |
| `restaurantCompletesPickup` | Ready pickup | "Picked up by customer" |
| `restaurantReportsCourierSteps` | Ready, the restaurant's own courier | "Courier left" ("Yola çıktı") |
| `restaurantCompletesDelivery` | On the way: the restaurant's own courier, or any Yemeksepeti delivery | "Mark delivered" ("Teslim edildi") |
| `deliveryIsKnownOnlyToWasla` | The same action when the platform takes no delivered report | Its question says that nothing is sent (`data-order-variant`, [lifecycle.md](lifecycle.md#operator-transitions-orderactionservice)) |

List lines and the Focus panel show both steps. The Board shows "Courier left" on the Ready card; an order on the way is one line there, so "Mark delivered" is in the detail modal that line opens. All of them have the colours of Mark ready: black in light mode, the night orange in dark mode (owner, 2026-12-26); in the List they are outlined.

### Customer note and money

- Order note rendered distinctly from item notes (board / list / focus helpers)
- A product's note stands in a small box of its own under the options (the order note's accent bar and ground, semibold) on the board and in Focus, so it does not read as one more option (owner, 2026-12-31). On the board it shows at most four lines; Focus and the details show it whole. A List line says only "Not"
- Visible amounts use the shared Live Screen formatter in `orders-live-store.js` (`formatAmount` / `liveMoneyFormat`). Business currency is TRY. The formatter uses `style: "currency"`, `currency: "TRY"`, and `currencyDisplay: "narrowSymbol"`, so the visible symbol is `₺`. Do not render the literal code `TRY` on those amounts, and do not concatenate a `₺` string onto the number. UI culture (`displayCulture`, default `tr-TR`) controls separators and symbol placement only; the digits are Latin in every language ([architecture.md](../frontend/architecture.md)). The code is `OrderCurrency.Code`, which the server-rendered Dashboard and Orders pages also use (`OrderUiHelper.FormatMoney`); a unit test keeps the two the same.
- Line items, on the board, list and focus cards and in the detail, come in the provider's order (`OrderItems.Sequence`), the same order as order details and receipts; see [../frontend/design-system.md](../frontend/design-system.md#tables-and-sorting).

### Audio and browser notifications (Live Screen ownership)

Runtime lives in the Live Screen browser context:

- Scripts: `orders-audio.js`, settings load via `orders-notification-settings.js` on Live Display init
- The page starts its snapshot coordinator only after that load (the live connection's connect read can start it earlier), so the whole load, the response body included, has a deadline: 15 s, the same as a snapshot read (`liveDataTimeoutMs`; `waslaOrdersOptions.notificationSettingsTimeoutMs` overrides it). After it the request is aborted and the page goes on exactly as after a failed load: no settings, so no new-order sound and no browser notification (highlights use their defaults), with the localized `Orders.NotificationSettingsLoadTimedOut` toast. Nothing is saved and no permission is asked. A late answer is never applied, and only the latest load applies its result: a newer load (the settings modal, a save) cancels the one in flight, whose request is aborted, deadline cleared and wait ended at once, so a slow older load can neither overwrite newer settings nor hold the Live Screen's start. An expired session is still a failed load (WAS-129)
The saved sound preference and the runtime browser audio state are different.

Saved preference: `NewOrderSoundEnabled` (and related fields) from `/notification-settings/current`.

Runtime state in `orders-audio.js`: `unknown`, `allowed`, or `blocked`. Page load starts at `unknown`.

| Saved preference | Runtime state | What the operator sees |
| --- | --- | --- |
| Disabled | any | Sound is off. No browser-audio warning. |
| Enabled | `unknown` | Sound preference is active. No browser-audio warning. |
| Enabled | `allowed` | Sound is active. No browser-audio warning. |
| Enabled | `blocked` | The browser-audio warning may be shown. |

`blocked` is set only when `audio.play()` rejects with `NotAllowedError`. First load, no prior gesture, `AbortError`, and any other play failure are not `blocked`.

`sessionUnlocked` is an in-memory flag set when a play in this tab succeeds. It is not the permission state. Do not treat `sessionUnlocked === false` as blocked audio.

Stop Sound: `#ordersLiveDisplayStopSound`. Browser Notification API runs only if settings allow it and permission is `granted`. The header is one bar that stays at the top while the page scrolls: the restaurant's logo (the uploaded one, or the storefront icon, `restaurant-logo.js`) beside its name (cut with an ellipsis when long) and sync state, the date and update times under it, then the F11 hint (only the key below 1,280 px, the words kept for screen readers and as the tooltip; hidden on phones), the view switch, the settings gear and the Wasla logo at the far end. Today's, active and cancelled order counts follow on one row without a box, each as icon, count and label (the icons are `images/live-screen/metric-*.svg`), with a short divider between them; it is read-only and has no selected state. The counts use the page culture's grouping with Latin digits (1.250 in Turkish, 1,250 in Arabic, the same formatter as the paging counts); a 0 turns its metric quiet grey, and a cancelled count above 0 has a muted rose icon. Labels never wrap; below 768 px the row wraps between metrics and drops the dividers. The settings gear (named by its `aria-label` and tooltip, the switch's height) opens the menu under it, aligned to its end. The menu shows read-only status in two labelled groups (`role="group"`): Automation (sync, auto-approve, receipt) and Notifications (sound). Each value is a pill in the active or off state. Each group heading shares its row with a compact “Settings” action whose accessible name is “Settings” plus the heading: on Automation a link to `/settings/orders` (Owners and Managers only), on Notifications the notification settings entry below. There is no separate block at the bottom of the menu (GitHub #72). Its last entry is “Close display” (`#ordersLiveDisplayClose`), the way back to the app for Kitchen and Cashier, who land on the Live Screen after sign-in. It is a Bootstrap dropdown, so Escape closes it and returns focus to the settings gear. The notification modal is not on the Orders header.

**Notification settings (WAS-13):** the Notifications heading's “Settings” action (`#ordersLiveDisplayNotificationSettings`, `data-notification-settings-open`) opens the shared notification settings modal (`_NotificationSettingsModalShell`, `GET`/`POST /notification-settings`, `orders-notification-settings.js`), the same one Order Settings uses. It is shown to every Live Screen user, because the preferences are per user and the endpoints need only a signed-in tenant user; the Automation heading's order-settings link still needs `CanManageOrderSettings`. `O.notificationSettings.show(trigger)` is the one way a page opens it: it ignores a second click while the modal loads, leaves it closed when the load fails, and returns focus to the settings gear when the modal closes. Saving reloads `/notification-settings/current`, so the menu's sound value follows at once.

**New cards and the arrival effect (Board, 2026-12-16):** every New card on the Board carries a soft tint of the user's highlight colour until it is approved or rejected, whether it arrived while the page was open or was already waiting at the first snapshot. The default (no colour chosen, and the "yellow" preset) is the B2 amber: `#FBF0D3` with a `#E3CB92` edge in light, and in dark the night palette's New colour (`--wasla-status-new`) mixed into the card surface. Another preset or a saved custom colour is used as saved: `orders-new-order-tones.js` mixes it into each theme's card surface only as strongly as the card's text allows (4.5:1 for the dimmest text, a 3:1 ring), and `orders-live-store.js` sets the tones on the orders host when the settings load or are saved (`wasla:notification-settings-applied`). An order that is really new (not in the silent first snapshot, not a repeated read, a reconnect read or a duplicate live event, see [Snapshot coordinator](#snapshot-coordinator-one-poll)) plays the chosen effect in the strong tone of the colour for the highlight's duration, with a ring of the colour, then keeps the soft tint. Under `prefers-reduced-motion` the card shows the strong tone and the ring without moving. The tint is a layer under the card's content and the ring is its outline, because the dark theme forces the card's own background and shadow. The notification settings modal previews the same thing with the same tones and keyframes: a card as it arrives, playing the chosen effect, and a card waiting for approval; the colour choices show each colour's arrival tone, the default "yellow" as the B2 amber. In the List the New orders stand on a card of the colour ([List layout](#list-layout-tabela)). Focus keeps its existing highlight, so the preview shows the Board; in both the ring is drawn inside the line, which has no space around it. The sound and the browser notification are unchanged.

Sound, highlight and browser notifications stay independent. Browser permission is asked only when the user turns the browser-notification switch on (`Notification.requestPermission()` while the permission is `default`); opening the modal, testing a sound and saving never ask, and saving never changes the sound or highlight values the user did not touch. The modal states the browser's current permission (`#browserNotificationPermissionHelp`: optional, allowed, blocked, or not supported) without asking.

**Automation indicators (effective state):** for every Live Screen user (`CanViewLiveScreen`: Owner, Manager, Kitchen, Cashier, Viewer), each `/orders/live-data` snapshot carries `automation: { autoApprove, autoReceipt }`, each `Active` or `Off`, computed on the server from the resolved tenant's settings row (`ITenantOperationalModeService`). It is read-only operational status; the settings themselves stay behind `TenantManagerOrOwner`, and only those users see the Automation heading's order-settings link. The indicators show `…` until the first snapshot arrives. Order intake has no indicator: it is not a setting, and a connected platform always delivers its orders (WAS-343). `orders-automation-status.js` only displays the section from `wasla:live-rendered`; it sends no request and infers nothing from the page. Each poll refreshes it. The section never takes part in new-order detection, so the change plays no sound, shows no notification and highlights nothing. If the status cannot be read, the snapshot is returned without it and the indicators keep their last state. A switch saved on the order settings or receipt settings page is announced live (`AutomationSettingsChanged`, WAS-403): every connected Live Screen of the restaurant, in another tab or on another computer, reads the snapshot at once and normally shows the new state within a second. The notice carries no setting and no value. A screen without the connection shows it at its next poll (10 seconds) or when it reconnects.

### Time left to accept a new order (WAS-367)

Yemeksepeti cancels an order nobody accepts within 10 minutes (`NO_RESPONSE`, [../integrations/yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md#flow)). An order of the restaurant's own channel has the same ten minutes, and there the Worker cancels it ([lifecycle.md](./lifecycle.md#orders-without-a-provider-was-411), WAS-417). The Live Screen warns before that happens (owner's decision of 2026-12-27):

| Time left | Order age | What happens |
| --- | --- | --- |
| 4 minutes (`WarnBefore`) | 6 minutes | The order is marked and says how long is left, in whole minutes rounded up: "4 dk içinde onaylanmazsa iptal olur", then 3, 2 and 1. The [toast](#the-toast-was-367) opens and the bell rings for the order a first time |
| 2 minutes (`RingBefore`) | 8 minutes | The bell rings a second time. The marks are filled, and the toast blinks more strongly |
| None | 10 minutes | The marks give way to "Süre doldu, iptal edilmiş olabilir". Never a negative number, and no claim that the order is cancelled: the order leaves the screen when Yemeksepeti's cancellation reaches Wasla, or with the Worker's next pass for an own-channel order |

**One place for the values.** `OrderAcceptDeadline` (`src/Wasla.Application/Orders/`) holds the limit of each platform and the two moments, and decides which order has a deadline. The snapshot carries the three times per order; the scripts know no platform and no number of minutes.

- Only an order in status New on a platform with a known limit: Yemeksepeti and the restaurant's own channel. Trendyol GO states no such limit, and an order left unaccepted on its stage environment was still open after 33 minutes ([../integrations/trendyol-go-meal-webhook-stage-pilot.md](../integrations/trendyol-go-meal-webhook-stage-pilot.md)).
- An order whose automatic acceptance has an unknown result has none (WAS-178): it may be accepted already, and Wasla offers no answer for it. An order that is approved automatically leaves New long before.
- **From when the time runs.** Yemeksepeti has not said from which moment it counts, so the time runs from the order time, the earlier moment; without one, from when Wasla received the order. A pre-order's time always runs from its arrival: it may have been placed long before Yemeksepeti sends it. Whether the 10 minutes apply to a pre-order at all is not known.

**The clock.** `orders-accept-deadline.js` measures the times against the snapshot's `serverTimeUtc` on the page's running time (`performance.now()`), so the browser's time of day never decides. It wakes up when something on the screen changes, not every second and not with the next poll. A slower answer never moves an order's deadline back.

**What it looks like.** `data-accept-phase` on the card, the row, the Focus line and the Focus panel is `waiting`, `warning`, `urgent` or `over` (`wasla-live-screen.css`). Words and a warning sign always stand beside the colour, and nothing moves. These marks do not blink; only the toast does.

- Board: a strip across the card where the line between the products and the total is, and the waiting time's chip.
- List: in the place of the waiting time, and from the second bell on the whole line; the order goes to the top of New. The minutes stand there only from the warning on.
- Focus: the line's time says "4 dk kaldı" in place of the waiting time; the panel has the whole sentence beside the codes.
- On the Board and in Focus the sentence has its place from the start and only becomes visible, so no card, button or line moves when it appears.
- A hidden status region (`#ordersLiveAcceptDeadline`) reads the warning out once per order. The minutes that count down are not read out.
- The order dialog does not show it.

**The bells** are the new-order sound with the employee's own settings, through the same call. With the sound off nothing rings, and a sound the browser blocks shows the same warning as for a new order. There is no browser notification: its text says that a new order came.

- Before it rings the page reads the snapshot again, so an order approved, rejected or cancelled a moment ago does not ring. While an action is being sent the bell waits for its result. Without an answer within 3 seconds, or after a failed read, it rings on what the page knows.
- Orders due within 5 seconds of each other ring once. A new order in the same read rings once for both.
- A bell whose moment was over when the page first saw the order does not ring: an order that has just arrived makes its new-order sound, and one that was there when the page opened is silent, like every order of the first snapshot.
- `sessionStorage` (`Wasla.liveScreen.acceptBells`) keeps how many of an order's two bells have rung in this tab until its time is over. A reload neither rings again nor loses a bell that came due while the page was loading. Another tab rings for itself, as with new orders.

While the trainee's screen is isolated, the real orders are not on it and their ids carry no deadline, so that screen neither warns nor rings for them; it still makes the new-order sound and shows how many wait. Everyone else's screen warns as usual.

#### The toast (WAS-367)

The newest orders come first, so the warned order often stands below the fold. A toast at the top right names it (owner, 2026-12-27; it replaced a reminder in the top bar): the number, the platform, the time left counting down, "Siparişe git" and a close button. Markup in `LiveDisplay.cshtml` (`#ordersLiveAcceptToast`), behaviour in `orders-accept-toast.js`, look in `wasla-live-screen.css` with the icon of the shared toast (`WaslaToast.icon`).

- **One toast.** It names the order with the least time left and says how many more there are ("+1"). Once that one is answered it goes on to the next. On the Board and in Focus the order itself never moves up: a card must not slide away under a finger. In the List it does, once (owner, 2026-12-31), and a press on its way is held back ([List layout](#list-layout-tabela)).
- **It stays** until the order is answered, cancelled or out of time. Closed at 4 minutes, it comes back at 2 minutes, or when another order's warning starts; closed at 2 minutes, it stays closed for that order. A reload shows it again, without a sound.
- **In the List** it shows only an order that is not wholly on the screen, because the order itself is on top and red. Scrolling hides it or brings it back; closed, it stays closed as above.
- **"Siparişe git"** leads to the order without pressing or opening anything. On the Board and in the List the card scrolls clear of the bar and the toast when it is not wholly on the screen; an order higher than the screen shows its end, where Approve is. Focus selects the order, and a phone opens it. The card itself takes the keyboard focus, not Approve, so a key held down on the button approves nothing. A ring marks the order for 2.4 seconds.
- **It blinks** (the owner's decision, for this toast only) by its background and border tone, once in 2 seconds, and once in 1.5 seconds with a stronger contrast and a ring from 2 minutes on. It never vanishes, and its words keep at least 4.5:1 through the whole cycle. Under reduced motion it does not blink and stands filled.
- **Place.** Under the bar (`--lv-bar-height`) at the end of the line, in Arabic at the top left; a phone gives it the full width, and in Focus with an order open it stands under "Siparişlere dön". It is 56 px high on wide screens, so it ends above the actions of Focus. In the List it stands in the middle, over the products. It moves nothing on the page.
- **What lies over it:** the bar's settings menu and every dialog. The page's other toasts stand under it (`--wasla-toast-top`, `wasla-toast.css`); in Arabic they keep their own corner.
- **While a sound plays,** "Sesi durdur" takes no room of its own in the bar: it lies over the F11 hint, and below 1,280 px over the Wasla logo as its icon. Before, on a phone and at some tablet widths it made the bar higher and pushed the orders down for as long as the sound played.
- It is no live region: the warning is read out once per order, and neither the countdown nor the blinking is.

Checks: `OrderAcceptDeadlineTests`, `LiveScreenSnapshotTests`, `live-screen-accept-deadline.test.js` and `live-screen-coordinator.test.js` with a moved clock, and `LiveScreenAcceptDeadlineBrowserTests` in a real browser.

### Refund requests (WAS-379)

A request that waits for the restaurant's answer is a quiet toast in the place of the one above, which always goes first, or a chip in the bar; in the List always the chip. See [refund-requests.md](refund-requests.md#screens). The page's other toasts stand under it (`--wasla-toast-below`).

### Products taken out of an order (WAS-375)

The snapshot's orders carry `itemChange` (`kind`, `atUtc`, `asked[]`) and `removedItems[]`, both null for an order without any ([the rules](lifecycle.md#taking-a-sold-out-product-out-of-an-order-was-375)).

- **Board.** "Sipariş değişti" with its time, "Trendyol Go'nun cevabı bekleniyor", "… kabul etti", "… kabul etmedi", "Kontrol ediliyor", "Ürün çıkarılamadı", "…'dan cevap gelmedi", "Sipariş değişti" without the new amounts (`ChangedWithoutAmounts`, Yemeksepeti) or "Trendyol Go'ya bildirilemedi" (the order's own notice says that it may be cancelled and that the kitchen goes on): a line from edge to edge under the card's head. A product that is gone stands struck through at its old place, and one with fewer units says how many are gone; both count towards the products a card shows. `orders-item-change.js` draws them, called by `orders-live-store.js`. They are part of the card's content signature. A List line has the short words ([List layout](#list-layout-tabela)) and names only the products that are left.
- **An open order dialog** is read again when the snapshot says something else about the order's products than the dialog does (`data-item-change`, `data-item-change-at`), once for each state.
- **A total that is not known** (`totalIsUnknown`, [when](lifecycle.md#on-yemeksepeti)): the card, the order's dialog and the Focus view say "Belli değil" instead of an amount, and the confirmation dialogs name the order without one.
- **No action on a card.** The button is in the order's dialog and in the Focus panel. The order's dialog closes for the removal dialog (Bootstrap does not stack modals) and opens again afterwards with the result (`orders-item-removal.js`).

### The platform courier's expected arrival (WAS-357)

An order that the platform's courier collects says when that courier is expected or that it is there, while it is Preparing or Ready ([the rule and what is stored](lifecycle.md#the-platform-couriers-expected-arrival-was-357)). Approved by the owner on 2026-12-27.

| Now | Line | List |
| --- | --- | --- |
| Before the earliest time | "Kurye yaklaşık 8 dk sonra", at the end "19:24-19:29" | Nothing |
| Between the two times | "Kurye gelmek üzere", the same times | Nothing |
| No courier assigned (`FAILED`) | "Kurye henüz atanmadı", in the amber of New | The same |
| The courier is near (Trendyol GO, WAS-376) | "Kurye yaklaştı", without a time | The same |
| The courier has arrived, or waits (Yemeksepeti, WAS-376) | "Kurye geldi", or "Kurye restoranda bekliyor" in the amber of New | The same; in English "Courier here, waiting", which fits the column |
| The latest time has passed, no estimate, another kind of order | Nothing, and no room kept for it | Nothing |

- **Where.** On the Board one line from edge to edge under the card's head; in the List among the line's words, without an estimate; in the order's sheet (this dialog, the side window, the phone) between the steps and the rest; on the order's page above its contents. The Focus panel says it beside the waiting time instead, as [the time that counts](#focus-layout). Board summary lines and the lines of the Focus list do not have it. Texts: `Orders.CourierArrival.*`; styles: `.wasla-courier-arrival` in `wasla-theme.css`.
- **The clock.** `orders-courier-arrival.js` measures the times against the snapshot's `serverTimeUtc` on the page's running time, as the warning above does. The minutes run to the earliest time and are rounded up. It wakes up when a text changes and makes no request. Where the server rendered the line (`_OrderCourierArrival.cshtml`), it goes on from the milliseconds in the markup.
- **A new estimate** changes the line in the card, the open panel and the open dialog with the next snapshot. It is no part of `orderContentSignature`: no card is rebuilt, no panel is read again, and nothing sounds, blinks or is announced. The side window and the order's page show it when they are read again.

### Platform connection status (header)

The badge next to the restaurant name says whether platform orders actually reach Wasla. An open page, a working poll or a successful request is never evidence: every value is read on the server on each `/orders/live-data` poll for every Live Screen user (`CanViewLiveScreen`). A platform Wasla fetches orders from (Trendyol GO) is judged by its connection record; Yemeksepeti, which pushes its orders, by whether they can arrive (WAS-344, [below](#yemeksepeti-in-the-badge-was-344)). Before WAS-12 the badge was static markup that always said "Live".

The snapshot carries `sync: { state, lastOrderUtc, lastSuccessfulSyncUtc, platforms: [{ platform, state }] }`, computed by `LiveScreenSyncRules` (Application) from `IPlatformConnectionService.GetListAsync` for the resolved tenant and, only when it has a Yemeksepeti connection, `IYemeksepetiOrderIntakeReader`. It does not depend on the settings row: when the automation status cannot be read, the badge is still computed. Only states and the two times travel: no store id, Remote ID, credential, failure count, attempt or check time, or error text.

| State | When | Badge |
| --- | --- | --- |
| `NotConnected` | The tenant has no platform connection | `Orders.LiveDisplay.SyncStatus.NotConnected`, muted, plug icon |
| `SettingUp` | Yemeksepeti has not mapped the restaurant yet, and no other platform is connected | `Orders.LiveDisplay.SyncStatus.SettingUp` ("Yemeksepeti: kurulum sürüyor"), muted, clock icon |
| `Live` | Every Trendyol GO connection has a successful sync within its stale threshold and did not fail its last attempt; Yemeksepeti's orders can arrive, or its setup is under way beside a live Trendyol GO | `Orders.LiveDisplay.LiveStatus`, the existing green look with the dot; with a Yemeksepeti connection `Orders.LiveDisplay.LiveStatusWithLastOrder` ("Canlı, son sipariş 14:32") |
| `Issue` | A connection is inactive; a Trendyol GO connection failed its last attempt, is paused by the circuit breaker, never completed a sync, or has no successful sync within its threshold; Yemeksepeti's setup has a problem; or nothing shows that its orders arrive | `Orders.LiveDisplay.SyncStatus.IssueWithPlatforms` naming the affected platforms (or `…SyncStatus.Issue`), warning look, triangle icon |

Per Trendyol GO connection, the classification is `ProviderConnectionHealthRules.Classify` (the same rule as the Central Admin view) with the Live Screen's own threshold:

- **Evidence of success** is `PlatformConnection.LastSuccessfulSync`, the Worker's checkpoint. It moves only after a fetch window was fetched and stored completely (see [synchronization.md](synchronization.md#checkpoint-and-outage-recovery)). `LastSyncAttempt` is not evidence, and neither is the absence of a recorded failure: a connection with attempts but no successful sync, or whose syncs stopped completing (for example because the Worker is not running), is an issue. While history is still being recovered after an outage, the checkpoint is behind, so the connection is an issue until recovery catches up.
- **Stale threshold** (`LiveScreenSyncRules.StaleAfter`): three expected syncs, each the connection's own `SyncIntervalSeconds` plus one Worker cycle (`OrderSyncSchedule.WorkerCycleSeconds`, 15 s), because a due connection waits for the next cycle. With the default 30-second interval that is 135 seconds. The Central Admin view keeps its longer presentation threshold (10 minutes, `ProviderConnectionHealthRules.StaleAfter`).
- **Several platforms:** one unhealthy connection makes the whole badge an issue and is named; healthy platforms never hide it. No restaurant switch stops order intake (WAS-343), so an inactive connection (internal state only) is not "off" but an issue, named like any other.
- **Last successful sync** (meta line, `Orders.LiveDisplay.LastSync`): the oldest last successful sync of the active connections Wasla fetches orders from, so everything up to that time came in from each of them. Hidden while such a connection has never synced, and for a tenant with Yemeksepeti only: Wasla fetches nothing for it. Shown as a time on the server's current day in the page's time zone, otherwise with the date.

#### Yemeksepeti in the badge (WAS-344)

Yemeksepeti sends its orders to Wasla, and the Worker's pass over its connection fetches nothing and always succeeds. Until WAS-344 the badge read that pass, so it said "Live" while no order could arrive. The rule the owner approved on 2026-12-26 (`YemeksepetiOrderIntakeRules`):

| Situation | Badge |
| --- | --- |
| The setup is under way (`Requested`, `SentToProvider`) | "Yemeksepeti: kurulum sürüyor", or Live beside a live Trendyol GO |
| The setup has a problem (`Problem`) | Issue |
| Everything works | Live, with the time of the last order |
| No order for hours | Live, with the time of the last order. A quiet hour is not a problem |
| Wasla's own webhook address does not answer | Issue, for every tenant with Yemeksepeti |
| An order that arrived for this restaurant was not taken | Issue, for this tenant only, until the next order is taken |

**The setup comes first** (WAS-398). Yemeksepeti sends orders only after it mapped the restaurant, so until then the badge does not say live, and it does not warn either: that is the normal state of the first days. The setup's status is read with the rule of Platform connections (`PlatformConnectionListRules.YemeksepetiSetupState`), so the two never contradict each other. An order that came all the same and was not taken is an issue at any stage. `AwaitingFirstOrder`, `Connected` and a connection without a setup go by the evidence below.

The connection is live only while all of these hold:

- it is active;
- Wasla's check of its public webhook address answered within the last 3 minutes, and the last 2 checks did not both fail. One lost check changes nothing. Without a recent result (Web has just started, or the checks stopped) the badge does not claim live. The check is described in [yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md#whether-orders-arrive-was-344);
- the tenant's setup in CentralDb and the connection name the same Remote ID. Otherwise the receiver refuses every order;
- no order for the restaurant has failed since the last one Wasla took (`YemeksepetiRestaurantLinks.LastOrderFailureAtUtc`).

A stopped Worker does not change it, because Yemeksepeti's orders arrive without the Worker.

**Last order time** (`lastOrderUtc`): the `OrderedAt` of the tenant's latest order from any platform (owner, 2026-12-26), so it always matches the orders on the screen. It is sent only while the state is `Live` and the tenant has a Yemeksepeti connection. A tenant with Trendyol GO only sees the badge as before. Without any order the badge says "Live" alone.

**Mock mode:** nothing is pushed and the Worker creates the mock orders, so its pass stays the evidence, with the same threshold as Trendyol GO's.

`YemeksepetiOrderIntakeReader` reads this with one statement in the tenant database and one in CentralDb per poll, only for a tenant with a Yemeksepeti connection. When either cannot be read, the section is missing and the badge shows the issue state.

`orders-platform-sync-status.js` only displays the section from `wasla:live-rendered`; it sends no request. The badge is a polite `role="status"` region whose words carry the state (the dot and icons are `aria-hidden`), written only when the text changes, and it shows `Common.Loading` until the first snapshot. When the section is missing (the status could not be read on the server) or a poll fails (`wasla:live-poll-status` from the coordinator: stale or session expired), the badge shows the issue state, because the screen cannot back up "Live"; the next accepted snapshot shows the server's state again. The section takes no part in new-order detection, sound or notifications.

### Restaurant logo (header)

Added in WAS-127. The box before the restaurant name shows the tenant's own logo when it has one, otherwise the storefront icon (`bi-shop`). The logo is decorative (`alt=""`, the box is `aria-hidden`): the restaurant name beside it names the restaurant.

- **Managing it:** the Restaurant section of Account Settings (`/settings/account`; the section and its writes `CanManageTenantSettings`, Owner only) uploads, previews, replaces and removes it; removing asks first in the shared confirmation dialog (WAS-301). Other roles open their own Account settings without that section, see the logo on the Live Screen and cannot change it; the server enforces this on each write, not the hidden section.
- **Storage:** one `RestaurantLogos` row in the tenant's own database (`IRestaurantLogoService`), apart from `TenantOperationalSettings` so reading settings never loads the image. There is no file path: the bytes, the media type detected from them and a version (a hash of the bytes) are stored. A user-supplied file name or media type is never used.
- **Accepted images** (`RestaurantLogoImage`): PNG, JPEG or WebP, recognized from the content; at most 1 MB and 4096 × 4096 pixels. SVG, GIF and everything else are refused with a localized message. The pixel data is not decoded: a damaged image that passes shows blank or partial; a response that is not an image at all falls back to the storefront icon.
- **Serving:** `GET /restaurant-logo?v={version}` (`CanViewLiveScreen`) serves the current tenant's logo from tenant resolution, with `nosniff`, a `sandbox` CSP and `Cross-Origin-Resource-Policy: same-origin`. The current version may be cached for good (`immutable`); an old or missing version is served `no-cache` with an ETag, and no logo is `404`, `no-store`. A page rendered after a replacement or removal therefore never shows the old image.
- **Rendering:** the header is rendered once with the page and is not part of the polled snapshot, so polling never re-renders or re-requests it. A Live Screen already open keeps the logo it loaded until it is reloaded. A failed read of the logo shows the storefront icon and never breaks the page. The logo is contained (`object-fit: contain`) in the icon's 3rem box, with no border. Uploaded images are stored as they are (no background removal): a logo with its own white background shows as a white square. The upload hint recommends a square, simple icon with a transparent background (PNG or WebP).
- **Background style:** the Owner chooses what the header draws behind the logo on Account Settings (`POST /settings/account/logo/background`, same Owner-only policy and antiforgery as the upload). It is stored on the logo's row as `RestaurantLogoBackground` (int):

  | Style (form value) | Light theme | Dark theme |
  | --- | --- | --- |
  | Theme-aware (`theme-aware`, 0, default and recommended) | transparent | subtle light surface |
  | Transparent (`transparent`, 1) | transparent | transparent |
  | Light (`light`, 2) | subtle light surface | subtle light surface |
  | Dark (`dark`, 3) | subtle dark surface | subtle dark surface |

  Only these four form values are accepted; anything else (another case, a number, an unknown word, a missing value) is `400` and changes nothing. Changing the style changes neither the image nor its version, so nothing is uploaded or fetched again. Replacing the image keeps the style; removing the logo removes it, and the next logo starts at Theme-aware. The style is a CSS class on the header box (`wasla-logo-bg--*`, wasla-theme.css) whose surfaces come from custom properties of the nearest `[data-bs-theme]`, so a theme switch restyles the logo without a request. A surface has a hairline padding and an inset 1px ring at very low opacity, never a raised edge. Account Settings shows the light-theme and dark-theme headers side by side and restyles both as soon as another option is picked. A logo that fails to load drops the logo classes, so the plain storefront tile is shown whatever the style.

### Receipt printing warning (header and cards)

Added in WAS-340. A kitchen that works from paper does not see an order whose receipt never printed, and before this nothing on the restaurant's screens said so: receipt status was shown only in an open order detail and only to roles with `CanManualPrint`. Now every Live Screen user (`CanViewLiveScreen`: Owner, Manager, Kitchen, Cashier, Viewer) sees, on each `/orders/live-data` snapshot, whether receipts are printing. It is visual only: no sound, no browser notification, and no part in new-order detection.

`ILiveScreenPrintStatusReader` (`LiveScreenPrintStatusReader`) reads them for the resolved tenant under the rules of `LiveScreenPrintRules` (Application), with the owner's thresholds of 2026-12-23:

| Problem | When | Header (count in the page culture's grouping) | Card marker |
| --- | --- | --- | --- |
| Print Bridge not seen (`printBridge: NotSeen`) | The tenant has an active Print Bridge device and none made a request to Wasla in the last 2 minutes (or ever). A device turned off in Wasla is left out | `Orders.LiveDisplay.PrintStatus.PrintBridgeNotSeen` | — |
| Failed | A receipt job failed within the last 2 hours, is still its order's latest receipt (no newer receipt job in any status), and the order is not Cancelled or Failed | `Orders.LiveDisplay.PrintStatus.Failed` | `Orders.LiveScreen.ReceiptProblem.Failed`, danger tone |
| Stuck | A receipt job has been Printing for 3 minutes since Print Bridge took it (`LockedAt`): waiting in the Windows print queue, "Needs checking" in Print Bridge, or a claim whose answer was lost and that Print Bridge has not yet reported (WAS-342, [../integrations/print-bridge.md](../integrations/print-bridge.md#job-flow)) | `Orders.LiveDisplay.PrintStatus.Stuck` | `Orders.LiveScreen.ReceiptProblem.Stuck`, warning tone |
| Waiting | A receipt job has been Pending for 1 minute since it was created: the computer is off, Print Bridge is stopped or offline, or Windows reports the printer offline, paused or in error ([../integrations/print-bridge.md](../integrations/print-bridge.md#job-flow)). Not one that waited when its order ended: it will not be printed any more (WAS-341) | One: `Orders.LiveDisplay.PrintStatus.WaitingOrder` with the order's own number. Several, or an order without an own number: `Orders.LiveDisplay.PrintStatus.Waiting` with the count | `Orders.LiveScreen.ReceiptProblem.Waiting`, warning tone |

- **Reads.** The receipt jobs come from the tenant's own database in two statements whatever the number of orders: one counts the problems by status, one names the problems of the orders on the screen (and only when there is a problem). Waiting leaves out receipts of ended orders with the rule the claim uses (`EndedOrders`), so the warning and the printer agree; a receipt an operator asked for after the end counts. Stuck counts whatever the order's status, because the receipt is in the printer's hands. The Panel shows the same counts ([reporting.md](./reporting.md)). Device presence reuses `IPrintBridgeDeviceManagementService.ListDevicesAsync` (CentralDb, the WAS-205 read by index then by key), kept for 15 seconds in `IMemoryCache` under a key of the tenant (`live-screen:print-bridge-devices:{tenantId}`) so several open screens do not read CentralDb on every poll; a change shows at most 15 seconds late. Print Bridge records `LastSeenAt` on every device request (every 5 seconds while idle, 15 seconds after an error), so two minutes is many missed requests.
- **What travels.** Counts, the number of the one order whose receipt waits, the device state and a problem per order only: no error text, printer name, device or machine name, installation or token.
- **Header.** `#ordersLiveDisplayPrintStatus`, beside the connection state, is a polite `role="status"` region that stays in the page; its chip is hidden while nothing is wrong. The chip lists the problems with their counts, the likely cause first (Print Bridge not seen, failed, stuck, waiting), separated by " · ", in the danger tone with a decorative printer icon. One waiting receipt is named ("6 numaranın fişi bekliyor") and several are counted ("3 fiş bekliyor"), so a count is not read as an order number. The number is written as on the cards, without grouping. While it is shown, the heading may wrap so the restaurant name is not cut. The Owner's chip is a link to `/print-bridge/devices` (new tab, titled `Help.Action.OpenPrintBridgeDevices`); every other role's chip is plain text, because that page is the Owner's alone and the print jobs list has no page of its own. `orders-live-print-status.js` only displays the section from `wasla:live-rendered`; it writes the text only when it changes, so a new problem is announced once.
- **Cards.** The marker is on the Board card's marker line (with the pickup marker), in words on the List line, and as the icon alone on Board summary lines and Focus lines, where the words are read aloud and in the tooltip. Only orders with a problem have one. The marker is not part of a card's content signature, so a receipt change alone does not rebuild a card or reload an open detail.
- **Clearing.** The warning and markers follow the snapshot: they go on the first snapshot after the job is printed or reprinted, the order ends, Print Bridge is seen again, or a failure is older than 2 hours. A receipt change alone shows at the next poll (30 seconds with Web's internal listener on, 10 without it), or earlier when an order change makes the screen read again: print status notifications (WAS-23) go only to `CanManualPrint` and do not refresh the Live Screen snapshot. A problem therefore appears up to one poll after its threshold.
- **Failures.** If the receipt jobs cannot be read, the snapshot has `printing: null`, no order has a marker, and the chip keeps what it showed; the orders are unaffected. If only the devices cannot be read, `printBridge` is `Unknown`, which is not a warning, and the receipt counts still stand. A failed poll changes nothing here (the connection badge already shows it).
- **Not covered.** The server cannot tell "printer offline" from "computer off": both leave receipts Pending, so both are "waiting" (option C of WAS-340, printer status reported by Print Bridge, is not built). A failed automatic receipt is not queued again (option D, not built): someone with `CanManualPrint` prints it from the order. A tenant with no active Print Bridge device gets no device warning, only the waiting receipts (WAS-51 covers the setup reminder).

### The restaurant's own order page is closed (WAS-410)

A restaurant can stop its own order page ([own-channel.md](own-channel.md#the-setup-page-was-410)). So that this is not forgotten, the header then has a mark, "Web Sipariş kapalı", and the Owner and the Manager have "Yeniden aç" in it; every other role reads only the words. Opening is sent from the screen itself, which keeps its full screen and its permission to play the bell.

- **What travels:** `ownPageStopped` in the snapshot: true, false, or null when it could not be read, and then the mark stays as it was. An answer from before the page was opened again does not bring the mark back.
- **Reads.** None more per poll for a business whose page is open: the state comes with the automation settings. Only while the page is off two reads follow, whether it was public once and whether the business has the right.
- Code: `_LiveOwnPageStatus.cshtml`, `wwwroot/js/orders/orders-live-own-page.js`, `TenantOperationalModeService`. Tests: `Orders/LiveScreenAutomationStatusTests`, `OwnChannel/setup.test.js`, `OwnChannel/OwnChannelSetupBrowserTests`.

### Live invalidation (WAS-24)

`orders-live-realtime.js` connects the page's single live connection (`wasla-realtime.js`, loaded for every Live Screen user through `_LiveConnectionScripts`) to the snapshot coordinator. Details: [../architecture/realtime.md](../architecture/realtime.md#live-screen-invalidation-was-24).

- The hub joins every Live Screen user (`CanViewLiveScreen`) to the tenant's `live-screen` group; Kitchen and Viewer do not get print status.
- An `OrderChanged` (an ingested order, an operator action, automatic approval) carries the order's `ChangeVersion`; each snapshot order carries its `changeVersion` too. When the snapshot on screen already shows the order at that version or later, nothing is read; otherwise it calls `liveStore.requestRefresh()`. Notifications within 150 ms are read together; notification reads are at least 1 s apart; the coordinator keeps one request in flight with one follow-up.
- An `AutomationSettingsChanged` (automatic approval or automatic receipts switched, WAS-403) has no version and always asks for that same read, under the same limits, so a burst of saves is not a burst of reads.
- Connected: polling every 30 s when Web's internal listener (`Realtime:Internal`) is on. When it is off (missing or disabled), Worker and Api changes cannot be pushed, so a connected screen keeps polling every 10 s and new platform orders, their sound and browser notification still show within 10 s (WAS-103, [startup policy](../architecture/realtime.md#startup-policy-was-103)). Not connected: every 10 s. Every (re)connect, including a back/forward-cache restore, reads the snapshot at once.
- The browser's own connection cannot tell whether Worker changes reach Web: a Worker whose port or secret differs from Web's leaves a connected screen at 30 s with Worker orders up to 30 s late. Outside Development, Worker and Api refuse to start without the channel unless it is explicitly disabled.
- The page is "connected" only after the hub's `tenantEventsReady` (sent once the groups are joined), so the read on (re)connect cannot miss a change made just before the join.
- Nothing in the notification is rendered.

### Following a language change (WAS-405)

When the language is changed in another tab, the Live Screen loads itself again like the panel's pages ([../frontend/architecture.md](../frontend/architecture.md#other-open-tabs-follow-a-language-change-was-405)), with rules of its own in `orders-live-language.js`, because it has to go on ringing:

- **Hidden: it waits until it is shown**, while the new-order sound is on. Chrome plays no sound in a tab that was loaded in the background until the tab is shown. The page that is already open goes on ringing in the old language.
- **Only in Chrome and Edge** while the sound is on. There a page that loads itself again keeps the permission to play sound that a click gave it. Firefox takes the permission back, so a Live Screen in Firefox, or in a browser that is not known to keep it, stays in its language until somebody loads it. With the sound off it follows in every browser.
- **It waits** while a sound is ringing and, on a phone, while an order fills the screen, besides everything the other pages wait for (an open dialog or menu, an approval or print on its way).
- **It keeps its place**: the view, the order selected in Focus and the scroll position (`sessionStorage` `Wasla.liveScreen.handover`, read once and only within a minute).
- **No order is missed.** The page hands over the orders it knows. The first snapshot of the next page goes on from them instead of being a silent baseline, so an order that arrived in between rings and is marked as new.

Measured on 2027-01-01 with a sound played without a click: Chrome 159 and Firefox 158, both without a window and with an empty profile. Not measured: Safari and phones.

### Responsive / RTL / motion

- Live layout: `_OrdersDisplayLayout` sets `lang` / `dir` (Arabic → RTL) and loads `rtl.css`
- View-switch animation respects `prefers-reduced-motion`
- Theme CSS contains Live Screen operational density styles (Live layout currently loads `wasla-theme.css`, not `wasla-foundation.css` — see design-system doc)

### Orders page boundary (explicit)

`orders-page.js`: Orders is search/history — **no** live polling start, sound, highlight, or browser notifications on that page.

`Index.cshtml` header exposes “Open Live Display”; Notification Settings are **not** on the Orders header.

`orders-table.js` still exposes `initPolling` against `/orders/table`, but Live Display does not call it; Orders Index does not start it on load. After an action on Orders, the table refreshes once; while a mouse button or a finger is down on it, the new table waits for the end of that press (at most five seconds), because the browser makes no click of a press whose element is gone (WAS-383).

---

## Non-regression list

1. **Orders must not become the Live Screen** — no kitchen polling/sound ownership on `/orders`.
2. **No duplicate view DOM** — only the selected Board/List/Focus tree is rendered in the host.
3. **No details DOM per card** — lazy modal / Focus panel only.
4. **No polling per view** — one snapshot coordinator for the page.
5. **Polling remains** as the safety net (10 s while not connected; while connected, 30 s with Web's internal listener on and 10 s without it). Do not remove it without measurements (WAS-24). The snapshot stays the only source the Live Screen renders.
6. Do not put Notification Settings back on the Orders header; operational attention stays Live Screen / settings routes.
7. **Bounded columns** — a column renders one page of orders at a time; the counts and "Show more" keep every active order visible and reachable. Do not render thousands of cards at once (WAS-5).

### Tests of the whole page (WAS-372)

`tests/Wasla.UnitTests/Orders/live-screen-page.js` runs all scripts that `LiveDisplay.cshtml` names, in its order, on a small made-up page with its own clock and server, without a browser. Its tests do what a person and the server do and look at the page. They name no file and no function of the Live Screen, so they stay as they are while the code moves to other files; a script added to the page is part of them by itself.

- `live-screen-page-orders.test.js`: after any change between two reads the page reads like one opened on the last read; how few orders move and how little is written; paging; the empty states.
- `live-screen-page-presses.test.js`: a press reaches the order it stands on; focus, open dialogs and the open order of Focus while orders change; late and failed details.
- `live-screen-page-reading.test.js`: the turns of the reads, late and wrong answers, a lost session, the announcements.
- `live-screen-page.drawn.txt`: what each view draws for one of everything, in words. A change that only moves code leaves it as it is. After a change that is meant to be seen, write it again with `WASLA_WRITE_DRAWN=1` and read the difference.

The made-up page knows no styles: how something looks is for pictures and the browser tests.

---

## Future

- Optional push for order deltas; even then, reconciliation polling would likely remain (see PrintJob future note for the same reliability pattern).
- Order deltas instead of invalidation, if snapshot reads ever need to shrink (not measured yet).
- A connected polling rate chosen from measurements (30 s is a starting value).
- Receipt printing (WAS-340, deferred by the owner on 2026-12-23): printer status reported by Print Bridge, so the warning can say "printer offline" (option C, needs a Print Bridge release); queuing a failed automatic receipt again once (option D, a product decision that changes the first-receipt rule); a sound for a new receipt problem.

---

## Source map

| Concern | Location |
| --- | --- |
| Routes / comments | `src/Wasla.Web/Areas/Tenant/Controllers/OrdersController.cs` |
| Live page | `…/Views/Orders/LiveDisplay.cshtml`, `_OrdersDisplayLayout.cshtml` |
| Snapshot | `src/Wasla.Infrastructure/Services/OrderReadService.cs` |
| Presses while orders move | `wwwroot/js/orders/orders-live-press-guard.js`, `wwwroot/js/wasla-press-hold.js` |
| Coordinator + render | `wwwroot/js/orders/orders-live-store.js` |
| Live invalidation | `wwwroot/js/orders/orders-live-realtime.js`, `Views/Orders/_LiveConnectionScripts.cshtml` |
| View mode | `wwwroot/js/orders/orders-live-view.js` |
| List lines | `wwwroot/js/orders/orders-live-list.js` |
| Language change | `wwwroot/js/orders/orders-live-language.js`, `wwwroot/js/wasla-language.js` |
| Detail modal | `wwwroot/js/orders/orders-live-detail-modal.js`, `wwwroot/js/orders/orders-detail-sheet.js` |
| Page init | `wwwroot/js/orders/orders-live-display-page.js` |
| Audio / notifications | `wwwroot/js/orders/orders-audio.js` |
| Courier's expected arrival | `src/Wasla.Application/Orders/OrderCourierArrival.cs` (the rule), `wwwroot/js/orders/orders-courier-arrival.js` (the clock and the words), `Orders/_OrderCourierArrival.cshtml` |
| Time left to accept | `src/Wasla.Application/Orders/OrderAcceptDeadline.cs` (the rule and its values), `wwwroot/js/orders/orders-accept-deadline.js` (the clock and the bell), `wwwroot/js/orders/orders-live-store.js` (the marks), `wwwroot/js/orders/orders-accept-toast.js` (the toast) |
| Automation indicators | `wwwroot/js/orders/orders-automation-status.js`, `src/Wasla.Application/Abstractions/Setup/TenantAutomationStatus.cs` |
| Platform connection status | `wwwroot/js/orders/orders-platform-sync-status.js`, `src/Wasla.Application/Orders/LiveScreenSyncRules.cs`, `src/Wasla.Application/Orders/OrderSyncSchedule.cs`, `src/Wasla.Application/Orders/YemeksepetiOrderIntakeRules.cs`, `src/Wasla.Infrastructure/Services/YemeksepetiOrderIntakeReader.cs` |
| Orders bootstrap | `wwwroot/js/orders/orders-page.js` |
| Receipt printing warning | `…/Views/Orders/_LivePrintStatus.cshtml` and `wwwroot/js/orders/orders-live-print-status.js` (header), `wwwroot/js/orders/orders-live-store.js` (card markers), `src/Wasla.Application/Abstractions/Orders/LiveScreenPrintingStatus.cs`, `src/Wasla.Application/Orders/LiveScreenPrintRules.cs`, `src/Wasla.Infrastructure/Services/LiveScreenPrintStatusReader.cs` |
