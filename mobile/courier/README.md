# Wasla Kurye, the phone app

The app of a restaurant's own couriers, for Android and iPhone from one Flutter code base (WAS-431). It is not in any store, and the courier package is closed for every business, so no phone can connect to a real restaurant.

- What the phone calls, stores and deletes: [the courier app's API](../../docs/orders/courier-app-api.md).
- What the app keeps, when it sends and when it deletes: [the courier app on the phone](../../docs/orders/courier-app.md).
- Couriers, their codes and the restaurant's screens: [couriers](../../docs/orders/couriers.md).

## Build and check

Flutter 3.47.7, the version in `pubspec.yaml`; `tool/install-flutter.sh` pins it by its commit for CI. Android needs Java 17 and the Android SDK, the iPhone app needs a Mac with Xcode.

```bash
tool/check.sh                             # formatting, analysis and every test
flutter build apk --release               # Android, signed with this computer's debug key: for trials only
flutter build ios --release --no-codesign # iPhone, not signed: proves that it builds
```

CI runs the same commands: `courier-android` on Linux and `courier-ios` on macOS ([testing](../../docs/operations/testing.md#continuous-integration)).

## Where things are

| Folder | What |
| --- | --- |
| `lib/store`, `lib/journal`, `lib/round`, `lib/connection` | The file on the phone: waiting steps, packages, who the phone belongs to; the token's protected place |
| `lib/api`, `lib/sync` | The calls, and what is sent when |
| `lib/trip` | What the courier sees, worked out from the list and the presses |
| `lib/ui`, `lib/screens`, `lib/l10n` | Colours, letters, plates; the screens; the four languages |
| `courier_phone` | A small plugin: the running clock, the number of the phone's start, the folder that no backup contains |
| `tool` | Helpers, never part of the app |

`lib/l10n/*.dart` is written from the `.arb` files by `flutter pub get` and is not in git.

## Try and look

```bash
# Every screen as a picture, day and night. Arabic and Russian need a phone's own letters.
flutter test tool/pictures/screens.dart --dart-define=PICTURES=<folder>
# The app's icons, after a change of design/app_icon.svg
flutter test tool/pictures/app_icon.dart
# The app alone, with a server inside the phone that knows an invented trip. The code is 418 207, and the bar on top
# makes things go wrong.
flutter build apk -t tool/trial/main.dart --dart-define=COURIER_API=http://127.0.0.1:59459
# The ordinary app against a Wasla.Api on this computer, for an emulator. Flight mode cuts it off.
flutter build apk --dart-define=COURIER_API=http://10.0.2.2:59451
```

The ordinary app talks to `https://api.wasla.tr`, or to the address in `COURIER_API`.

## Names

`tr.wasla.courier` is the proposed permanent name of the app in both stores. It cannot change after the first upload; the owner decides before that.
