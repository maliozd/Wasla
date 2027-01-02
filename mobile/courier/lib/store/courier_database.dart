import 'dart:io';

import 'package:courier_phone/courier_phone.dart';
import 'package:path/path.dart' as p;
import 'package:sqlite3/sqlite3.dart';

/// The one file the app keeps on the phone: the waiting steps, the packages and who the phone belongs to. The token is
/// not in it (see `TokenSafe`).
///
/// The page and the background work open it each for itself. Every access is one transaction that runs through without a
/// pause: no `await` can stand in it. The phone may end the background work at any moment, when the internet goes for
/// one; what it was doing with the file is then done or undone, and never left open with everybody else locked out.
/// It runs on the page's own thread, for the few milliseconds that the storage takes.
class CourierDatabase {
  const CourierDatabase._(this._db);

  final Database _db;

  static const schemaVersion = 1;

  /// How long one waits for the other.
  static const _longestWait = Duration(seconds: 15);

  Future<T> read<T>(T Function(Tables tables) action) => write(action);

  /// All of it or nothing, and on the phone's storage when it returns.
  Future<T> write<T>(T Function(Tables tables) action) => _waiting(() => _transaction(_db, action));

  void close() => _db.close();

  static T _transaction<T>(Database db, T Function(Tables tables) action) {
    // Takes the file for itself at once, so nothing after this line meets a lock.
    db.execute('BEGIN EXCLUSIVE');
    try {
      final result = action(Tables._(db));
      if (result is Future) throw StateError('A transaction cannot wait for anything.');
      db.execute('COMMIT');
      return result;
    } catch (_) {
      if (!db.autocommit) db.execute('ROLLBACK');
      rethrow;
    }
  }

  /// SQLite answers at once when the other one has the file. Waiting is done here, where the page goes on meanwhile.
  static Future<T> _waiting<T>(T Function() action) async {
    final waited = Stopwatch()..start();
    while (true) {
      try {
        return action();
      } on SqliteException catch (failure) {
        if (failure.resultCode != SqlError.SQLITE_BUSY || waited.elapsed > _longestWait) rethrow;
        await Future<void>.delayed(const Duration(milliseconds: 15));
      }
    }
  }

  static Future<CourierDatabase> open({String? path}) async {
    final file = path ?? p.join(await CourierPhone.privateFolder(), 'courier.db');
    await Directory(p.dirname(file)).create(recursive: true);
    try {
      return await _waiting(() => _open(file));
    } on SqliteException catch (failure) {
      if (failure.resultCode != SqlError.SQLITE_CORRUPT && failure.resultCode != SqlError.SQLITE_NOTADB) rethrow;
      // Nothing can be read from it any more. An app that never opens again would be worse than a new code.
      for (final part in ['$file-journal', file]) {
        if (File(part).existsSync()) File(part).deleteSync();
      }
      return _waiting(() => _open(file));
    }
  }

  static CourierDatabase _open(String file) {
    final db = sqlite3.open(file);
    try {
      db.execute('PRAGMA busy_timeout = 0');
      // What is deleted is overwritten, and no log of old pages stays beside the file: a customer's address is gone
      // from the phone once it is gone from the table.
      db.execute('PRAGMA journal_mode = TRUNCATE');
      db.execute('PRAGMA secure_delete = ON');
      // A press that was answered with "stored" is there after the battery was pulled out. Apple's ordinary flush stops
      // at the drive's own memory, hence the second line; it means nothing elsewhere.
      db.execute('PRAGMA synchronous = FULL');
      db.execute('PRAGMA fullfsync = ON');
      _transaction(db, (_) {
        if (db.userVersion == schemaVersion) return;
        // A waiting step outlives an update of the app, so a new version changes these tables and never starts over.
        _schema.forEach(db.execute);
        db.userVersion = schemaVersion;
      });
      return CourierDatabase._(db);
    } catch (_) {
      db.close();
      rethrow;
    }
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

/// The tables, inside one transaction.
class Tables {
  const Tables._(this._db);

  final Database _db;

  List<Map<String, Object?>> select(String sql, [List<Object?> values = const []]) => _db.select(sql, values);

  /// Returns how many rows it changed.
  int change(String sql, [List<Object?> values = const []]) {
    _db.execute(sql, values);
    return _db.updatedRows;
  }

  /// Takes the place of a row with the same key.
  void put(String table, Map<String, Object?> row) => change(
    'INSERT OR REPLACE INTO $table(${row.keys.join(', ')}) VALUES (${List.filled(row.length, '?').join(', ')})',
    [...row.values],
  );

  /// Single named values in the `fact` table.
  String? fact(String name) => select('SELECT value FROM fact WHERE name = ?', [name]).firstOrNull?['value'] as String?;

  void setFact(String name, String? value) =>
      value == null ? change('DELETE FROM fact WHERE name = ?', [name]) : put('fact', {'name': name, 'value': value});
}
