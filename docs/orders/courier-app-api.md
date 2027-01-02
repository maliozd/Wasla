# The courier app's API

**Owns:** the contract between Wasla.Api and the couriers' phone app (Wasla Kurye part 5, WAS-428): every call, its fields, its answers, and how the phone repeats a call.

**Does not own:** the delivery rules ([lifecycle.md](lifecycle.md#courier-deliveries-was-373)), the package, the couriers and the connection code ([couriers.md](couriers.md)), the request limits' mechanism ([../architecture/authentication.md](../architecture/authentication.md#credential-rate-limiting)).

**Status:** built, and closed. No phone can connect, because the courier package is closed for every business. No app exists yet and no real phone has called it.

## The basics

| Topic | Rule |
| --- | --- |
| Address | `https://api.wasla.tr/courier/v1/…`, the host that also receives the provider webhooks. In Development `api.wasla.local` or `localhost` |
| Host | Only the hosts in `CourierApp:Hosts` answer. On any other host, a restaurant's own included, every courier address is 404. An empty list closes the API |
| Restaurant | The phone never names it. Its token says which courier and which restaurant a request is for |
| Body | JSON, at most 16 KB, `Content-Type: application/json` |
| Version | Every request sends `X-Courier-App-Version`, two to four numbers with points (`1.4.0`) |
| Sign-in | Every request but the two with a code ([connecting](#connecting)) sends `Authorization: Bearer <token>`. A token never expires and is never renewed: it works until the phone signs out, another phone connects, the restaurant disconnects it, or the courier is removed |
| Times | UTC, ISO 8601 with a `Z`. `serverTime` lets the app count down although its own clock is wrong |
| Texts | None. States, reasons and refusals are codes, and the app holds its own texts in its four languages |
| Caching | Every answer is `Cache-Control: no-store` |

**What may change inside `v1`.** New fields, new calls and new codes may appear. The app ignores a field it does not know and treats an unknown code as the general case of its place (an unknown refusal is "this did not work"). A code is never renamed and never changes its meaning. Anything else gets `/courier/v2`.

**An error** of Wasla.Api is always `{"error":"<code>"}`:

| Status | Code | Meaning | What the app does |
| --- | --- | --- | --- |
| 400 | `invalid_request` | The body cannot be read, or a value in it does not exist | A fault of the app: do not repeat |
| 401 | `not_connected` | No token, an unknown one, the courier was removed, the phone was disconnected, the package is closed, or the restaurant is not active or not on Orders. The answer does not say which | It may be over in a minute: see [when the phone is not connected](#when-the-phone-is-not-connected) |
| 403 | `app_too_old` | The version is missing, unreadable or too low. `minimumVersion` names the lowest allowed one | Ask for an update. Nothing was done, so steps that were not sent yet stay stored through the update and are sent by the new app |
| 404 | `not_found` | No such address, or no such package for this courier. Another courier's or another restaurant's package looks exactly the same | Read the packages again |
| 409 | see each call | The step was understood and refused | See each call |
| 413 | `invalid_request` | The body is over 16 KB | A fault of the app |
| 429 | `too_many_requests`, `too_many_typed_codes` | Over a [limit](#limits). `Retry-After` says how many seconds to wait | Wait, then repeat |
| 503 | `busy` | Another step of the same order is running, or two of this courier's are | Repeat with the **same** operation number, after `Retry-After` |
| 5xx, no answer | none | Unknown | Repeat with the **same** operation number |

**The status decides, not the body.** Nginx stands before Wasla.Api and answers in its own words, an HTML page without a code: 413 for a body over 16 KB, 502 while Wasla.Api is stopped, 504 for a call over 60 seconds. The app reads `error` only to tell apart what one status can mean, and treats a body it cannot read like one without a code.

The version is checked before the token, so an old app is told to update even when it is no longer connected. The status is 403 and not 426, because 426 requires an `Upgrade` header that means a protocol change.

## Connecting

The courier reads the code, sees the restaurant and their own name, and presses "Connect" (drawing 02). That is two calls with the same body and without a token:

```json
{ "code": "418 207" }
```

`code` is the whole text of the QR code or the six digits; spaces in the digits do not matter.

### `POST /connection/preview`

Whose the code is. Two names and nothing else:

```json
{ "courier": { "name": "Okan Örnek" }, "restaurant": { "name": "Kurgu Ocakbaşı" } }
```

- Nothing changes. The code still works, on this phone or another one, for as long as it would have, and a phone this courier connected before stays connected.
- "This is not my restaurant" sends nothing. The app forgets the code.
- 409 and 429 are the same as when connecting.

### `POST /connection`

Sent when the courier presses "Connect". It uses the code up, and the phone this courier had connected before stops working.

```json
{
  "token": "<the phone's secret, sent once>",
  "courier": { "name": "Okan Örnek" },
  "restaurant": { "name": "Kurgu Ocakbaşı", "phone": "0324 000 00 00", "address": null }
}
```

- The token is stored in the phone's protected storage. Wasla keeps only its hash and cannot send it again.
- `phone` is the business phone of the restaurant's owner. `address` is the pickup address of the restaurant's own order channel. Both are null when the restaurant gave none.
- 409 `invalid_code`: wrong, used, replaced or expired, or the package is closed. One answer for all of them. It can also come after a preview that showed the names: another phone connected with the code meanwhile, or its 30 minutes ended. Of several phones that looked at one code, the first to connect gets it. The app says that a new code is needed.
- 429 `too_many_typed_codes`: too many wrong digits. Scanning the QR code still works, and the app offers it.

**Shown first, then connected** (owner, 2027-01-02). Looking only reads. Reserving the code for the phone that looked was the other way: it needs a state with an end of its own, and whoever saw the code could keep the courier from it by looking again and again.

- **Looking does not make guessing cheaper.** Typed digits count as a try before they are looked up, for looking and connecting together, in the same [limits](#limits), and the answer to a code that does not work is the same on both calls. Whoever guessed a code could connect with it before, too; looking shows them less.
- **The price:** a person who has a working code can read the two names without using it up, so the restaurant does not notice. The restaurant's phone number and address are sent only after connecting.

**A lost answer.** The code is used up, and the token is gone. A repeated call answers `invalid_code`, and the restaurant makes a new code.

### `GET /connection`

The same `courier` and `restaurant`, without a token. The app reads it when it starts.

### `DELETE /connection`

204. "Sign out": this phone is disconnected at once. The courier and their packages stay, and so does a code the restaurant has already made for another phone: a courier with a new phone may sign out on the old one before or after connecting the new one. A repeated call answers 401, which the app reads as done.

### When the phone is not connected

A 401 does not say whether it is for good. A package that was closed for ten minutes, around a payment for example, answers like a removed courier, and when it opens the same token works again. So on a 401 the app:

1. deletes the customers' data it stored, at once;
2. keeps the token and the steps that were not sent yet;
3. shows "not connected", with the way to a new code;
4. tries `GET /connection` again when it is opened and with growing pauses, up to every 15 minutes, for at least 12 hours. When it answers 200, the app reads the packages and sends the steps that waited, in their order.

It throws the token away when a new code was used. Steps that still wait are then sent with the new token; if the phone belongs to another courier now, each answers 404 and is deleted. Only "sign out" deletes everything at once, and the app warns when steps are still waiting.

## Reading

### `GET /packages`

Everything the courier's screens need: what was given, what is on the road, and what has ended on the current trip.

```json
{
  "serverTime": "2027-01-02T17:20:04Z",
  "trip": { "id": "…", "startedAt": "2027-01-02T17:05:00Z", "endedAt": null },
  "packages": [ { } ]
}
```

- **Order:** given, then on the road, then ended; in each group by time. It is not a route: the order of the stops is the courier's own and stays on the phone.
- **The trip** is the last one. It stays for 12 hours after its end, with its packages, and is null afterwards.
- **How often.** Nothing is pushed to the phone yet (part 10). The app asks every 15 seconds while it is open, and after each step.

**A package:**

| Field | Meaning |
| --- | --- |
| `id` | The delivery. An order given again is a new package with a new id |
| `state` | `given`, `on_the_way`; ended: `delivered`, `undelivered`, `refused`, `withdrawn`, `cancelled` |
| `number` | The large number: the restaurant's own, otherwise the platform's code |
| `platformCodes` | The platform's codes, zero to two |
| `platform` | `yemeksepeti`, `trendyol_go`, `own_channel` |
| `itemCount` | How many pieces are in the package |
| `orderedAt`, `expectedAt` | `expectedAt` is null when the platform promised no time |
| `assignedAt`, `leftAt` | `state` says whether it left, not `leftAt`. That is null before it leaves, and also on the way when nobody recorded the moment: the platform reported the departure |
| `departureRefused` | The platform refused the departure. The package stays `given`: try again, or refuse it with `platform_refused` |
| `payment` | `toCollect`, `method` (`cash`, `card`, `online`, `meal_card`, `unknown`), `amount`, `mealCard`, `mealCardForm` (`card`, `code`, `mobile`), `cash`; see below |
| `report` | A report at the door that can still be taken back, or is about to be recorded: `operationId`, `kind` (`delivered`, `undelivered`), `recipient`, `reason`, `reportedAt` ([when the courier pressed](#when-the-courier-pressed)), `undoUntil`. Otherwise null |
| `end` | Null while the courier holds it. Afterwards `at` (for a report of the courier's: when they pressed), `by` (`courier`, `restaurant`, `platform`, `wasla`), `recipient`, `reason` |
| `customer` | Only while the courier holds it (`given`, `on_the_way`), otherwise null |

**The payment:**

- **`amount`** is the order's total, as on the receipt. On Trendyol Go the delivery fee may not be part of it ([food-platforms.md](../integrations/food-platforms.md)). It is null when the platform took products out of the order and did not say what it costs now. The receipt has no total then either, and the app tells the courier to ask the restaurant.
- **`mealCard`** is `pluxee`, `multinet`, `edenred`, `setcard`, `metropol_card`, `tokenflex`, `paye`, `i_wallet` or null. `mealCardForm` is null when nobody said whether it is a card or a code, as always on `own_channel`.
- **`cash`** is what the customer said they will hand over and the change to bring, `{ "given": 400.00, "change": 60.00 }`. Only the restaurant's own order page asks for it ([own-channel.md](own-channel.md#payment-on-receipt-was-410)). It is null when the customer did not say, when the total became more than they said, or when it is not known, and always once the courier no longer holds the package. Wasla works the change out; the app does not.

**The customer:** `name` (the first name and one letter, "Deniz A."), `phone`, `callCode` (typed after the phone number, when the platform hides the real one), `note`, and `address`:

- `text` is always there and is the whole address on one line. Trendyol Go sends nothing else. It is shown as it is, never split.
- `street`, `houseNumber`, `building`, `entrance`, `floor`, `flat`, `area`, `mainArea`, `city`, `postcode` are filled only when the platform sent them apart (Yemeksepeti).
- `directions` and `doorCode` when the customer wrote them. `location` is `{ "latitude": …, "longitude": … }` or null.

**The courier holds it** from the moment it is given, not from the moment it leaves. They see the phone and the address before they leave, and also of a package they then refuse.

**After the end** there is no name, phone, note, address, location or `cash`, on any call. The app deletes what it stored of them as soon as a package is no longer `given` or `on_the_way`, or no longer in the list.

### `GET /packages/{id}`

One package, with the same fields. It also answers for the courier's ended packages of earlier trips.

## Steps

Every step carries an `operationId`: a new random UUID that the phone makes when the courier presses, and stores together with the step **before** it sends it.

| Call | Body |
| --- | --- |
| `POST /packages/{id}/refuse` | `operationId`, `reason`: `on_another_delivery`, `not_available_now`, `vehicle_problem`, `far_from_restaurant`, and `platform_refused` only for a package with `departureRefused` |
| `POST /trips` | `operationId`, `packageIds` (1 to 50) |
| `POST /packages/{id}/delivered` | `operationId`, `recipient`: `customer`, `security_or_doorman`, `left_at_door`, or left out; [`pressedSecondsAgo`](#when-the-courier-pressed) |
| `POST /packages/{id}/undelivered` | `operationId`, `reason`: `customer_unreachable`, `address_not_found`, `customer_declined`, `package_damaged`; [`pressedSecondsAgo`](#when-the-courier-pressed) |
| `POST /packages/{id}/undo` | `operationId` (a new one), `undoOperationId` (the report's) |

Accepted, 200:

```json
{ "serverTime": "2027-01-02T17:31:10Z", "undoUntil": "2027-01-02T17:31:20Z" }
```

`undoUntil` is null for a refusal and an undo.

**Refused, 409.** The answer is final for this number:

| Code | Meaning |
| --- | --- |
| `state_changed` | The package is no longer where the step needs it: cancelled, taken back, already ended, or not left yet. Read it again; `end` says what happened |
| `reason_not_allowed` | The reason does not fit this package |
| `already_reported` | Another report about this package is still waiting. Take it back first |
| `too_late` | There is nothing to take back any more: the ten seconds are over, or the report was refused |
| `undone` | This report was taken back before it arrived. It does not count |
| `operation_reused` | The number was used for something else before. A fault of the app |

### Leaving with packages

`POST /trips` answers for each package on its own, because a platform can refuse one and take the others:

```json
{ "serverTime": "…", "packages": [ { "id": "…", "result": "left" }, { "id": "…", "result": "platform_refused" } ] }
```

| `result` | Meaning |
| --- | --- |
| `left` | On the way. Take it. Also for a package that had left before |
| `left_platform_silent` | On the way; the platform did not answer. Take it. Wasla never tells it twice |
| `platform_refused` | Leave it here. Try again, or refuse it |
| `not_possible` | The order cannot leave at this moment. Leave it here |
| `busy` | Another step of this order is running. Leave it out or try again |
| `state_changed`, `not_found` | No longer this courier's to take |

- 404 `not_found` when none of the packages is this courier's. It is not kept: nothing was done.
- The results are final for this number. Trying a package again is a **new** trip call with a **new** number. It joins the trip that is open.
- The call can take many seconds: a platform is asked for each package. The app waits at least 60 seconds before it gives up and repeats the same number. The repeated call waits for the first one's answer.

### Ten seconds to take it back

A report at the door, delivered or undelivered, is stored at once and tells nobody for ten seconds. Until `undoUntil` the package stays `on_the_way` with a `report`, and an undo makes it as if nothing had been reported.

- **Then** Wasla.Worker records it, within about two seconds, and after that tells the platform. A platform that answers slowly holds up only the calls of its own restaurant: the package has ended for the courier all the same.
- **The time.** The ten seconds, the wait and the tries at the platform run from the arrival of the report. The delivery and the order get [the moment the courier pressed](#when-the-courier-pressed). Trendyol Go is told the time of the call, usually 10 to 12 seconds after the arrival, and later still after a refusal or a stop of the Worker.
- **Yemeksepeti** has no delivered report: the order ends in Wasla alone.
- **The server's clock decides.** The app ends its own countdown about one second early, or a press in the last moment meets `too_late`.
- **A restart** loses nothing: the waiting report is a row in the restaurant's database. Two Workers, or a Worker and an undo, have exactly one winner.
- **The platform does not take it.** The delivery stands, and the phone sees none of this: the courier's work is done.
  - Wasla asks again only when the platform certainly did not take the report: it could not be sent, or the answer was 401 or 403. It asks every minute, for 30 minutes from the first such try, and then leaves the order to the restaurant. An error inside Wasla while it tells the platform has the same end.
  - Every other answer (400, 404, 409, 429, 5xx) and a timeout count as no answer, and it is never asked again, because it may have taken the report ([lifecycle.md](lifecycle.md)). While a platform is down, each report is therefore sent once. The order stays on the way in Wasla until a status from the platform, or the restaurant, ends it.
- **Wasla cannot record it** for half an hour, because of an error of its own: the report comes to nothing and the package goes back to the courier, `on_the_way` without a `report`. The courier reports it again, with a new number.

### When the courier pressed

A courier presses "Delivered" at 19:10 in a cellar and has internet again at 19:25. The delivery says 19:10 (owner, 2027-01-02). The phone does not send a time, because its clock can be wrong by any amount; it says how long ago the press was:

```json
{ "operationId": "…05", "recipient": "customer", "pressedSecondsAgo": 900 }
```

- **`pressedSecondsAgo`** is the number of seconds between the press and this sending, zero or more, with or without a fraction. Wasla subtracts it from the time the request arrived.
- **Measured with the phone's running counter**, one that goes on while the phone sleeps (`SystemClock.elapsedRealtime()` on Android, `mach_continuous_time()` on iOS), and never with its clock. The app stores the counter with the step and works the number out again for every sending.
- **After a restart of the phone** the counter begins again and says nothing about the press. The app stores with the step which start of the phone its counter belongs to (`Settings.Global.BOOT_COUNT` on Android; what tells two starts apart on iOS has to be seen on a real iPhone, WAS-434); a counter lower than the stored one is always a restart. The number can then come from two pairs of a `serverTime` and the counter at that moment: one from the start in which the press was, one from the start in which it is sent. To get the second pair the app reads the packages once before it sends; a read that fails does not hold the step up. The field is left out when one of the pairs is missing, when it is not certain which start a counter belongs to, and when the result would be negative. The phone's clock is no help here either.
- **Limits.** The press is never later than the arrival and never earlier than the moment the package left. A press between being given and leaving gets the moment it left: the departure itself arrived late.
- **Missing or senseless** (no number, a negative one, a text, a press before the package was given to this courier): the time of arrival counts. The report is never refused because of it.
- **A repeat** says a larger number. It is still the same operation: the first request that arrived decides the time, and `pressedSecondsAgo` is no reason for `operation_reused`.

The delivery, its history, the end of the trip and the order have this time, and with them every screen of the restaurant. The order never gets an earlier one than its own departure. An order handed over more than two minutes before its report arrived does not pass through the Live Screen's delivered orders any more. The time of arrival stays beside it in `CourierOperations`.

Leaving has no such field: a departure counts when it arrives, because that is when the platform is told. A trip and a handover that were both sent late therefore have the time they arrived.

## Repeating a step

The same number counts once, and gets the same answer: for two requests at the same moment, after a restart of phone or server, and hours later. Operations are kept and not cleaned up.

1. Store the step with its number, then send it.
2. No answer, a 5xx or 503: send the same number with the same content again, with growing pauses. Only `pressedSecondsAgo` is worked out anew. Without internet, keep it and send it when there is a connection.
3. 200 or 409: final. Delete it from the phone's list.
4. 404: the package is not this courier's. Delete it, and read the packages.
5. 401: keep the step, and do what stands under [when the phone is not connected](#when-the-phone-is-not-connected). 403 `app_too_old`: keep it until the app is updated. 429: wait as long as `Retry-After` says, then send it again.
6. Send waiting steps in the order they were pressed, one after another. Two of a courier's steps may be on their way at once; a third is answered `busy`.
7. After every answer read the packages, and believe them, not the answer. A number gets the answer it got the first time, also when the world has moved on: a report that was taken back and is sent again still answers 200 with its old `undoUntil`, and an undo of a report that was refused answers `too_late` although no report stands.

**A press that was taken back before it was sent** needs no call. One that was sent, or may have arrived, is undone with the undo call, also when the report got no answer. An undo that overtakes its report wins: the report then answers `undone`.

**When the world changed meanwhile**, what happened first stands:

| While the phone had no internet | The late step | What counts |
| --- | --- | --- |
| The platform or the restaurant cancelled the order | `state_changed`, `end.by` says who | The cancellation |
| The restaurant took the package back | `state_changed`, `withdrawn` | The package is not the courier's |
| The restaurant marked the order delivered | `state_changed`, `delivered` | One delivery; the platform was told once |
| The order was cancelled within the ten seconds | The report was accepted and then comes to nothing | The cancellation |
| The restaurant removed the courier | 401. A report that was still waiting comes to nothing | The restaurant decides about the packages |
| The package was closed after the report was accepted | Accepted | It is recorded and told: the food is at the door |
| Nothing | Accepted | The moment of the press, when the phone knows how long ago it was |

## Limits

| What | Limit | Answer |
| --- | --- | --- |
| `POST /connection/preview` and `POST /connection` together, every form of code | 60 tries, 20 wrong ones, per client network and 10 minutes (`AuthenticationRateLimiting:CourierConnect`). A phone needs two tries, so about 30 phones connect in that time | `too_many_requests` |
| Typed digits, both calls together | 5 wrong ones per client network, 30 from all networks, per 30 minutes, counted in CentralDb ([couriers.md](couriers.md#the-connection-code)) | `too_many_typed_codes` |
| Missing and wrong tokens | 60 per client network and minute (`AuthenticationRateLimiting:CourierPhone`) | `too_many_requests` |
| All requests of one connected phone | 120 per minute, counted by its token (`AuthenticationRateLimiting:CourierPhoneRequests`). The app needs about ten | `too_many_requests` |
| Steps of one courier at the same moment | 2 in one process: one runs, one waits for it | `busy`, at once |
| Packages in one trip | 50 | `invalid_request` |

The network is the address of the connection, never a value the phone sends. A token that worked before in this process is not limited by its address, because a mobile operator puts thousands of phones behind one. Its own two limits protect the restaurant: every step holds a connection to the restaurant's database, which its printers and its incoming orders also need.

## One trip, from the code to the door

Invented data. Every request also sends `X-Courier-App-Version: 1.0.0`, and from the second one on `Authorization: Bearer …`.

1. The courier types the code. `POST /connection/preview` `{"code":"418 207"}` answers "Okan Örnek" and "Kurgu Ocakbaşı". They press "Connect", and `POST /connection` with the same body answers the token.
2. `GET /packages` shows two packages:

   ```json
   {
     "serverTime": "2027-01-02T17:00:00Z",
     "trip": null,
     "packages": [
       {
         "id": "0b6d2f2e-7f0b-4c5e-9d55-3f0a5b1c0149",
         "state": "given",
         "number": "149",
         "platformCodes": ["s9kt-2231-abcd"],
         "platform": "yemeksepeti",
         "itemCount": 6,
         "orderedAt": "2027-01-02T16:31:00Z",
         "expectedAt": "2027-01-02T17:25:00Z",
         "assignedAt": "2027-01-02T16:58:40Z",
         "leftAt": null,
         "departureRefused": false,
         "payment": { "toCollect": true, "method": "cash", "amount": 340.00, "mealCard": null, "mealCardForm": null, "cash": null },
         "report": null,
         "end": null,
         "customer": {
           "name": "Deniz Ö.",
           "phone": "0850 000 00 00",
           "callCode": "418",
           "note": "Zili çalmayın",
           "address": {
             "text": "Deneme Sokağı 12, Kurgu Mahallesi",
             "street": "Deneme Sokağı", "houseNumber": "12", "building": null, "entrance": null, "floor": "3", "flat": "7",
             "area": "Kurgu Mahallesi", "mainArea": null, "city": null, "postcode": null,
             "directions": "Yeşil kapı", "doorCode": null,
             "location": { "latitude": 36.8, "longitude": 34.6 }
           }
         }
       },
       { "id": "5d1b8c36-0f6e-4d0c-8a41-6a7c2f9e0150", "state": "given", "number": "150", "platform": "trendyol_go" }
     ]
   }
   ```

   (The second one is shortened.)
3. Number 150 is too much: `POST /packages/5d1b…0150/refuse` `{"operationId":"…01","reason":"on_another_delivery"}` answers 200. The restaurant sees it and the reason.
4. They leave: `POST /trips` `{"operationId":"…02","packageIds":["0b6d…0149"]}` answers `left`. Yemeksepeti now knows.
5. At the door they press "Not delivered" by mistake: `POST /packages/0b6d…0149/undelivered` `{"operationId":"…03","reason":"customer_unreachable"}` answers `undoUntil` ten seconds later.
6. They take it back: `POST /packages/0b6d…0149/undo` `{"operationId":"…04","undoOperationId":"…03"}` answers 200.
7. They hand it over in a stairwell without internet: `{"operationId":"…05","recipient":"customer","pressedSecondsAgo":0}` gets no answer. The app keeps it, sends it again on the street two minutes later, with the same number and `"pressedSecondsAgo":120`, and gets 200 with `undoUntil`.
8. Twelve seconds later `GET /packages` shows the package as `delivered`, with `end.by` `courier` and `end.at` the moment in the stairwell, without the customer. `trip.endedAt` is set: it was the last one.

## What stays on the phone

The order of the stops, the next stop, "I have arrived", and that an undelivered package was handed back at the counter. The server does not know them today.

## Not built, and where it will go

Their calls do not exist and answer 404. The app must not expect them before they are written here.

| Part | Room left for it |
| --- | --- |
| 10, notifications | A call that registers the phone's push address, under `/connection` |
| 11, photos | A call under `/packages/{id}`, so that a handover does not wait for a picture |
| 12, location and map | A call of its own under `/trips`. Only the package "Courier and location" has it |
| 13, report, tips, history | Calls of their own. `GET /packages/{id}` already answers for earlier trips |
| 14, taking a package by its number | A step like the others, with an `operationId` |

## How it is built

| Piece | Where |
| --- | --- |
| Host, version, token | `CourierAppMiddleware`, before every other sign-in of Wasla.Api; `CourierPhoneAttempts` for the limits of unknown tokens and of each phone |
| Calls and codes | `CourierAppController`, `CourierAppCodes`; fields in `Wasla.Contracts/Couriers` |
| Reading | `ICourierPhoneReader` |
| Steps | `ICourierStepService` over `IDeliveryService`'s rules. One courier's steps run one after another, in every process; `CourierStepTurns` lets one more wait |
| Codes | `ICourierPhoneAccess`: `LookAsync` and `ConnectAsync` look a code up in one way, with the same count of tries |
| Operations | Tenant table `CourierOperations`: one row per courier and number, with the answer, and for a report the press (`PressedAt`) beside the arrival (`CreatedAt`). Ids, times and fixed choices, nothing of the customer |
| The end of the ten seconds | `CourierReportWorker` in Wasla.Worker. Every two seconds it writes what is due into the deliveries (`CourierReportFinisher.RecordDueAsync`), and beside these rounds it tells the platforms, one restaurant's reports after another and up to 20 restaurants at once (`TellDueAsync`), for active Orders businesses whose package is open or was changed in the last day. With every package closed it opens no tenant's database |

**Configuration** (Wasla.Api): `CourierApp:Hosts`, committed as `api.wasla.tr`, and `CourierApp:MinimumVersion`, `1.0.0`. The Api does not start with a host or version it cannot read. A new lowest version needs a restart.

**Migration.** `AddCourierOperations` adds one table to every tenant database and changes none. It must be applied before the new Api and Worker run. Reverting it loses the operations: a repeated step would count again, and reports that wait would be lost, so revert it only with the packages closed. Apply it only with the owner's approval.

**Tests.** `Couriers/CourierStepServiceTests` (rules, SQLite), `Couriers/CourierStepConcurrencySqlServerTests` (one number at once, an undo against two Workers, a search for due reports while one is taken, processes that stop, too many steps at once, and the phone's list, in both read modes), `Couriers/CourierServiceTests` and `Couriers/CourierConcurrencySqlServerTests` (looking at a code, alone and by eight phones at once), `Couriers/CourierAppApiTests` (every address over HTTP: tokens, other couriers and restaurants, hosts, versions, limits, unreadable bodies) and `Couriers/CourierMigrationsSqlServerTests`. The platforms were mocks. No real phone, no real platform and not the public address.
