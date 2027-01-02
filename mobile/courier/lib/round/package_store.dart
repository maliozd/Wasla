import 'dart:convert';

import 'package:courier_phone/courier_phone.dart';

import '../store/courier_database.dart';
import 'courier_package.dart';

/// The last list of packages the server sent, for a start without internet.
///
/// The one place on the phone with anything of a customer. The whole list is replaced by every answer, so a package that
/// ended or is no longer in the list loses its customer with the next answer. Two more things delete them without one:
/// the phone is not connected any more, or nobody has answered for [longestUnanswered].
class PackageStore {
  const PackageStore(this._db);

  final CourierDatabase _db;

  /// Nobody delivers for so long without internet. A phone that lies in a drawer forgets the addresses by itself.
  static const longestUnanswered = Duration(hours: 12);

  Future<void> replace(CourierRound round, ClockReading readAt) => _db.write((txn) async {
    await txn.delete('package');
    for (final (place, package) in round.packages.indexed) {
      await txn.insert('package', {
        'id': package.id,
        'place': place,
        'content': jsonEncode((package.held ? package : package.withoutCustomer()).toJson()),
      });
    }
    await txn.setFact('trip', round.trip == null ? null : jsonEncode(round.trip));
    await txn.setFact(
      'packages_read',
      jsonEncode({'elapsedMs': readAt.elapsedMs, 'boot': readAt.boot, 'wallMs': readAt.wallMs}),
    );
  });

  /// The phone has another restaurant or another courier now.
  Future<void> clear() => _db.write((txn) async {
    await txn.delete('package');
    await txn.setFact('trip', null);
    await txn.setFact('packages_read', null);
  });

  /// In one transaction, so that the trip and the packages are of the same answer.
  Future<CourierRound> read() => _db.write((txn) async {
    final trip = await txn.fact('trip');
    return CourierRound(
      trip: trip == null ? null : Trip.fromJson(jsonDecode(trip) as JsonMap),
      packages: [
        for (final row in await txn.query('package', orderBy: 'place'))
          CourierPackage.fromJson(jsonDecode(row['content']! as String) as JsonMap),
      ],
    );
  });

  /// When the list was last read, by the phone's ordinary clock: only to be shown. Null when it never was.
  Future<DateTime?> readAt() async {
    final read = await _lastRead();
    return read == null ? null : DateTime.fromMillisecondsSinceEpoch(read['wallMs']! as int);
  }

  Future<bool> hasCustomers() async => (await read()).packages.any((package) => package.customer != null);

  /// Keeps the numbers and the states, and nothing of a customer.
  Future<void> forgetCustomers() => _db.write((txn) async {
    for (final row in await txn.query('package')) {
      final package = CourierPackage.fromJson(jsonDecode(row['content']! as String) as JsonMap);
      await txn.update(
        'package',
        {'content': jsonEncode(package.withoutCustomer().toJson())},
        where: 'id = ?',
        whereArgs: [package.id],
      );
    }
  });

  /// True when the customers were deleted because nobody has answered for too long.
  Future<bool> forgetUnanswered(ClockReading now) async {
    final read = await _lastRead();
    if (read == null || !await hasCustomers()) return false;
    final since = now.since(elapsedMs: read['elapsedMs']! as int, boot: read['boot'] as String?);
    // After a restart only the ordinary clock is left. When it is wrong, an address is deleted too early or too late; the
    // next answer brings back what the courier still has.
    final age = since ?? [now.elapsedMs, now.wallMs - (read['wallMs']! as int)].reduce((a, b) => a > b ? a : b);
    if (age < longestUnanswered.inMilliseconds) return false;
    await forgetCustomers();
    return true;
  }

  Future<JsonMap?> _lastRead() async {
    final text = await _db.read((db) => db.fact('packages_read'));
    return text == null ? null : jsonDecode(text) as JsonMap;
  }
}
