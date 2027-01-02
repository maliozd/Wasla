import 'dart:convert';

import 'package:courier_phone/courier_phone.dart';
import 'package:uuid/uuid.dart';

import '../round/courier_package.dart';
import '../store/courier_database.dart';
import '../trip/trip.dart';
import 'step.dart';

/// What came of taking a report back.
enum TakeBack {
  /// It had not left the phone: it is gone, and nobody was told.
  neverSent,

  /// It may have arrived: the undo waits like every other step.
  undoWaits,
}

/// The courier's presses, in the order they were made.
///
/// The rules are "Repeating a step" in docs/orders/courier-app-api.md. A press is in this file, flushed to the phone's
/// storage, before anything else happens with it; it leaves the file only with the server's final answer. Both are one
/// transaction each, so an app or a phone that stops at any moment finds a press either waiting or finished.
class Journal {
  const Journal(this._db);

  final CourierDatabase _db;
  CourierDatabase get db => _db;

  static const _uuid = Uuid();

  /// The courier does not take a package. A second press for the same package is the first one again.
  Future<String> refuse(String packageId, {required String reason, required ClockReading pressed}) =>
      _press(pressed, StepKind.refuse, [packageId], reason: reason, sameAs: {StepKind.refuse, StepKind.leave});

  /// Leaves with the packages. When one of them waits to leave already, this is that press again.
  Future<String> leave(List<String> packageIds, {required ClockReading pressed}) =>
      _press(pressed, StepKind.leave, packageIds, sameAs: {StepKind.leave});

  Future<String> delivered(String packageId, {required String? recipient, required ClockReading pressed}) =>
      _press(pressed, StepKind.delivered, [packageId], recipient: recipient, sameAs: _reports);

  Future<String> undelivered(String packageId, {required String reason, required ClockReading pressed}) =>
      _press(pressed, StepKind.undelivered, [packageId], reason: reason, sameAs: _reports);

  static const _reports = {StepKind.delivered, StepKind.undelivered};

  /// Takes the report [operationId] about [packageId] back.
  Future<TakeBack> takeBack(String packageId, {required String operationId, required ClockReading pressed}) =>
      _db.write((txn) {
        final dropped = txn.change('DELETE FROM step WHERE operation_id = ? AND may_have_arrived = 0', [operationId]);
        if (dropped > 0) return TakeBack.neverSent;

        final again = txn.select('SELECT seq FROM step WHERE undo_operation_id = ?', [operationId]);
        if (again.isEmpty) {
          _insert(txn, pressed, StepKind.undo, [packageId], undoOperationId: operationId);
        }
        return TakeBack.undoWaits;
      });

  /// Every waiting step, in the order of the presses.
  Future<List<Step>> waiting() => _db.read(stepsOf);

  static List<Step> stepsOf(Tables db) => [for (final row in _steps(db)) _step(row)];

  static List<Map<String, Object?>> _steps(Tables db) => db.select('SELECT * FROM step ORDER BY seq');

  Future<int> count() => _db.read((db) => db.select('SELECT COUNT(*) AS n FROM step').single['n']! as int);

  /// The step to send now: the oldest one, except that an undo goes before the report it takes back. The server lets an
  /// undo that overtakes its report win, while a report sent first would count once its ten seconds passed without
  /// internet for the undo.
  Future<Step?> next() async {
    final steps = await waiting();
    if (steps.isEmpty) return null;
    final first = steps.first;
    return steps.where((step) => step.undoOperationId == first.operationId).firstOrNull ?? first;
  }

  /// Written before the first byte goes out. False when the step is gone: it was taken back a moment ago.
  Future<bool> sending(Step step) async =>
      await _db.write(
        (txn) => txn.change('UPDATE step SET may_have_arrived = 1, tries = tries + 1 WHERE seq = ?', [step.seq]),
      ) >
      0;

  /// The server's final answer. The step is deleted and what it came to is kept for the screen, both or neither.
  Future<void> finished(Step step, String outcome, {Map<String, String> departures = const {}}) => _db.write((txn) {
    if (txn.change('DELETE FROM step WHERE seq = ?', [step.seq]) == 0) return;
    // An answer of "not found" comes after the packages were read, every other one before.
    if (outcome != notFound) {
      final press = Press(
        operationId: step.operationId,
        kind: step.kind,
        packageIds: step.packageIds,
        recipient: step.recipient,
        reason: step.reason,
        undoOperationId: step.undoOperationId,
        outcome: outcome,
        departures: departures,
      );
      txn.setFact(_answered, jsonEncode([...answeredOf(txn), press]));
    }
    if (step.undoOperationId case final report?) {
      // The undo is decided, so the report has nothing left to say: it never counts, or it has counted already.
      txn.change('DELETE FROM step WHERE operation_id = ?', [report]);
    }
    final plain = outcome == accepted && departures.values.every((result) => result == 'left');
    if (!plain) {
      txn.put('step_result', {
        'operation_id': step.operationId,
        'seq': step.seq,
        'kind': step.kind.name,
        'package_ids': jsonEncode(step.packageIds),
        'outcome': outcome,
        'departures': departures.isEmpty ? null : jsonEncode(departures),
      });
    }
  });

