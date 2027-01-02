---
paths:
  - "mobile/courier/**"
---

# Courier phone app rules

Detail for the couriers' phone app (Wasla Kurye), a Flutter app for Android and iPhone.

- `docs/orders/courier-app-api.md` owns what the phone sends, stores and deletes. The app follows it; a gap in it is reported, not worked around.
- The app reads and builds nothing outside `mobile/courier`, and nothing outside reads it. CI relies on that: a change inside the folder runs only the app's own jobs (`docs/operations/testing.md`, Job selection).
- No key, key store, provisioning profile, password or real restaurant or customer data. The repository is public; examples and tests use invented data.
- Every text is in the four languages, Turkish, English, Arabic (right to left) and Russian. None is written in the code.
- Before you hand over a change, run `tool/check.sh`: formatting, analysis and every test. A skipped test fails.
- Pin every package to an exact version and commit `pubspec.lock`.
