# Couriers and the courier package

**Owns:** the courier package of a business, the restaurant's own couriers, their one-time connection codes and their phones' access (Wasla Kurye part 4, WAS-381).

**Does not own:** giving orders to couriers and the delivery rules ([lifecycle.md](lifecycle.md#courier-deliveries-was-373)), roles ([../product/roles-and-permissions.md](../product/roles-and-permissions.md)), prices ([../architecture/billing.md](../architecture/billing.md)).

**Status:** the package is closed for every business, and nobody is meant to open it before the courier app exists. There is no HTTP address for the courier's phone yet.

## The package

`Tenants.CourierPackage` in CentralDb (`CourierPackage`) is the one record of it.

| Value | Name on screen (English, Turkish) | Meaning |
| --- | --- | --- |
| `Closed` (0) | Closed, Kapalı | The database default, for every existing and new business. No courier page, link, text or operation |
| `Basic` (1) | Courier, Kurye | Own couriers and their deliveries |
| `WithLocation` (2) | Courier and location, Kurye ve konum | Also the live location and the delivery report. Nothing tells it from `Basic` yet: those parts are not built |

- **One operation sets it:** `ICourierPackageService.SetAsync`, upwards or downwards, at any time. It stores a `CourierPackageChanges` row in the same transaction: the package before and after, who or what changed it (`CourierPackageActorKind`) and when. No price or payment is stored.
- **Who calls it.** Today only a Central Admin, on the business's page (`_CourierPackage.cshtml`, `POST /admin/restaurants/{id}/courier-package`, `CourierPackagesController`). A business that is not on Wasla Orders is offered none, and the operation refuses to open one for it; closing always works. Later the business buys the package itself in its panel (owner, 2026-12-28), and a verified payment calls the same operation. There is no "ask for the package" step in between: a closed business sees nothing.
- **When it counts.** `ICourierModuleGate` (`CourierModuleGate`) reads CentralDb on every call and caches nothing, so a change counts from the next operation in Web, Api and Worker. It is open only for an active tenant assigned to Wasla Orders whose package is not `Closed`.
- **Who asks.** Every operation of `ICourierManagementService`, `ICourierPhoneAccess` and `IDeliveryService`, before anything else. In Web `[CourierModuleRequired]` also answers 404 on every courier address, and the sidebar asks it for the Owner, one CentralDb read per page; when that read fails the link is hidden and the page still opens.
- **Closing or lowering it deletes nothing.** Couriers, connected phones and deliveries stay and work again when it opens. While it is closed the couriers' phones get nothing, no order can be given to a courier, and an undelivered order cannot be closed as failed. Orders themselves do not ask the module: the restaurant finishes them with "Courier left" and "Mark delivered", and their deliveries follow. Lowering it to `Basic` changes nothing today.
- No package limits the number of couriers or phones.

## Couriers

Deliveries → Couriers (`/deliveries/couriers`, `CouriersController`), the Owner only. Assignment, map and report have no tab until they exist.

- **A courier** is a row of `Couriers` in the tenant's database: a name (required, 120 characters) and optionally a Turkish phone number, only for calling them. Two couriers may have the same name.
- **The list** shows who is not removed, whether a phone is connected, and the packages handed over since Monday in the restaurant's time zone. A delivery without a time (the platform or Wasla ended it) counts by when its row last changed.

## The connection code

One row per courier in CentralDb's `CourierPhones` holds the code that waits and the phone that used the last one. It is in CentralDb because the courier types six digits and nothing else: they do not say which business they belong to.

- **Two forms of one code.** The QR code holds `WASLA-KURYE:` and a 256-bit secret. The six digits are for a phone that cannot scan. Using either uses up both.
- **Life.** 30 minutes, one use. A new code replaces the old one in the same write. A phone that is connected keeps working until another phone uses the new code; then it stops.
- **Stored only as hashes.** SHA-256 for the secret and the phone's token, as in Print Bridge setup. The digits have a million values, so their hash is an HMAC with a key derived from `ENCRYPTION_MASTER_KEY`: replacing that key ends the codes that wait. The digits are unique among all stored codes. Codes and tokens are never logged; the code is in the answer to the request that made it (`no-store`) and nowhere else.
- **One phone wins.** `ICourierPhoneAccess.ConnectAsync` uses the code with one conditional update. Of several phones, in any process, one connects.
- **Wrong tries.** Typed codes are counted in `CourierCodeTries` before they are looked up, and given back when they were right: 5 wrong ones per client network and 30 from all networks together, per 30 minutes. Over a limit no typed code is checked, also a right one, and the QR code still works. Somebody who sends wrong codes from many networks can stop typed codes for everybody that way, but not scanning.
- **One answer.** A wrong, used, replaced or expired code, a removed courier and a closed package are all `InvalidCode`.
- **What is left.** With 30 tries per half hour, guessing goes on at 1,440 a day; with ten codes waiting all day long, one of them would be hit on about 1.4 % of such days. The courier would then find their code used, and the restaurant would see "connected" without them; a new code ends the stranger's access.

`FindCourierAsync` says whose phone holds a token. It reads the package and the courier's row in the tenant's database every time, so a removed courier's phone is nobody's, whatever CentralDb still holds.

**For the courier app's API (part 5).** It calls `ConnectAsync` with the client network partition of the request (`ClientNetworkPartition`), never with a value from the body, and needs its own request limit for QR codes, which are not counted. The app shows the restaurant and the courier's name before it connects (drawing 02); no operation reads a code without using it yet.

## Cutting a phone and removing a courier

- **Disconnect** deletes the courier's row in `CourierPhones`: the phone's token and a waiting code stop at once. The courier and their packages stay.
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
