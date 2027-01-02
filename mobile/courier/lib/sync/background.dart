import 'dart:io';

import 'package:flutter/widgets.dart';
import 'package:workmanager/workmanager.dart';

import '../api/courier_api.dart';
import '../connection/token_safe.dart';
import '../store/courier_database.dart';
import 'sync.dart';

/// Sending and clearing up while the app is closed. The phone decides when it runs: Android within seconds of having
/// internet, an iPhone when it sees fit.
abstract interface class BackgroundWork {
  /// Something waits to be sent.
  Future<void> sendSoon();

  /// From now on, look every quarter of an hour: for a step that got stuck, and for customers that nobody has
  /// confirmed for too long. That second part needs no internet.
  Future<void> keepWatch();

  Future<void> endWatch();
}

class PhoneBackgroundWork implements BackgroundWork {
  const PhoneBackgroundWork();

  static Future<void> initialize() => Workmanager().initialize(runInBackground);

  /// On an iPhone these names also stand in Info.plist and AppDelegate.swift.
  static const _watch = 'tr.wasla.courier.watch';
  static const _send = 'tr.wasla.courier.send';

  @override
  Future<void> sendSoon() => Platform.isIOS
      ? _startWatch(const Duration(minutes: 1))
      : Workmanager().registerOneOffTask(
          _send,
          _send,
          // The open app sends by itself at once. This is for when it is closed before that.
          initialDelay: const Duration(seconds: 10),
          constraints: Constraints(networkType: NetworkType.connected),
          existingWorkPolicy: ExistingWorkPolicy.update,
          backoffPolicy: BackoffPolicy.linear,
          backoffPolicyDelay: const Duration(seconds: 30),
        );

  @override
  Future<void> keepWatch() => _startWatch(const Duration(minutes: 15));

  Future<void> _startWatch(Duration delay) => Workmanager().registerPeriodicTask(
    _watch,
    _watch,
    frequency: const Duration(minutes: 15),
    initialDelay: delay,
    existingWorkPolicy: ExistingPeriodicWorkPolicy.update,
  );

  @override
  Future<void> endWatch() => Workmanager().cancelByUniqueName(_watch);
}

@pragma('vm:entry-point')
void runInBackground() {
  WidgetsFlutterBinding.ensureInitialized();
  Workmanager().executeTask((_, _) async {
    CourierDatabase? db;
    try {
      db = await CourierDatabase.open();
      final sync = Sync(db: db, api: CourierApi(), tokens: const PhoneTokenSafe());
      final result = await sync.run(background: true);
      // False: the phone tries again, later each time.
      return result.end != SyncEnd.again && result.end != SyncEnd.elsewhere && await sync.tokens.retired() == null;
    } on Exception {
      return false;
    } finally {
      await db?.close();
    }
  });
}
