# Wasla Kurye, the phone app

The app of a restaurant's own couriers, for Android and iPhone from one Flutter code base (WAS-431). It is not in any store, and the courier package is closed for every business, so no phone can connect to a real restaurant.

- What the phone calls, stores and deletes: [the courier app's API](../../docs/orders/courier-app-api.md).
- Couriers, their codes and the restaurant's screens: [couriers](../../docs/orders/couriers.md).

## Build and check

Flutter 3.47.7, the version in `pubspec.yaml`; `tool/install-flutter.sh` pins it by its commit for CI. Android needs Java 17 and the Android SDK, the iPhone app needs a Mac with Xcode.

```bash
tool/check.sh                             # formatting, analysis and every test
flutter build apk --release               # Android, signed with this computer's debug key: for trials only
flutter build ios --release --no-codesign # iPhone, not signed: proves that it builds
```

CI runs the same commands: `courier-android` on Linux and `courier-ios` on macOS ([testing](../../docs/operations/testing.md#continuous-integration)).

## Names

`tr.wasla.courier` is the proposed permanent name of the app in both stores. It cannot change after the first upload; the owner decides before that.