  static const accepted = 'accepted';
  static const notFound = 'not_found';
  static const appFault = 'app_fault';

  static const _answered = 'answered';

  /// Presses with a final answer that came after the packages were last read. Until the next list they say more than it.
  static List<Press> answeredOf(Tables db) => switch (db.fact(_answered)) {
    final text? => [for (final item in jsonDecode(text) as List<Object?>) Press.fromJson(item! as JsonMap)],
    null => const [],
  };

  /// The packages were read.
  static void forgetAnswered(Tables txn) => txn.setFact(_answered, null);

  /// What the courier has not seen yet, oldest first.
  Future<List<StepResult>> results() => _db.read(resultsOf);

  static List<StepResult> resultsOf(Tables db) => [
    for (final row in db.select('SELECT * FROM step_result ORDER BY seq'))
      StepResult(
        operationId: row['operation_id']! as String,
        kind: StepKind.values.byName(row['kind']! as String),
        packageIds: _list(row['package_ids']),
        outcome: row['outcome']! as String,
        departures: row['departures'] == null
            ? const {}
            : (jsonDecode(row['departures']! as String) as Map<String, Object?>).cast<String, String>(),
      ),
  ];

  /// The courier has seen it.
  Future<void> seen(String operationId) =>
      _db.write((txn) => txn.change('DELETE FROM step_result WHERE operation_id = ?', [operationId]));

  /// Remembers the server's time, so that a press before a restart of the phone still has its moment after it.
  Future<void> setAnchor(ServerAnchor anchor) => _db.write(
    (txn) => txn.setFact(
      'server_anchor',
      jsonEncode({'serverMs': anchor.serverMs, 'elapsedMs': anchor.elapsedMs, 'boot': anchor.boot}),
    ),
  );

  Future<ServerAnchor?> anchor() => _db.read(_readAnchor);

  static ServerAnchor? _readAnchor(Tables db) {
    final text = db.fact('server_anchor');
    if (text == null) return null;
    final json = jsonDecode(text) as Map<String, Object?>;
    return ServerAnchor(
      serverMs: json['serverMs']! as int,
      elapsedMs: json['elapsedMs']! as int,
      boot: json['boot']! as String,
    );
  }

  Future<String> _press(
    ClockReading pressed,
    StepKind kind,
    List<String> packageIds, {
    required Set<StepKind> sameAs,
    String? reason,
    String? recipient,
  }) => _db.write((txn) {
    final steps = [for (final row in _steps(txn)) _step(row)];
    final takenBack = {for (final step in steps) ?step.undoOperationId};
    for (final step in steps) {
      if (sameAs.contains(step.kind) &&
          !takenBack.contains(step.operationId) &&
          step.packageIds.any(packageIds.contains)) {
        return step.operationId;
      }
    }
    return _insert(txn, pressed, kind, packageIds, reason: reason, recipient: recipient);
  });

  static String _insert(
    Tables txn,
    ClockReading pressed,
    StepKind kind,
    List<String> packageIds, {
    String? reason,
    String? recipient,
    String? undoOperationId,
  }) {
    final operationId = _uuid.v4();
    final anchor = _readAnchor(txn);
    txn.put('step', {
      'operation_id': operationId,
      'kind': kind.name,
      'package_ids': jsonEncode(packageIds),
      'reason': reason,
      'recipient': recipient,
      'undo_operation_id': undoOperationId,
      'pressed_elapsed': pressed.elapsedMs,
      'pressed_boot': pressed.boot,
      'pressed_server': anchor?.serverMsAt(pressed),
    });
    return operationId;
  }

  static Step _step(Map<String, Object?> row) => Step(
    seq: row['seq']! as int,
    operationId: row['operation_id']! as String,
    kind: StepKind.values.byName(row['kind']! as String),
    packageIds: _list(row['package_ids']),
    reason: row['reason'] as String?,
    recipient: row['recipient'] as String?,
    undoOperationId: row['undo_operation_id'] as String?,
    pressedElapsedMs: row['pressed_elapsed']! as int,
    pressedBoot: row['pressed_boot'] as String?,
    pressedServerMs: row['pressed_server'] as int?,
    mayHaveArrived: row['may_have_arrived'] == 1,
    tries: row['tries']! as int,
  );

  static List<String> _list(Object? json) => (jsonDecode(json! as String) as List<Object?>).cast<String>();
}
