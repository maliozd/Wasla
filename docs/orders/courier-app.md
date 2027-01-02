# The courier app on the phone

**Owns:** what the phone app in `mobile/courier` keeps, when it sends and when it deletes (WAS-432), and what the courier sees from a new package to the end of the trip (WAS-433).

**Does not own:** the calls and the meaning of their answers ([courier-app-api.md](courier-app-api.md)), the delivery rules ([lifecycle.md](lifecycle.md#courier-deliveries-was-373)), the build, the checks and the folder's working rules ([../../mobile/courier/README.md](../../mobile/courier/README.md), `.claude/rules/courier-app.md`).

**Status:** a phone connects with a code and a trip can be run from start to end. Notifications, photos, the map and the location, earlier deliveries and taking a package by its number are later parts (WAS-435 and after). No courier has it, and no store.

## What is on the phone

| Where | What | Until |
| --- | --- | --- |
| The protected storage (Android Keystore, iPhone Keychain, "after first unlock, this device only") | The token | Signing out, or a new code |
| `courier.db`, table `step` | The waiting steps: ids, fixed choices, the running counter at the press. Nothing of a customer | The server's final answer |
| `step_result` | What a step came to, when the list of packages does not say it | The courier has seen it |
| `package` | The last list of packages, with the customers of those the courier holds | See [below](#customers) |
| `fact` | The courier's and the restaurant's name, phone and address, the last server time, how the app is set | Signing out. How the app is set stays |
| `fact`, `trip_notes` | What only the phone knows of a trip, see [below](#what-only-the-phone-knows): ids, order numbers and times | The package leaves the list |
| `fact`, `answered` | Steps that were answered after the packages were last read | The next list |

- The file is in a folder that no backup contains (`noBackupFilesDir`; on iOS marked as excluded), and the app allows neither a backup nor a transfer to another phone. An iPhone keeps the Keychain when an app is deleted, so the first start with a new file throws an older token away.
- What is deleted is overwritten (`secure_delete`), and no log of old pages stays beside the file (`journal_mode = TRUNCATE`). Flash storage may still hold old blocks below the file system, encrypted like everything else on the phone.
- No log line has an address, a name, a token or a body.

## A press

1. It is written to `step` with its operation number and flushed to the storage (`synchronous = FULL`, on iOS `fullfsync`). Only then does the screen go on.
2. It is marked as "may have arrived" when there is a connection and before the first byte goes out. A press without internet therefore never gets the mark, and taking it back is only deleting it.
3. The final answer deletes it, in one transaction with its result.

An app or phone that stops anywhere finds the step waiting or finished, never half. A step that waits is sent again with its number, and the server counts a number once.

- **Order.** Oldest first, one after another; the packages are read after each. An undo goes before the report it takes back, because the server lets it win, and a report sent first would count once its ten seconds passed without internet. Taking back a report that is on its way stops waiting for its answer.
- **Twice the same.** A second press for the same package is the first one again.
- **404.** The step is deleted only when `GET /packages` answers: an address that is missing for a moment gives the same status.
- **Pauses.** With the app open: 2, 4, 8, 15, then 30 seconds; not connected: 15 seconds up to 15 minutes; never shorter than `Retry-After`. Opening the app, and every press, try at once.
- **Closed.** Android starts a task as soon as there is a network, at the earliest ten seconds after the press, and again after 30 seconds, one minute and so on. Beside it one runs every quarter of an hour. An iPhone runs it when it sees fit, and not at all after the courier swiped the app away: then the step goes out when the app is opened.
- **After a restart.** The storage opens with the first unlock, so a restarted phone sends nothing while it still waits for its first PIN.
- **One sender.** The open page and the background task take turns through a lease in the file. That keeps the order; that a step counts once does not rest on it.

### How long ago

`pressedSecondsAgo` comes from the running counter and the number of the phone's start (`BOOT_COUNT`; on iOS the kernel's `bootsessionuuid`). After a restart the counter says nothing. The app then works it out from the server's own time, when it knew that before the press and after the restart: every answer with a `serverTime` that came within three seconds sets it (ten for the first one). The phone's ordinary clock is never used.

After a restart the app reads the packages once before the first such report, for that time. The step does not wait for it: without an answer it goes out without the field, unless the server turned the phone away or asked for a pause. The field is also left out when one of the two times is missing, when the phone does not say which start it is, or when the result is less than zero. Whether iOS tells its starts apart as expected has to be seen on a real iPhone (WAS-434).

### Two at the file

The page and the background task open `courier.db` each for itself, on Android in one process. Every access is one transaction that takes the file at once and runs through without a pause. Android ends the background task at any moment, for one when the internet goes; a transaction that could wait in the middle would then stay open and lock the page out for as long as the app runs. For this the app uses the `sqlite3` package with its own SQLite, and not `sqflite`: there every line of a transaction is a message to another thread. Who finds the file taken tries again every 15 ms, for up to 15 seconds, while the page stays alive.

A file that cannot be read any more is begun anew. The courier then needs a new code, and steps that waited in it are lost.

## The trip

`TripView` (`lib/trip/trip.dart`) works out what the courier sees, and the screens are drawn from it alone. It lays the steps that wait, and the ones answered since the last list, over the server's packages. So a press shows at once, the screen is the same after a restart, and it does not fall back when a step arrived but the list after it did not.

| Phase | When | Screen |
| --- | --- | --- |
| Waiting | Nothing to do | Where the next address will be |
| Offered | A package the courier has not answered | One at a time: take it, or say why not |
| Given | Every package at the restaurant is taken | The stops, then comparing the numbers with the receipts |
| Departing | "I'm leaving" has no answer yet | The same screen, "Sending" |
| Road | On the way | The stop, with the road and the door as its two faces |
| Over | Every stop has ended | What goes back to the restaurant: packages and cash |

- **Without internet** a departure that waits holds nobody up: the courier goes on as on the way.
- **An address that came as one text** is the ordinary case. It is shown whole, never split, and its stop is called by its place ("2.").
- **Leaving is asked,** because the platform hears it and nobody can take it back. Delivering is not asked twice: it can be taken back.
- **Taking back** is offered for nine seconds from the press, counted on the phone. The server counts ten from the arrival, so it never closes earlier. After that the card is gone; an undo that was still too late is said.
- **The end of the trip** adds up the cash and the card payments of every delivered package of the trip, whoever closed the order, and names the orders. A package without an amount is named apart. Its button takes no press for three seconds, because it stands where "Delivered" was.
- **New packages** during a trip are one line at the top. They are asked about afterwards.

### What only the phone knows

"I take it", the order of the stops, which messages were read, when a customer was called, that the trip was finished at the restaurant, and the number of a package that was given and then left the list. The server has no call for any of them (see [courier-app-api.md](courier-app-api.md)). A phone that connects in the middle of a trip takes what has already ended as read.

### Messages

One at a time, each once. A message closes what was open above it and takes no press in its first second.

| What happened | What the courier reads |
| --- | --- |
| Cancelled, or taken back by the restaurant, on the way | The whole screen: do not go there, the package comes back. After a report of their own: call the restaurant if it was handed over |
| Closed as delivered by somebody else | When it was closed, and that there is nothing to do |
| The platform refused the departure | Each package's own result. Try again, or leave it; then the restaurant gets `platform_refused` |
| The platform did not answer | Take the package. Wasla does not send it twice |
| `busy`, `not_possible` | Not now: try again or leave it. Nothing is reported |
| `state_changed`, `not_found` at the departure | No longer theirs; give the package back if they have it |
| An undo that came too late, a report that was not accepted | That it did not count |
| A given package left the list | One line for 30 seconds. The server does not say whether it was cancelled or taken back, so neither does the app |

### Directions and calls

Directions open in Google Maps, in Yandex Navigator when it is installed, or in Apple Maps on an iPhone, by the point when the platform sent one and otherwise by the text. The courier can keep one app for always. A call shows the platform's code first and is handed to the phone's own dialler. Without the customer's number the button calls the restaurant.

## Customers

The name, phone, address, note and cash are deleted

- with the answer in which the package is no longer `given` or `on_the_way`, or is missing;
- on a 401, at once;
- when signing out or using a new code;
- when nobody has answered for 12 hours, also with the app closed. That is stricter than the contract: a phone in a drawer forgets by itself. After a restart of the phone this one rule uses the ordinary clock.

A package in a state the app does not know is kept without its customer.

## Not connected

On a 401 the token and the steps stay. The app asks `GET /connection` again, in the background for a day (96 tries), and afterwards when it is opened. The screen says that the connection is gone "right now", because a 401 does not say why. It keeps the numbers of the packages on the way, so that they get back to the restaurant.

**Signing out** deletes everything at once, also without internet, and first says how many steps would be lost. Without internet the token moves to a second place, is used for nothing but `DELETE /connection`, and goes when that is answered.

## Connecting

- A QR code that does not begin with `WASLA-KURYE:` is not sent anywhere.
- The names are shown first; "Connect" is a second press. An address of the restaurant is not shown there, because the server sends it only afterwards.

## Languages and looks

Turkish, English, Arabic and Russian in `lib/l10n/*.arb`; any other phone gets Turkish. An address keeps the direction of its own letters, also on an Arabic screen. Day and night follow the phone unless the courier chooses. Figtree and Barlow Semi Condensed have no Arabic or Cyrillic letters: there the phone's own font writes.

## Tests

`test/journal_test.dart`, `sync_test.dart`, `session_test.dart` and `package_store_test.dart` run on a real SQLite file and against an HTTP server on the same computer that behaves like the contract; the last one searches the bytes of the file for the customer. `trip_test.dart` checks what the courier sees for each mixture of list, steps and answers, and `trip_screens_test.dart` presses through the trip. `screens_test.dart` opens every screen in four languages, on a small phone and in double text size. They replace no phone, no Android or iOS storage and no Wasla.Api. What was tried with those stands in the pull request.
