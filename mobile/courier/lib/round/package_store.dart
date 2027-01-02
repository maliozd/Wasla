import 'dart:convert';

import 'package:courier_phone/courier_phone.dart';

import '../journal/journal.dart';
import '../journal/step.dart';
import '../store/courier_database.dart';
import '../trip/trip_notes.dart';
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

  Future<void> replace(CourierRound round, ClockReading readAt) => _db.write((txn) {
    setNotes(txn, _notesAfter(txn, round));
    Journal.forgetAnswered(txn);
    txn.change('DELETE FROM package');
    for (final (place, package) in round.packages.indexed) {
      txn.put('package', {
        'id': package.id,
        'place': place,
        'content': jsonEncode((package.held ? package : package.withoutCustomer()).toJson()),
      });
    }
    txn.setFact('trip', round.trip == null ? null : jsonEncode(round.trip));
    txn.setFact(
      'packages_read',
      jsonEncode({'elapsedMs': readAt.elapsedMs, 'boot': readAt.boot, 'wallMs': readAt.wallMs}),
    );
  });

  static const _notes = 'trip_notes';

  /// Null: no list was read since the phone was connected.
  static TripNotes? notesOf(Tables db) => switch (db.fact(_notes)) {
    final text? => TripNotes.fromJson(text),
    null => null,
  };

  static void setNotes(Tables txn, TripNotes? notes) => txn.setFact(_notes, notes?.toJson());

  static TripNotes _notesAfter(Tables txn, CourierRound round) {
    final listed = {for (final package in round.packages) package.id};
    final notes = notesOf(txn);
    if (notes == null) {
      // A phone that was connected just now did not see this trip. What ended on it is not news.
      final ended = {
        for (final package in round.packages)
          if (!package.held) package.id,
      };
      return TripNotes(told: ended, closed: ended);
    }
    final refused = {
      for (final press in Journal.answeredOf(txn))
        if (press.kind == StepKind.refuse) ...press.packageIds,
      for (final step in Journal.stepsOf(txn))
        if (step.kind == StepKind.refuse) ...step.packageIds,
    };
    return notes
        .only(listed)
        .copyWith(
          gone: {
            ...notes.gone,
            for (final package in roundOf(txn).packages)
              if (package.state == 'given' && !listed.contains(package.id) && !refused.contains(package.id))
                package.id: package.number,
          }..removeWhere((id, _) => listed.contains(id)),
        );
  }

  /// The phone has another restaurant or another courier now.
  Future<void> clear() => _db.write((txn) {
    txn.change('DELETE FROM package');
    setNotes(txn, null);
    Journal.forgetAnswered(txn);
    txn.setFact('trip', null);
    txn.setFact('packages_read', null);
  });

  /// In one transaction, so that the trip and the packages are of the same answer.
  Future<CourierRound> read() => _db.read(roundOf);

  static CourierRound roundOf(Tables txn) {
    final trip = txn.fact('trip');
    return CourierRound(
      trip: trip == null ? null : Trip.fromJson(jsonDecode(trip) as JsonMap),
      packages: [
        for (final row in txn.select('SELECT content FROM package ORDER BY place'))
          CourierPackage.fromJson(jsonDecode(row['content']! as String) as JsonMap),
      ],
    );
  }

  /// When the list was last read, by the phone's ordinary clock: only to be shown. Null when it never was.
  Future<DateTime?> readAt() async {
    final read = await _lastRead();
    return read == null ? null : DateTime.fromMillisecondsSinceEpoch(read['wallMs']! as int);
  }

  Future<bool> hasCustomers() async => (await read()).packages.any((package) => package.customer != null);

  /// Keeps the numbers and the states, and nothing of a customer.
  Future<void> forgetCustomers() => _db.write((txn) {
    for (final row in txn.select('SELECT content FROM package')) {
      final package = CourierPackage.fromJson(jsonDecode(row['content']! as String) as JsonMap);
      txn.change('UPDATE package SET content = ? WHERE id = ?', [
        jsonEncode(package.withoutCustomer().toJson()),
        package.id,
      ]);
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
