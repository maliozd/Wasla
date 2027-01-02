import '../journal/journal.dart';
import '../round/courier_package.dart';
import '../round/package_store.dart';
import '../store/courier_database.dart';
import 'trip.dart';
import 'trip_notes.dart';

/// Everything a trip is drawn from, read at one moment: a press and the list of packages are never of two different ones.
class TripStore {
  const TripStore(this._db);

  final CourierDatabase _db;

  Future<(CourierRound, TripView, int waiting)> read({required bool offline}) => _db.read((db) {
    final round = PackageStore.roundOf(db);
    final waiting = Journal.stepsOf(db);
    final trip = TripView.of(
      round: round,
      notes: PackageStore.notesOf(db) ?? const TripNotes(),
      presses: [...Journal.answeredOf(db), for (final step in waiting) Press.waiting(step)],
      results: Journal.resultsOf(db),
      offline: offline,
    );
    return (round, trip, waiting.length);
  });

  Future<void> change(TripNotes Function(TripNotes notes) change) =>
      _db.write((txn) => PackageStore.setNotes(txn, change(PackageStore.notesOf(txn) ?? const TripNotes())));

  /// The courier has read it.
  Future<void> acknowledge(Notice notice) => _db.write((txn) {
    final notes = PackageStore.notesOf(txn) ?? const TripNotes();
    PackageStore.setNotes(
      txn,
      notes.copyWith(
        told: {...notes.told, ...notice.packages},
        gone: {...notes.gone}..removeWhere((id, _) => notice.packages.contains(id)),
        // It was handed over before the courier could know. Nothing of it comes back to the restaurant.
        closed: notice is StoppedNotice && notice.reported && notice.stop.state != StopState.undelivered
            ? {...notes.closed, ...notice.packages}
            : null,
      ),
    );
    _seen(txn, notice.results);
  });

  Future<void> seen(Set<String> results) => _db.write((txn) => _seen(txn, results));

  static void _seen(Tables txn, Set<String> results) {
    for (final operationId in results) {
      txn.change('DELETE FROM step_result WHERE operation_id = ?', [operationId]);
    }
  }
}
