# Order reporting

**Owns:** the order report metrics, the shared report filter (periods, platform, time zone, range policy), the daily and platform breakdowns, and which surfaces use them (WAS-182).

**Does not own:** order statuses and transitions ([lifecycle.md](./lifecycle.md)), order times ([lifecycle.md](./lifecycle.md#order-times-was-125)), roles ([../product/roles-and-permissions.md](../product/roles-and-permissions.md)). The report page is WAS-183 and its CSV, PDF and Excel export is WAS-184 ([Export](#export)); both use this contract and add no calculation of their own.

---

## What a report is

A report is an **order-time cohort evaluated with the orders' current stored statuses**. It takes every stored order whose order time falls in the selected local days, and classifies each by the status it has when the report runs. It is not a financial ledger:

- An order placed yesterday and delivered today counts as yesterday's completed order, and only once the report runs after the delivery was stored.
- When an order's status changes later (an operator action or a sync), every later report, including reports of past days, counts it in its new status group. Past figures are therefore not frozen. (The sync merge never moves an order out of `Delivered`, `Cancelled` or `Failed`, except a Yemeksepeti delivery only Wasla recorded that Yemeksepeti cancels later, WAS-319, and an undelivered order the restaurant closed as `Failed` that the platform later cancels or delivers, WAS-373; see [lifecycle.md](./lifecycle.md#sync-status-merge).)
- Amounts are the provider's order totals (`Order.TotalAmount`), stored as sent. They are **order values, not revenue, settled income, profit, payout or net earnings**: Wasla stores no commissions, platform fees, refunds, partial cancellations or settlements, and the report adds or subtracts nothing (`DeliveryFee` and `ServiceFee` are not added or subtracted, because whether `TotalAmount` already includes them differs by provider and is not documented). Since WAS-355 a Trendyol GO order has its real `DeliveryFee`, and the provider's own example has the fee outside the total ([food-platforms.md](../integrations/food-platforms.md#trendyol-go-delivery-fee-and-discounts-was-355)): the report's figures did not change with it, and such a fee is in none of them.

Reporting is deterministic: the same stored orders, filter and clock give the same figures. No language model computes or explains any figure.

## Metric definitions

Every figure comes from one SQL statement that groups the cohort by platform, stored status, local day and how a cancelled order ended (origin and reason code) (`OrderReportService`). Summary, platform rows, day rows, the days per platform and the reason rows are sums of those groups, so they always reconcile with each other.

| Figure | Formula | Statuses | Time | Empty cohort |
| --- | --- | --- | --- | --- |
| `OrderCount` | Number of stored orders in the cohort; each order is one row, so it counts once | Every status, including ones no longer used | `Order.OrderedAt` | 0 |
| `OrderValue` | Sum of `TotalAmount` | Every status | `OrderedAt` | 0.00 |
| `CompletedOrderCount` | Count | `Delivered` | `OrderedAt` (not `DeliveredAt`) | 0 |
| `CompletedOrderValue` | Sum of `TotalAmount` | `Delivered` | `OrderedAt` | 0.00 |
| `AverageCompletedOrderValue` | `CompletedOrderValue / CompletedOrderCount`, rounded to 2 decimals, midpoint away from zero | `Delivered` | `OrderedAt` | **null** when `CompletedOrderCount` is 0 (shown as no value, never 0) |
| `CancelledOrderCount` | Count | `Cancelled`. This includes rejections: Reject stores `Cancelled`, so the figure is "cancelled or rejected". [How these orders ended](#how-cancelled-orders-ended-was-200) splits it as far as Wasla knows | `OrderedAt` (not `CancelledAt`) | 0 |
| `FailedOrderCount` | Count | `Failed` | `OrderedAt` | 0 |
| `InProgressOrderCount` | Count | `New`, `Preparing`, `ReadyForPickup`, `OnTheWay` | `OrderedAt` | 0 |
| `OtherStatusOrderCount` | Count | Any other stored value (the retired value 1, see [lifecycle.md](./lifecycle.md#acceptance-starts-preparation-was-185)) | `OrderedAt` | 0 |
| `CancellationRate` | `CancelledOrderCount / OrderCount`, from 0 to 1 | Numerator `Cancelled` (cancelled or rejected); denominator every status, orders still in progress included | `OrderedAt` | **null** when `OrderCount` is 0 (shown as no value, never 0 %) |

`OrderCount = CompletedOrderCount + CancelledOrderCount + FailedOrderCount + InProgressOrderCount + OtherStatusOrderCount` in every summary, platform row and day row.

- **All-order value and completed-order value are separate figures.** `OrderValue` includes cancelled, failed and unfinished orders; `CompletedOrderValue` only delivered ones. No average is defined over all orders.
- **Order time** is the stored `OrderedAt` column, `COALESCE(CreatedAtPlatform, ReceivedAt)`: the provider's creation time, otherwise when Wasla first stored the order. A recovery import of yesterday's order at 02:19 counts yesterday. Import, update, acceptance, delivery and cancellation times are never used instead.
- **Currency** is `OrderCurrency.Code` (`TRY`). Orders store no currency; the UI culture formats amounts and never changes the currency.
- **Platform rows** list each platform with at least one order in the cohort, by `OrderCount` descending, then platform value ascending.
- **Day rows** list every local day of the period, oldest first, including days without orders (all counts 0, values 0.00, average null). Each row carries its UTC bounds.
- **Days per platform** (`OrderReport.PlatformDays`) repeat the day rows for each platform row, in the same order and from the same groups. A platform's days sum to its platform row, and each day summed over the platforms is that day's row. They are part of the shared result, not of `OrderReportDto`.

### How cancelled orders ended (WAS-200)

Each cancelled or rejected order falls into exactly one group, read from its stored origin ([lifecycle.md](./lifecycle.md#how-an-order-ended-was-200)). In every summary, platform row, day row and day per platform:

`KnownRejectedOrderCount + KnownCancelledOrderCount + UnknownOutcomeOrderCount = CancelledOrderCount`

| Figure | Stored origin | What it says |
| --- | --- | --- |
| `KnownRejectedOrderCount` | `OperatorRejected` | Rejected through Wasla |
| `KnownCancelledOrderCount` | `OperatorCancelled`, `ProviderOrCustomer`, `NotAnswered` | Cancelled through Wasla after the accept ([WAS-302](./lifecycle.md#cancelling-an-accepted-order-was-302)), or reported by the provider as not coming from the restaurant. It does not say the order customer did it |
| `UnansweredOrderCount` | `NotAnswered` | The part of the known cancellations that Wasla made because [nobody answered](./lifecycle.md#orders-without-a-provider-was-411) an own-channel order in time (WAS-417). The page names it under the known cancellations when there is one. Such an order has no reason, so it counts in `CancellationReasonMissingOrderCount`, but on its own it does not bring up the notice about missing information. The API's report does not carry the number |
| `UnknownOutcomeOrderCount` | none, `RestaurantOnPlatform`, or a stored number with no name | Wasla cannot tell a rejection from a cancellation |
| `RestaurantOriginUnknownOutcomeOrderCount` | `RestaurantOnPlatform` | The part of the unknown count whose **origin** is known to be the restaurant. A known origin is not always a known outcome: the restaurant may have rejected or cancelled it |

A reason describing a cause, such as a customer request or a courier problem, moves an order into no group and never says who pressed cancel.

### Reasons and coverage (WAS-200)

`OrderReport.CancellationReasons` (`OrderReportDto.CancellationReasons`) has one row per platform and stored code, with its order count, ordered by count descending, then platform and code. A code belongs to its platform's own list, so codes of different platforms are never added together. `OperatorRejected` rows hold the code the operator chose and other rows the code the provider reported; both count in the same row of that platform and code.

`CancellationReasonMissingOrderCount` counts cancelled or rejected orders with no stored reason, in every breakdown. For a summary and for each platform:

`sum of its reason rows + CancellationReasonMissingOrderCount = CancelledOrderCount`

Reason rows exist for the whole report and per platform, not per day; the missing count exists per day too.

| Figure | Numerator | Denominator | Empty |
| --- | --- | --- | --- |
| Share of a split group (page) | The group's count | `CancelledOrderCount` of the same breakdown | no value |
| Reason share (page) | The reason's count | **That platform's** `CancelledOrderCount`, orders without a reason included. With the no-reason row, a platform's rows add up to 100% | no value |
| No-reason share (page) | The platform's `CancellationReasonMissingOrderCount` | That platform's `CancelledOrderCount` | no value |
| `CancellationReasonCoverage` | `CancelledOrderCount − CancellationReasonMissingOrderCount` | `CancelledOrderCount` of the same breakdown | **null** when none was cancelled or rejected |

`CancellationRate` keeps its meaning: the combined count over every order. A missing reason does not mean the order had none. Coverage says what Wasla knows; it is not how often orders end with a reason.

### Busy hours (WAS-197)

`IOrderHoursReportService.GetHoursAsync` returns the report of a filter together with its orders by local weekday and hour (`OrderHoursReport`). Both come from one SQL statement, the report's own grouping with the local hour added, so **the hours always add up to that report's `OrderCount`**. It loads no order rows; the database returns at most 24 times the report's groups.

- **What counts:** every order of the cohort, whatever its status, once, at its order time (`OrderedAt`). An hour is the clock hour it arrived in: 19:00 up to, not including, 20:00.
- **Time zone and days:** the period's zone and local days, as everywhere in the report. Where clocks go back, both passes of the repeated hour count in it.
- **Weekdays** run Monday to Sunday in every language. Only weekdays the period contains are listed, each with how many such days it has (`DayCount`), because 30 days hold five of some weekdays and four of others.
- **Busiest hour** is the hour with the most orders over all days; **busiest day and hour** the weekday and hour with the most; **busiest weekday** the one with the most orders **per day of it** (one decimal). Of equals, the first is shown, in hour or week order.
- **Today's partial day is included**, with the page's partial-period badge.
- **0 is not "closed".** It says that no order arrived in that hour. Wasla does not compare it with opening hours, and the page says so.

### Products (WAS-198)

`IProductReportService.GetProductsAsync` returns which products sold, how many, for how much and at which hours, for the shared filter. One SQL statement groups the items by platform, stored name and local hour; the products, their platforms and every hour are summed from those rows, so they always agree.

- **What counts:** the items of the cohort's **`Delivered`** orders, each with its stored `Quantity` and `TotalPrice`. A line the platform cancelled inside a delivered order is stored with quantity 0 and does not count. The hour is the clock hour of the order time, as in [Busy hours](#busy-hours-was-197).
- **Item amount** is the sum of the items' own totals. It is **not** `CompletedOrderValue`: an order's total can hold delivery fees, discounts and other amounts that are not item lines. The page says so and never adds the two together. A Trendyol GO item has its paid extras in its total and a Yemeksepeti item does not ([yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md#storing-an-order)), so the extras of Yemeksepeti orders are missing from this amount.
- **A product has no id.** Wasla stores no product id from the platforms, so a product is its name:
  - **With a platform filter** the list keeps every stored name apart, exactly as the platform sent it (compared by binary collation, whatever the database's own collation; only spaces at the end are not told apart).
  - **Over all platforms** (owner's decision of 2026-12-27) the same name is one product, and its row says how much of it each platform sold. Letter case and surrounding spaces do not matter, and i, İ, ı and I count as one letter, because a capital I belongs to ı in a Turkish name and to i in an English one (`ProductNames.Fold`). Nothing is matched by similarity: "Lahmacun" and "Lahmacun (Acılı)" stay two products. The spelling that sold most names the row.
  - **A renamed product** appears as a new product (WAS-199 would change that).
- **Hours:** each hour with sales lists its five best sellers. Of equals, the product higher in the list comes first. Hours without sales are left out.
- **Limit:** a report reads at most 500 products (a platform and a stored name), the best selling ones, with all their hours. Beyond that, the page says that it shows only those (`IsLimited`).
- Item notes, options, customer data and payloads are never read.

### Products of cancelled orders (WAS-281)

`IProductReportService.GetCancelledProductsAsync` returns the ten products found in the most cancelled or rejected orders of the filter, with how many of those orders each platform had. One statement counts, and without a platform filter a second one picks the spelling to show.

- **Orders are counted, not items.** An order that holds a product twice counts once. A line the platform set to quantity 0 when it cancelled still counts, because Trendyol GO can mark every item of a cancelled package as cancelled.
- **Product identity** is the same as under [Products](#products-was-198): one name over all platforms, the exact stored name with a platform filter. The names are joined in SQL, by the rule of `ProductNames.Fold`, because an order that holds two spellings of a product must count once. A renamed product is a new product.
- **Split:** known rejection, known cancellation and unknown, by the same rule as [How cancelled orders ended](#how-cancelled-orders-ended-was-200). The three add up to the product's count.
- **For lack of stock** counts those orders whose stored reason code says so (`OutOfStockReasons`): Trendyol GO 621 (supply problem), Yemeksepeti 2 (`ITEM_UNAVAILABLE`, only an operator's choice, because its cancellation notice has no reason) and the own channel's 2 (item unavailable, an operator's choice). **No platform says which product was missing:** the reason belongs to the whole order.
- **Share** is the product's cancelled or rejected orders divided by all orders of the filter that held it, in every status. It puts a popular product into proportion, which appears in more cancelled orders only because it is ordered more.
- **Never a cause.** The page says that a product on the list is not the reason the order ended, and labels the list as Wasla's measurement. Scores and thresholds of the platforms are not shown.

### Times (WAS-202)

`IOrderDurationReportService.GetDurationsAsync` returns how long the filter's orders took at three stages, from the milestone times and sources of WAS-201 ([lifecycle.md](./lifecycle.md#milestone-times)). Each stage is one SQL statement.

| Stage | From | Until | Sources that count | Orders of the stage |
| --- | --- | --- | --- | --- |
| Waiting for approval | `CreatedAtPlatform` | `AcceptedAt` | `OperatorAction` | Accepted: `AcceptedAt` set, or any status from `Preparing` to `Delivered`; no automatic approvals |
| Preparation | `AcceptedAt` | `ReadyAt` | Accepted by `OperatorAction` or `AutomaticApproval`, ready by `OperatorAction` | Ready: `ReadyAt` set, or `ReadyForPickup`, `OnTheWay`, `Delivered` |
| Waiting for the courier | `ReadyAt` | `OnTheWayAt` | Ready by `OperatorAction`; left by `OperatorAction` or `ObservedBySync` | Left with a courier: `OnTheWayAt` set, or `OnTheWay`, `Delivered`; no customer pickups |

- **Unknown sources never count**, so orders stored before WAS-201 ran are not measured and nothing is estimated for them. The approval stage needs the platform's own order time: without one, Wasla knows only when it received the order.
- **Observed times** (`ObservedBySync`) are later than the change itself. Approval and ready times seen on the platform are left out. A platform courier's departure can only be seen there, so it counts, and the page says for how many orders it is such a time and that the real wait was a little shorter.
- **Automatic approvals** are in neither the times nor the coverage of the approval stage (owner's decision of 2026-12-27): they take seconds and would make the restaurant look faster than its people are. The page names their number beside the stage. They are exact, so they do start the preparation stage.
- **Pre-orders** are left out of every stage: they wait for their hour, not for the kitchen.
- **Implausible intervals**, negative or longer than 4 hours (a forgotten button), are not part of the times. They are counted and shown.
- **Coverage:** every stage shows measured orders out of all orders of the stage, and the share.
- **Typical time** is the median and **"9 of 10 orders"** the 90th percentile, interpolated as SQL's `PERCENTILE_CONT` and rounded to a second. They are shown from **20** measured orders on (`OrderDurations.MinimumSample`); below that the stage says that it has too few.
- **An order belongs to the day it was placed**, however long it took. The time on the way and the delivery itself are not measured.

### Open time (WAS-282)

`IOpenTimeReportService.GetOpenTimeAsync` returns, for each platform, how long it showed the restaurant as open during its working hours, from the [branch status history](../integrations/platform-store-management.md#branch-status-history-was-282). It is **Wasla's measurement**, never the platform's own figure, and reads no order.

| Figure | Meaning |
| --- | --- |
| Open, Closed | Working time in which the readings showed that state |
| Not measured | Working time without a reading close enough: the Worker was down, a read failed, the store was not found, or the platform showed a state Wasla does not know. **Never open or closed** |
| Open share | Open / (Open + Closed); no value when nothing was measured |
| Measured time | (Open + Closed) / (Open + Closed + Not measured) |

- **Working hours** are the weekly hours the platform reported with the same readings, so a past day keeps the hours it had. Time outside them is in no figure. A night shift is split at local midnight. For a gap the hours known last apply.
- **Without reported hours** (Yemeksepeti reports none) all measured time counts, nights included, and the page says so.
- **Nothing is estimated.** Measuring starts with a platform's first reading; the time before it is neither measured nor missed. Time after now does not count, and neither does the time after the last reading once the platform is no longer connected.
- **Which platforms:** every platform with an active connection, and any with a history in the period. One that was never read says that nothing was measured. That is Yemeksepeti in production today: Real mode has no availability client for it ([Yemeksepeti branch lane](../integrations/platform-store-management.md#yemeksepeti-branch-lane-was-334)).
- **Precision** is the reading interval, about 5 minutes: a state counts until the reading that shows another one.

### What is in the cohort

- **Each stored order once.** Orders are unique by platform and external order id (`IdempotencyKey`, [lifecycle.md](./lifecycle.md#idempotency-and-parent-row)). A repeated webhook or polling delivery updates the same row and never adds a second order.
- **Practice orders are not orders.** The former guided setup's practice orders live in `GuidedDemoSessions` and never in `Orders`, so no report can see them. Orders that came through a Mock provider are ordinary stored orders and are counted: nothing stored marks them as test data.
- **One tenant.** The service reads the database of the tenant resolved from the signed-in session; the tenant id never comes from the request.
- **No order customer data.** Report results carry counts, amounts, platforms, dates and statuses only: no customer names, phones, addresses, notes or raw payloads. Only the [product report](#products-was-198) reads items: their names, quantities and totals.

## Filter

`OrderReportFilters.Resolve` (`src/Wasla.Application/Reports/OrderReportFilters.cs`) turns the request into a period and an optional platform, or into errors. Nothing is guessed or widened: an invalid filter returns errors and no report runs.

| Parameter | Values |
| --- | --- |
| `preset` | `today`, `yesterday`, `last7days`, `last30days`, `custom` (case-insensitive). Without `preset`: `custom` when a date is given, otherwise `today` |
| `startDate`, `endDate` | Local days, invariant Gregorian `yyyy-MM-dd` from 2000-01-01, as the Orders date filter. Required together for `custom`; refused with any other preset |
| `platform` | A defined platform name (`Yemeksepeti`, `TrendyolYemek`, case-insensitive) or its number (1 or 3). Missing or empty means every platform |

"Empty" means no characters (`platform=`). A value of only spaces or tabs (`platform=%20`, `startDate=+`) is not empty and is refused with that parameter's error code; the Api binds these parameters as submitted (`FromQueryAsSubmittedAttribute`), because MVC's default string binding would turn such a value into a missing one.

| Preset | Local days |
| --- | --- |
| `today` | today |
| `yesterday` | the day before today |
| `last7days` | today and the 6 days before it |
| `last30days` | today and the 29 days before it |
| `custom` | `startDate` through `endDate`, both included |

The rolling presets include today, like the Orders page's default history range, so they are partial until the day ends.

Errors (`OrderReportFilterError`): `UnknownPreset`, `StartDateInvalid`, `EndDateInvalid`, `DatesRequireCustomPreset`, `CustomRangeIncomplete`, `RangeInverted`, `RangeTooLong`, `RangeInFuture`, `PlatformInvalid`, `DuplicateParameter` (API only: a parameter given twice).

### Time zone and day bounds

- Every tenant is treated as Türkiye (`TimeZoneHelper.ResolveTurkeyTimeZone()`, `Europe/Istanbul`) until tenants have a time zone setting ([lifecycle.md](./lifecycle.md#order-times-was-125)). The result names the zone as an IANA id.
- "Today" is the local day of the injected clock (`TimeProvider`) when the filter is resolved.
- Each local day's start (local midnight) is converted to UTC once. The cohort is `startUtcInclusive <= OrderedAt < endUtcExclusive`, where the end is the next local midnight after `endDate`.
- The grouping in SQL converts each order time to its local day with the zone's offset. When the period crosses an offset change (Türkiye has had none since 2016, other zones have daylight saving), the statement uses each stretch's own offset, and a day that is not 24 hours long is matched by its own UTC bounds, so no order changes day.

### Range policy

- At most **92 local days** (`OrderReportFilters.MaxRangeDays`, one quarter) per report, for the page and the export alike. A longer range is refused with `RangeTooLong`, never shortened.
- No day after today (`RangeInFuture`) and none before 2000-01-01 (`StartDateInvalid` / `EndDateInvalid`).
- The query returns at most one group per platform, status, day, origin and reason, whatever the order volume; no order row, item or payload is loaded. Only `Cancelled` orders can have an origin or reason (`CK_Orders_CancellationMetadata`), so the other statuses keep at most one group per platform and day, and a day's cancelled groups are limited by the origins and the platform's documented codes. 60,000 synthetic orders over 92 days gave 2,322 groups against 552 without the split, with the same plan (clustered scan and hash aggregate on LocalDB), so the split needs no index. That is one measurement on a developer machine, not a capacity claim.

### Partial periods and comparisons

`Period.IsComplete` is false when the period includes today. A report includes no comparison with a preceding period. A consumer that adds one compares only complete periods of equal length (for example yesterday with the day before, both resolved as `custom`), never a partial today with a full yesterday, and shows no percentage change against a zero baseline. The one comparison of a part of a day is the Panel's: the same part of the same weekday ([The Panel](#the-panel)).

`OrderReportFilters.PrecedingPeriod` gives that period: the same number of days ending the day before, the same platform, resolved by the normal rules. It returns null for a period that includes today, or when the preceding period would start before 2000-01-01.

## Where it is used

**Package (WAS-430).** Reports are part of Pro and Enterprise. The report pages, the export, the report by email and `GET /api/dashboard/report` answer 403 for a business with Starter ([../architecture/billing.md](../architecture/billing.md#current-behavior)). Today's figures on the Panel, `summary` and `today` are in every package.

| Surface | Uses | Notes |
| --- | --- | --- |
| Web Panel (`/dashboard`, `CanViewReports`) | `today` through `IOrderHoursReportService` (the report and its hours from one read) and `IProductReportService` | See [The Panel](#the-panel) |
| `GET /api/dashboard/summary`, `GET /api/dashboard/today` (`CanViewReports`) | The same `today` figures through `IDashboardService` | Response fields and meanings unchanged: `revenue` / `TodayRevenue` stay the all-order value (`OrderValue`), `pendingCount` is `InProgressOrderCount`. Platform rows are now ordered as above. Sync statistics and latest orders are unchanged, except that each latest order also carries `waslaOrderNumber` (WAS-359), the restaurant's own number, null for an order stored without one |
| `GET /api/dashboard/report` (`CanViewReports`) | The full contract: filter in the query string, `OrderReportDto` out | Invalid filters answer 400 with the error codes by parameter. The data route WAS-184 builds on. WAS-200 only added fields: the split and missing-reason counts in every figures object, and `CancellationReasons` |
| Web report page (`/reports`, `/reports/content`, `CanViewReports`, WAS-183) | `IOrderReportService` directly, with the same filter rules | See [Report page](#report-page) |
| Web report page, Busy hours (`section=hours`, WAS-197) | One read of `IOrderHoursReportService`, which brings the report of the same read | See [Busy hours](#busy-hours-was-197). Not in the Api and not in the export |
| Web report page, Products (`section=products`, WAS-198) | `IProductReportService`, beside the shared report for the period | See [Products](#products-was-198). Not in the Api and not in the export |
| Web report page, Times (`section=durations`, WAS-202) | `IOrderDurationReportService`, beside the shared report for the period | See [Times](#times-was-202). Not in the Api and not in the export |
| Web report page, Open time (`section=opentime`, WAS-282) | `IOpenTimeReportService`, beside the shared report for the period. Shown for a period without orders too | See [Open time](#open-time-was-282). Not in the Api and not in the export |
| Web report export (`/reports/export`, `CanViewReports`, WAS-184) | One read of `IOrderReportService` per file, with the page's filter rules and default | See [Export](#export) |

## The Panel

`/dashboard` shows today at one moment ("30 Aralık Çarşamba, 19:42"). `DashboardPanelService` (Infrastructure) reads it, `DashboardPresenter` (Web) words and scales it. It does not refresh by itself.

| Part | What it is |
| --- | --- |
| Order value, orders, cancelled | `OrderValue`, `OrderCount` and `CancelledOrderCount` of today. The value is labelled "today's order value, cancellations included", never revenue |
| Average basket | `OrderValue` / `OrderCount`, over every status; no value without orders. Not Reports' `AverageCompletedOrderValue` |
| Bars | Today's orders per local hour ([Busy hours](#busy-hours-was-197)), from 10:00, or from the first hour with an order on either day, to 24:00 |
| Last week | The same weekday of last week, **until the same clock time**: `OrderedAt` up to exactly seven days before now. Its value and count stand under today's, its whole day is the thin marks in the chart. The percentage compares the two values, rounded to a whole percent; none without a value then, or without a difference. Without an order on that day nothing is compared |
| In the kitchen now | The orders the Live Screen shows as active, **of any day**, by stage. "Delivered today" and "cancelled" beside them are today's `CompletedOrderCount` and `CancelledOrderCount`, by order time like every report |
| Oldest wait | New: since its order time. Preparing: since `AcceptedAt`. Ready: since `ReadyAt`. Shown only when every order of the stage has its time, because the oldest is otherwise not known. Pre-orders are left out after their acceptance, as in [Times](#times-was-202). None on the way |
| Platforms | The report's platform rows; the bar is the platform's part of today's order value |
| Best sellers | The first four products of [Products](#products-was-198) for today, so of delivered orders only |
| Labels and the strip | The Live Screen's own states: `LiveScreenSyncRules`, `LiveScreenPrintRules`. "Open" or "closed" is the platform's last stored reading ([branch status history](../integrations/platform-store-management.md#branch-status-history-was-282)), and only while it is at most 7.5 minutes old; otherwise the label says "connected". While Yemeksepeti's setup is under way its label says so quietly ("Yemeksepeti: kurulum sürüyor"). The Live Screen keeps the list of devices for 15 seconds; before the Panel says that the printer is not connected it reads them again, so a printer seen just now is connected (WAS-400) |

- **Reads.** A fixed number of statements, whatever the number of orders; no provider and no device is asked. The two of its own are the stages (one grouped statement) and last week's day (one grouped statement). It writes nothing, except that an Owner's visit ends finished [start steps](../product/onboarding.md#the-two-start-steps-on-the-panel).
- **A part that fails** is logged with the kind of failure and says so in its place; the others stand. The page never turns "not read" into "none": "No waiting work" is said only when the orders, the receipts and the refund requests were all read and none waits.
- **Receipts.** "Not printed" counts receipts that wait or failed, as the Live Screen does: not one that waited when its order ended, because it will not be printed any more ([WAS-341](../integrations/print-bridge.md#job-flow)). One that was taken and never reported may have printed, so it is named apart.
- **Who sees what.** The button leads everyone to the Live Screen; it says "approve" with `CanManageOrders` and "see" without. Links to devices and platform connections only for who may open them.
- **A closed order page** of the restaurant itself is a line of the strip ("Web Sipariş kapalı"), with "Yeniden aç" for the Owner and the Manager ([own-channel.md](own-channel.md#the-setup-page-was-410)). One read when the page opens; a failed one says nothing.

## Report page

`/reports` shows Overview, Platforms, Products, Busy hours, Times, Open time and Cancellations. `ReportsController` resolves the filter with `OrderReportFilters` and reads `IOrderReportService`; the views scale and format those figures and calculate none of their own.

- **Filter state** is in the query string with the API's parameter names, plus `compare=1` and `section` (`overview`, `platforms`, `products`, `hours`, `durations`, `opentime`, `cancellations`). The page's default period is the last 30 days, because the Dashboard already covers today. Without a preset or dates the shared contract still means today; only this page passes `last30days`.
- **Canonical form.** Every accepted form of a filter (a preset in any letter case, a platform by name in any letter case or by number) is written back in one form: lowercase preset, platform name, dates only for `custom`, defaults left out. The form comes from the filter `OrderReportFilters` accepted. Each answer carries it (`data-query`), and the browser takes its URL, links and controls from it, so it decides nothing about validity itself.
- **Refused filters** answer 400 and show the state without running a report. A duplicate parameter is refused as on the API. A refused filter is never tidied: its values stay as submitted, repeated ones included, in the URL and in every link that keeps the filter, and it is not remembered for the next visit.
- **Platforms** takes the platform rows and the daily chart per platform from the same report as the summary (`PlatformDays`), so they cannot disagree. One platform filter shows that platform and a link to all.
- **Products** (design approved by the owner on 2026-12-27) shows the best seller, the product with the highest amount and the number of items sold, then one ranked list: a row per product with one bar, the longest first, and what each platform sold under it.
  - "Total" draws the bar in one plain colour; "By platform" divides the **same** bar in the platforms' colours. There is no separate list per platform: the platform filter shows one platform's own names, in its colour.
  - "Quantity" and "Amount" change the order, the bars and the parts. 8 rows show before "Show all"; a search shows every match.
  - "What sells at which hour" has a button for each hour with sales, in the order of a business day (it starts after the longest quiet stretch, so 00:00 follows 23:00). The busiest hour is chosen at first; another one shows its best sellers without a request. The hours are one tab stop with arrow keys.
  - The server ranks and scales everything; the browser reorders, searches and shows, and calculates nothing. The choices stay while the filter changes and are not in the URL.
- **Platform colours** come from one place, `ReportPresenter.PlatformSeries`: Trendyol Go green, Yemeksepeti pink-red, any other platform neutral, the same in every section and in the PDF. They have at least 3:1 against the card in both themes. A platform is always named beside its colour, in a fixed order (`PlatformOrder`).
- **Times** shows the three stages side by side: the typical time, the time nine in ten orders stayed within, how many orders were measured, and what was left out or is not exact.
- **Open time** shows one panel per platform: the open share, the time closed, how much was measured, and the days as stacked bars or as a table.
- **Busy hours** shows the busiest hour, weekday and day-with-hour, a map of weekday and hour with every count written in its box (hours in which no order came in the whole period are folded into one line, `01:00-09:00`, and the table keeps all 24), the colour scale with the counts of each step (fifths of the busiest box), and the same values as a table with totals and the average per day.
- **Chart axes** only scale the bars and label the gridlines. They are calculated in decimal, so any stored amount fits, and every figure and tooltip keeps its exact value. An axis widens when its labels need it, up to 45% of the chart.
- **Cancellations** shows `CancelledOrderCount` and `CancellationRate`, labelled "cancelled or rejected", then, from the same report, how those orders ended (the three groups, the restaurant-origin and no-origin parts of the unknown group, and one row per platform when more than one has any), the reasons per platform with their codes and a no-reason row, and the daily chart and table with the split. When any order lacks a classification or reason, a notice says older records may have none and that missing information does not mean it did not happen. With no cancelled or rejected order the split and reasons are replaced by one statement. Then the [products of those orders](#products-of-cancelled-orders-was-281), read only when something was cancelled or rejected: one ranked list with a bar per product and the same "Total" and "By platform" choice as Products. A row has three figures: the cancelled or rejected orders, how many of them for lack of stock, and their share of the orders that held the product. How they ended is small text under the name and names only what is not zero. Labels come from `ProviderCancellationReasons.LabelKey`: a code an operator can also choose keeps its existing label, and a stored code without a label is shown by its number.
- **Comparison** is on Overview only. It reads the report of `PrecedingPeriod` and shows both periods with their dates, the difference and the percentage change. A change against a previous value of 0, or where either average does not exist, is shown as not comparable. A period that includes today is not compared: the page offers the same number of complete days ending yesterday.

## Export

The page header's **Export** menu (WAS-184) downloads the report the page shows as **CSV**, **PDF** or **Excel (.xlsx)**. `ReportsController.Export` (`GET /reports/export?format=csv|pdf|xlsx` with the page's filter parameters) resolves the filter exactly as the page does, page default (last 30 days) included, reads `IOrderReportService` once, and builds one `ReportExportDocument` (`src/Wasla.Web/Reports/Export`) that the three writers only format. Section and comparison do not apply to a file.

**What a file holds.** The summary, the platform rows and the day rows of the report, each with the same ten figures in this order: order count, delivered, in progress, cancelled or rejected, failed, other, cancellation or rejection rate, completed order value, average completed order value, all order value. Amount headers name the currency (`TRY`). Every value is a field of the report (the averages and rates are the report's own properties), so the file's summary equals the page's, each platform's and each day's rows add up to it, and status counts add up to the order count. Also in every file: the restaurant (the tenant's name), the period selected, first and last day, day count, complete or partial period, platform filter, currency, time zone (IANA id), the generation time (the report's, in that zone), a definition of every figure, and notes: no orders, a partial period, values are platform order totals and not payments received, settled revenue, profit or payouts, local days and order time, current statuses, cancelled and rejected counted together, undefined figures have no value, practice orders are not orders. How cancelled orders ended, reason codes, the days per platform, busy hours, products and durations are not exported (WAS-197, WAS-198, WAS-200, WAS-202).

**No order customer data, no other order detail.** The report holds counts, amounts, platforms, statuses and days only, so no file can contain a customer name, phone, address, credential or item.

### CSV format

- UTF-8 with a byte order mark (so spreadsheet programs read Turkish, Arabic and Russian), CRLF line ends, comma delimiter, RFC 4180 quoting: a field with a comma, double quote or line break is quoted and its quotes doubled.
- Sections in order, separated by an empty line: the title line and the details (`label,value`), `Summary` (`measure,value,definition`), the platform rows, the day rows (oldest first, every local day), then the notes. Section titles, column headers and labels are in the user's language; record lengths differ between sections.
- Values never follow the culture: counts are integers, amounts have two decimals with a dot and no grouping (`2645.05`), a rate is a fraction from 0 to 1 with four decimals (`0.0909`), days are `yyyy-MM-dd` (Gregorian), the generation time is ISO 8601 with its offset (`2026-11-10T14:10:05+03:00`). A figure that is not defined is an empty field, never `0`.
- Text that starts with `=`, `+`, `-`, `@`, a tab or a line break (or the full-width `＝ ＋ － ＠`), after leading spaces, gets a leading apostrophe so no spreadsheet runs it as a formula (OWASP CSV injection guidance). Numbers are written as numbers and never prefixed. Control characters in text (line breaks included) become spaces.
- A spreadsheet program in a culture whose list separator is `;` (Turkish Excel, for example) may not split a comma CSV when the file is opened by double-click; the Excel export is the file for spreadsheets, the CSV for data tools.

### Excel workbook

An Office Open XML workbook written with the Open XML SDK (`ReportXlsxWriter`): sheets **Summary**, **Platforms** and **Daily**, named in the user's language, right to left in Arabic. Counts, amounts and rates are number cells with number formats (`#,##0`, `#,##0.00`, `0.0%`), days and the generation time date cells (`yyyy-mm-dd`, `yyyy-mm-dd hh:mm`, the time zone is a detail row). Every label is an inline string cell in Text format (`@`): there are no formulas, shared strings, macros, external links or hyperlinks. Data sheets have a frozen header row and first column and a filter. Amounts are stored from the exact decimal, but spreadsheet programs hold numbers as doubles, so an amount beyond 15 significant digits is rounded there; the CSV keeps every digit.

### PDF

`ReportPdfWriter` draws an A4 landscape document with QuestPDF in the page's light colours: a header with the title, restaurant, period and platform on every page; the details and notices; the four headline figures; the Overview's daily orders and completed value charts, from the page's own chart model (`ReportPresenter`: the same columns, stacked segments, partial day, axis and day labels), when the period has two days or more; the platform share when every platform is shown; then the summary with definitions, the platform table, the daily table and the notes. Tables repeat their header row on every page they continue on, long labels wrap instead of being cut, and every page has its number ("Page 2 of 6") and the generation time. Arabic is laid out right to left.

- Fonts are bundled, never taken from the server: QuestPDF's Lato for Latin, Turkish and Cyrillic, and Noto Sans Arabic (Regular and Bold, SIL Open Font License 1.1, `src/Wasla.Web/Reports/Export/Fonts`) as the fallback for Arabic. System fonts are off. A character no bundled font has (an emoji in a restaurant name) is drawn as a placeholder instead of failing the export.
- Text is shaped by the library (HarfBuzz) and written as real text: Latin, Turkish and Russian text and every figure can be searched and copied. Arabic is shaped and readable, but Noto Sans Arabic draws dotted letters as a dotless form plus separate dots, which the PDF's character map cannot name, so searching or copying Arabic words with dotted letters is unreliable.
- Report text is only ever text: no markup is parsed, no image, link, script or font is loaded from outside the assembly, and the file has no annotations, actions or forms.

### Requests, limits and failures

- The tenant comes from the session, the role is the page's (`CanViewReports`); the menu is only a shortcut. A refused filter (the [filter](#filter) errors, a repeated parameter, a missing or unknown `format`) answers 400 with its reason as short localized text and runs no report; another role is sent to access denied and a signed-out request to the login page.
- A period has at most 92 days and the report returns grouped figures only, so a file holds at most 92 day rows and three platform rows. One export runs at a time per signed-in user of a tenant and at most four per Web process (`ReportExportGate`); another answers 429 with `Retry-After` at once. The report read must finish within 60 seconds and stops when the browser abandons the request; writing the file is not interruptible, and its work is bounded by those at most 92 day rows. Any failure answers 500 with a short localized text and logs only the format and exception type.
- Files are attachments with ASCII names from the accepted filter (`wasla-orders-report_2026-10-12_2026-11-10[_platform].csv|pdf|xlsx`); every answer of the export action, file or not, is `Cache-Control: no-store` and `X-Content-Type-Options: nosniff` (the redirects to sign in or access denied come from the authorization pipeline before it).
- The page keeps the menu disabled until a report has loaded for an accepted filter, shows "Preparing the PDF file…" while the file is made, then that it was created or why it failed, and does not start a second export while one runs. A lost session reloads the page.

### Dependencies

- **QuestPDF** 2026.9.1 (Web): PDF layout and text shaping, with native Skia libraries for each platform (about 11 MB for `linux-x64` in the release). It is used under the **QuestPDF Community License** (version 3.0, 6 July 2026), which is free only for organisations under USD 1 million annual gross revenue that are not publicly traded or government bodies; otherwise a paid licence is required. It is not open source. `ReportPdfWriter` declares `LicenseType.Community`; whoever runs Wasla confirms that eligibility.
- **DocumentFormat.OpenXml** 3.5.1 (Web, MIT): the Excel workbook.
- **PdfPig** 0.1.16 (tests only, Apache-2.0): reads the PDFs back in the tests.

## Report by email

A user can get the order report by email (WAS-215, owner's decision of 2026-12-27). It is off until the user switches it on.

**The choice** is the signed-in user's own, on `/reports/schedule` ("Get by email" on the report page, `ReportMailController`, `CanViewReports`): on or off, daily, weekly or monthly, PDF or Excel. The user and the address come from the session's account; the form can name neither, and no other address is stored anywhere. The page shows when the next email is due and what became of the last one.

| Frequency | Sent | Covers |
| --- | --- | --- |
| Daily | every day at 08:00 | the day before |
| Weekly | Monday at 08:00 | the last week, Monday to Sunday |
| Monthly | the 1st at 08:00 | the month before |

- **Time** is Türkiye time, like every report (`ReportMailCalendar`). Every period is complete, and all platforms are together.
- **Content:** the summary in the email itself, and the [export](#export)'s own PDF or Excel file of the same report. The summary has the value of all orders, cancelled ones included; the number of orders, delivered, and cancelled or rejected with its rate; completed value and average; and, when several platforms had orders, each platform's orders, order value and a bar of its share of that value. Platform values are those of all orders, so they add up to the first figure. The figures and formats are the page's (`ReportMailComposer` calculates only the shares), and the four outcome labels are the page's words. No order customer data.
- **Look:** templates `Report` and `ReportNoOrders` with the pictures described in [../operations/email.md](../operations/email.md#pictures).
- **A period without orders** still brings a short email that says so, without a file, so that silence always means a fault.
- **Language and sender:** the user's email language, from the information sender ([../operations/email.md](../operations/email.md#sender-profiles)).
- **Who gets it** is read again when the email goes out: an active user whose role may see reports, whose emails are on, of an active tenant assigned to Orders whose package includes reports. Anyone else gets nothing more, a waiting retry included (`Withdrawn`). The choice stays saved, so the emails come again once the package includes reports.
- **Switching on after 08:00**, or changing the frequency, starts with the next time it is due.

**Sending.** `ReportMailWorker` runs in **Wasla.Web**, not in the Worker, because Web has the report's texts and file writers. Every minute it runs `ReportMailRun` for each tenant; one tenant's failure does not stop the next. It does nothing unless `Email:Provider` is `Smtp`; the page then says that sending is off.

- **Once per user and period.** `UserReportMails` (TenantDb) has one row per user and period, by a unique index. Every step is a conditional write, so several Web processes can run at once.
- **Tried again** after 5, 20 and 60 minutes when a failure certainly sent nothing (the report could not be read, the server was not reached or refused), then given up (`Failed`). An email that could not go out within 24 hours of its time is left out.
- **Never sent twice.** The row says `Sending` before the handover. If the process stops then, or the server's answer is lost (`EmailDelivery.MayHaveBeenSent`), the email is `Unconfirmed` and never sent again: it may have arrived, or not.
- **Nothing is kept:** the file exists only while it is sent. The rows hold no figure, address or file. Logs name the tenant, the user id and the kind of failure only.
- **Storage:** `UserReportMailSettings` and `UserReportMails`, tenant migration `AddUserReportMails`; both go with their user. Old rows are not deleted yet.

## Known limits

- **Data boundary of the split and reasons.** Origins and reasons exist only for orders that ended after the tenant migration `AddOrderCancellationOrigin` was applied and a release with it was running. Earlier cancelled orders stay unknown; nothing is inferred or backfilled. A report period that crosses that moment is partly unknown. The production date is not known yet and is recorded here when the release is deployed.
- **Reasons are not live-verified.** Provider codes are documented for Trendyol GO Meal but have not been seen on real orders, so a real package may leave them empty ([lifecycle.md](./lifecycle.md#trendyol-go-meal-provider-reasons-what-is-documented-and-what-is-not)). Only Trendyol GO has a list; other platforms show every order as having no reason.
- Figures follow the current status, so a past day's figures can change when a later sync changes an order's status.
- No per-tenant time zone and no currency other than TRY.
- `DeliveryFee`, `ServiceFee`, `DiscountAmount`, payment method, meal card and payment status are not reported.
