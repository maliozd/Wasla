import 'dart:io';

import 'package:courier/connection/token_safe.dart';
import 'package:courier/store/courier_database.dart';
import 'package:courier_phone/courier_phone.dart';
import 'package:path/path.dart' as p;
import 'package:sqflite_common_ffi/sqflite_ffi.dart';

/// A phone for the tests: a real SQLite file in a folder of its own, and clocks that the test moves.
class TestPhone {
  TestPhone._(this.folder);

  static Future<TestPhone> create() async {
    sqfliteFfiInit();
    return TestPhone._(await Directory.systemTemp.createTemp('courier_test'));
  }

  final Directory folder;
  final tokens = MemoryTokenSafe();
  final _open = <CourierDatabase>[];

  var _elapsed = const Duration(hours: 1);
  var _boot = 1;
  var _wall = DateTime.utc(2027, 1, 2, 17);

  /// False: the phone does not say which start its counter belongs to.
  var tellsBoot = true;

  File get file => File(p.join(folder.path, 'courier.db'));

  /// The app starts. An earlier start is not closed, as when the phone stops the app.
  Future<CourierDatabase> startApp() async {
    final db = await CourierDatabase.open(factory: databaseFactoryFfi, path: file.path);
    _open.add(db);
    return db;
  }

  Future<ClockReading> clock() async => now;

  ClockReading get now => ClockReading(
    elapsedMs: _elapsed.inMilliseconds,
    boot: tellsBoot ? '$_boot' : null,
    wallMs: _wall.millisecondsSinceEpoch,
  );

  void wait(Duration time) {
    _elapsed += time;
    _wall = _wall.add(time);
  }

  void setWallClock(Duration by) => _wall = _wall.add(by);

  void restart({Duration off = const Duration(minutes: 1)}) {
    _boot++;
    _elapsed = const Duration(seconds: 20);
    _wall = _wall.add(off);
  }

  Future<void> dispose() async {
    for (final db in _open) {
      await db.close();
    }
    await folder.delete(recursive: true);
  }
}

class MemoryTokenSafe implements TokenSafe {
  String? token;
  String? old;

  @override
  Future<String?> read() async => token;

  @override
  Future<void> save(String token) async => this.token = token;

  @override
  Future<void> retire() async {
    if (token == null) return;
    old = token;
    token = null;
  }

  @override
  Future<String?> retired() async => old;

  @override
  Future<void> forgetRetired() async => old = null;
}
