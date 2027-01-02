import 'dart:io';

import 'package:courier_phone/courier_phone.dart';
import 'package:path/path.dart' as p;
import 'package:sqflite/sqflite.dart';

/// The one file the app keeps on the phone: the waiting steps, the packages and who the phone belongs to. The token is
/// not in it (see `TokenSafe`).
///
/// The page and the background work open it each for itself. SQLite keeps them apart: every change is one transaction
/// that takes the file's write lock at once, and whoever comes second waits.
class CourierDatabase {
  const CourierDatabase._(this._db);

  final Database _db;

  static const schemaVersion = 1;

  /// How long one waits for the other. Each holds the lock for a few milliseconds.
  static const _longestWait = Duration(seconds: 15);

  Future<T> read<T>(Future<T> Function(DatabaseExecutor db) action) => _waiting(() => action(_db));

  /// All of it or nothing, and on the phone's storage when it returns.
  Future<T> write<T>(Future<T> Function(DatabaseExecutor db) action) =>
      _waiting(() => _db.transaction(action, exclusive: true));

  Future<void> close() => _db.close();

  /// Waits here and not inside SQLite. Both users of the file may share one thread of the phone's database code: a wait
  /// inside it would hold up the very commit it waits for.
  static Future<T> _waiting<T>(Future<T> Function() action) async {
    final waited = Stopwatch()..start();
    while (true) {
      try {
        return await action();
      } on DatabaseException catch (failure) {
        // The lock is taken before anything is read or written, so nothing of the action has happened yet.
        final busy = failure.getResultCode() == 5 || '$failure'.contains('database is locked');
        if (!busy || waited.elapsed > _longestWait) rethrow;
        await Future<void>.delayed(const Duration(milliseconds: 15));
      }
    }
  }

  static Future<CourierDatabase> open({DatabaseFactory? factory, String? path}) async {
    final file = path ?? p.join(await CourierPhone.privateFolder(), 'courier.db');
    await Directory(p.dirname(file)).create(recursive: true);
    final db = await _waiting(
      () => (factory ?? databaseFactory).openDatabase(
        file,
        options: OpenDatabaseOptions(
          version: schemaVersion,
          singleInstance: false,
          onConfigure: _configure,
          onCreate: (db, _) async {
            for (final statement in _schema) {
              await db.execute(statement);
            }
          },
          // A waiting step outlives an update of the app, so a new version changes these tables and never starts over.
        ),
      ),
    );
    return CourierDatabase._(db);
  }

  static Future<void> _configure(Database db) async {
    await db.rawQuery('PRAGMA busy_timeout = 20');
    // What is deleted is overwritten, and no log of old pages stays beside the file: a customer's address is gone from
    // the phone once it is gone from the table.
    await db.rawQuery('PRAGMA journal_mode = TRUNCATE');
    await db.rawQuery('PRAGMA secure_delete = ON');
    // A press that was answered with "stored" is there after the battery was pulled out. Apple's ordinary flush stops at
    // the drive's own memory, hence the second line; it means nothing elsewhere.
    await db.execute('PRAGMA synchronous = FULL');
    await db.execute('PRAGMA fullfsync = ON');
  }

  static const _schema = [
    '''CREATE TABLE step(
      seq INTEGER PRIMARY KEY AUTOINCREMENT,
      operation_id TEXT NOT NULL UNIQUE,
      kind TEXT NOT NULL,
      package_ids TEXT NOT NULL,
      reason TEXT,
      recipient TEXT,
      undo_operation_id TEXT,
      pressed_elapsed INTEGER NOT NULL,
      pressed_boot TEXT,
      pressed_server INTEGER,
      may_have_arrived INTEGER NOT NULL DEFAULT 0,
      tries INTEGER NOT NULL DEFAULT 0)''',
    '''CREATE TABLE step_result(
      operation_id TEXT PRIMARY KEY,
      seq INTEGER NOT NULL,
      kind TEXT NOT NULL,
      package_ids TEXT NOT NULL,
      outcome TEXT NOT NULL,
      departures TEXT)''',
    'CREATE TABLE package(id TEXT PRIMARY KEY, place INTEGER NOT NULL, content TEXT NOT NULL)',
    'CREATE TABLE fact(name TEXT PRIMARY KEY, value TEXT NOT NULL)',
  ];
}

/// Single named values in the `fact` table.
extension Facts on DatabaseExecutor {
  Future<String?> fact(String name) async {
    final rows = await query('fact', columns: ['value'], where: 'name = ?', whereArgs: [name]);
    return rows.isEmpty ? null : rows.first['value']! as String;
  }

  Future<void> setFact(String name, String? value) => value == null
      ? delete('fact', where: 'name = ?', whereArgs: [name])
      : insert('fact', {'name': name, 'value': value}, conflictAlgorithm: ConflictAlgorithm.replace);
}
