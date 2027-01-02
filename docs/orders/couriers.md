# Couriers and the courier package

**Owns:** the courier package of a business, the restaurant's own couriers, their one-time connection codes and their phones' access (Wasla Kurye part 4, WAS-381), and the screens on which a restaurant gives orders to its couriers (part 6, WAS-384).

**Does not own:** the delivery rules ([lifecycle.md](lifecycle.md#courier-deliveries-was-373)), what the courier's phone calls ([courier-app-api.md](courier-app-api.md)), roles ([../product/roles-and-permissions.md](../product/roles-and-permissions.md)), prices ([../architecture/billing.md](../architecture/billing.md)).

**Status:** the package is closed for every business, and nobody is meant to open it before the courier app exists. The phone's API is built ([courier-app-api.md](courier-app-api.md)); the app is not.

## The package

There is one package with everything in it, the live location and the delivery report included, for 399 TL a month, VAT included (owner, 2027-01-02). The price stands only here and in [billing.md](../architecture/billing.md#plans-and-packaging); no code knows it, and nothing bills it yet. `Tenants.CourierPackage` in CentralDb (`CourierPackage`) is the one record of who has the package.

| Value | Name on screen (English, Turkish) | Meaning |
| --- | --- | --- |
| `Closed` (0) | Closed, Kapalı | The database default, for every existing and new business. No courier page, link, text or operation |
| `Open` (1) | Courier, Kurye | The whole module. The courier app, the live location and the delivery report belong to it and are not built yet |

2 was a second level and is retired; the number is never used again. A row that still holds it counts as open (`CourierPackages.IsOpen`), and nobody can choose it. So code asks whether a package is `Closed` or not, never whether it equals `Open`.

The text beside the choice in Central Admin (`Admin.CourierPackage.Open.Text`) says which parts are not ready. Whoever delivers one of them changes that text.

- **One operation sets it:** `ICourierPackageService.SetAsync` opens or closes it, at any time. It stores a `CourierPackageChanges` row in the same transaction: the package before and after, who or what changed it (`CourierPackageActorKind`) and when. No price or payment is stored.
- **Who calls it.** Today only a Central Admin, on the business's page (`_CourierPackage.cshtml`, `POST /admin/restaurants/{id}/courier-package`, `CourierPackagesController`). A business that is not on Wasla Orders is offered none, and the operation refuses to open one for it; closing always works. Later the business buys the package itself in its panel (owner, 2026-12-28), and a verified payment calls the same operation. There is no "ask for the package" step in between: a closed business sees nothing.
- **When it counts.** `ICourierModuleGate` (`CourierModuleGate`) reads CentralDb on every call and caches nothing, so a change counts from the next operation in Web, Api and Worker. It is open only for an active tenant assigned to Wasla Orders whose package is not `Closed`.
- **Who asks.** Every operation of `ICourierManagementService`, `ICourierPhoneAccess` and `IDeliveryService` except `CloseUndeliveredAsync`, before anything else. In Web `[CourierModuleRequired]` also answers 404 on every address under `/deliveries`, and the sidebar asks it for every user who may manage orders, one CentralDb read per page; when that read fails the link is hidden and the page still opens.
- **Closing it deletes nothing.** Couriers, connected phones and deliveries stay and work again when it opens. While it is closed the couriers' phones get nothing and no order can be given to a courier. **One thing still works** (owner, 2026-12-28): an order whose package came back can be [closed as failed](#an-undelivered-order-until-somebody-closes-it), because nobody else could end it. Orders themselves do not ask the module: the restaurant finishes them with "Courier left" and "Mark delivered", and their deliveries follow.
- No package limits the number of couriers or phones.

## Couriers

Deliveries → Couriers (`/deliveries/couriers`, `CouriersController`), the Owner only.

- **A courier** is a row of `Couriers` in the tenant's database: a name (required, 120 characters) and optionally a Turkish phone number, only for calling them. Two couriers may have the same name.
- **The list** shows who is not removed, whether a phone is connected, and the packages handed over since Monday in the restaurant's time zone. A delivery without a time (the platform or Wasla ended it) counts by when its row last changed.

## Giving orders to couriers

Deliveries → Assignment (WAS-384, `/deliveries`, `DeliveriesController`), for everyone with `CanManageOrders`. The sidebar's entry leads here. The Owner also has the Couriers tab; for everybody else there is one section, so no tabs. The map and the report get a tab when they exist.

`IDeliveryReader` reads what the screens show, and `IDeliveryService` and the order's own actions take every step. There is no second path to a delivery.

| Part | What stands there |
| --- | --- |
| Ready | Orders the restaurant delivers itself, `ReadyForPickup` and with no courier, oldest first, chosen with a tick. One that a courier refused, or left behind because the platform refused the departure, names the courier and the reason until it is given again |
| Preparing | The same orders before they are ready. They cannot be chosen |
| Couriers | Everybody who is not removed: what waits for them, or how many stops are left. A square a package opens its order. "Take back" returns every package that has not left |
| Undelivered (red) | Every order whose package came back and that no courier has, until it leaves again or is closed. "Give again" chooses it |
| Platform (amber) | A courier's step whose answer from the platform is missing or was no. It goes away with a status from the platform. A handover the phone reported and Wasla has not sent yet is not here: nobody was asked |

- **Each order is decided on its own.** Of two people who give the same order the first one wins, and the other is told which orders were not given and why.
- **Nothing here tells a platform,** except the order's own "Courier left" and "Mark delivered" in the order's window. Giving and taking back ask no question: both are undone with one press.
- **The squares are not a route.** Packages stand in the order they left; Wasla does not know which stop is next until the courier's app says it. A square shows the house number when the platform sent it on its own (Yemeksepeti), otherwise its place in the list ("2.").
- **The page reads the board again** every 10 seconds while it is visible, and after each step. What was chosen, the focus and an open courier list on a phone stay; an order that is gone leaves the choice. A new board waits for the end of a press on the page (`wasla-press-hold.js`), or the press would be lost. It uses no live connection of its own.
- **No Turkish ending on a name.** "Emre'ye ver" cannot be built from a name ("Kemal'e", "Kaan'a"), so the button says "Kuryeye ver" and its accessible name adds the courier.
- **Not on the Live Screen yet.** Its dialog and Focus panel show nothing of a delivery (part 7).

### Without a courier app

A restaurant runs a delivery from start to end in the order's details, on the order page and in the side window of the Orders list and of Deliveries (`_OrderDelivery`, `orders-delivery.js`):

| Step | Where |
| --- | --- |
| Give, take back | Assignment; taking back also in the details |
| The courier left | The order's own "Courier left". For a package that came back and was given again: the same words in the delivery part, recorded in Wasla alone, because the platform already knows |
| Delivered | The order's own "Mark delivered". While an undelivered order waits for a decision it is drawn as a secondary button: still possible, because the customer may fetch the package, but not the next step |
| Not delivered | The delivery part, with one of four reasons |
| Give again, close | The delivery part |

A role without `CanManageOrders` reads the delivery part without its steps. The details of an order that never had a courier cost one more statement and show nothing.

### An undelivered order until somebody closes it

It keeps a quiet notice for as long as it is open (owner, 2026-12-28): on Assignment, and above the Orders list (`_UndeliveredStrip`) whatever day the order is from. No sound and no blinking. The one above the list also stands without a courier package, and is then the way to the order: its details offer only "Close order", and nothing else of the module. `POST /orders/{id}/close-undelivered` is therefore an address of `OrdersController`, with `CanManageOrders` and the tenant's assignment to Orders. The line is read again (`GET /orders/undelivered`) after a step in the window. A business that never had such an order sees no difference.

## The connection code

One row per courier in CentralDb's `CourierPhones` holds the code that waits and the phone that used the last one. It is in CentralDb because the courier types six digits and nothing else: they do not say which business they belong to.

- **Two forms of one code.** The QR code holds `WASLA-KURYE:` and a 256-bit secret. The six digits are for a phone that cannot scan. Using either uses up both.
- **Life.** 30 minutes, one use. A new code replaces the old one in the same write. A phone that is connected keeps working until another phone uses the new code; then it stops.
- **Stored only as hashes.** SHA-256 for the secret and the phone's token, as in Print Bridge setup. The digits have a million values, so their hash is an HMAC with a key derived from `ENCRYPTION_MASTER_KEY`: replacing that key ends the codes that wait. The digits are unique among all stored codes. Codes and tokens are never logged; the code is in the answer to the request that made it (`no-store`) and nowhere else.
- **Seen first, then used.** `ICourierPhoneAccess.LookAsync` answers the courier's and the restaurant's name and changes nothing (owner, 2027-01-02).
- **One phone wins.** `ConnectAsync` uses the code with one conditional update. Of several phones, in any process, also when they all looked at it, one connects.
- **Wrong tries.** Typed codes are counted in `CourierCodeTries` before they are looked up, to look or to connect, and given back when they were right: 5 wrong ones per client network and 30 from all networks together, per 30 minutes. Over a limit no typed code is checked, also a right one, and the QR code still works. Somebody who sends wrong codes from many networks can stop typed codes for everybody that way, but not scanning.
- **One answer.** A wrong, used, replaced or expired code, a removed courier and a closed package are all `InvalidCode`.
- **What is left.** With 30 tries per half hour, guessing goes on at 1,440 a day; with ten codes waiting all day long, one of them would be hit on about 1.4 % of such days. The courier would then find their code used, and the restaurant would see "connected" without them; a new code ends the stranger's access. A stranger who only looks sees the two names, and nobody notices.

`FindCourierAsync` says whose phone holds a token. It reads the package and the courier's row in the tenant's database every time, so a removed courier's phone is nobody's, whatever CentralDb still holds.

**From the phone (WAS-428).** `POST /courier/v1/connection/preview` calls `LookAsync` and `POST /courier/v1/connection` calls `ConnectAsync`, with the client network partition of the request (`ClientNetworkPartition`), never with a value from the body. QR codes are not counted here, so the two addresses share a [request limit](courier-app-api.md#limits) of their own. Why they are two calls stands in the [contract](courier-app-api.md#connecting).

## Cutting a phone and removing a courier

- **Disconnect** deletes the courier's row in `CourierPhones`: the phone's token and a waiting code stop at once. The courier and their packages stay.
- **Signing out on the phone** (`ICourierPhoneAccess.SignOutAsync`) ends only that phone's own token. A code that waits for the courier's next phone stays, and so does a phone that connected with it meanwhile.
- **Remove** does that first, on its own. Then one tenant transaction gives every package back and sets `RemovedAt`:

| The package | Its delivery | The order |
| --- | --- | --- |
| Still at the restaurant (`Assigned`) | `Withdrawn` | Unchanged, `ReadyForPickup`; can be given to another courier |
| On the way | `Undelivered`, reason `CourierRemoved` | Stays `OnTheWay`, no platform is told, and it does not close on its own. The restaurant gives it to another courier (no second departure is reported), marks it delivered, or closes it as failed |
| Sent to the platform, whose answer was never recorded | As on the way, without a departure time | Unchanged |

- **Locks.** The claim of every order the courier holds, then the order rows by id, then the courier's row, which stops new assignments, then the deliveries. When the courier's packages changed meanwhile, or a step of one of the orders is running, it is tried again for about three seconds; then the answer is `Busy`: the phone is cut, the courier is not removed, and the Owner repeats it.
- **What stays.** The row and the name, for past deliveries. The phone number is deleted.
- `CourierRemoved` is written only by the removal; reporting it as a reason is refused.

## Migrations

| Migration | Database | Effect |
| --- | --- | --- |
| `AddCourierPackageAndPhones` | CentralDb | `Tenants.CourierPackage` (default 0), `CourierPackageChanges`, `CourierPhones` (deleted with its tenant), `CourierCodeTries` |
| `AddCourierPhoneNumber` | Every tenant database | `Couriers.PhoneNumber`, nullable |

Both must be applied before the new Web, Api and Worker run: every read of a tenant's row uses the new CentralDb column, and `AddCourierPhoneNumber` needs `AddCourierDeliveries` (WAS-373) before it. Reverting them loses the packages and their history, the connected phones and the phone numbers. Apply them only with the owner's approval.

## Tests

`Couriers/CourierServiceTests` (rules, SQLite), `Couriers/CourierWebTests` (roles, tenants, the closed package at every address), `Couriers/CourierConcurrencySqlServerTests` and `Couriers/CourierMigrationsSqlServerTests` ([../operations/testing.md](../operations/testing.md#sql-server-concurrency-tests)), `Couriers/CourierPageBrowserTests` (the page in a real browser), `Couriers/CourierPackageAdminWebTests` (who may change the package). No real phone has scanned a code.

The assignment screens: `Deliveries/DeliveryReaderTests` (what is shown after real steps, SQLite), `Deliveries/DeliveryWebTests` (roles, tenants, the closed package, answers), `Deliveries/DeliveryPageBrowserTests` (the page and a delivery from start to end in a real browser, with the mock platforms), and the reads during steps in `Deliveries/DeliveryConcurrencySqlServerTests`. No real platform and no real phone was used.
