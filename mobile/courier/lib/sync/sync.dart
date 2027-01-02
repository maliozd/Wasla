import 'dart:io';

import 'package:courier_phone/courier_phone.dart';

import '../store/courier_database.dart';

import '../api/courier_api.dart';
import '../connection/connection_store.dart';
import '../connection/token_safe.dart';
import '../journal/journal.dart';
import '../journal/step.dart';
import '../round/courier_package.dart';
import '../round/package_store.dart';
import 'lease.dart';

/// How a round of sending and reading ended.
enum SyncEnd {
  /// Nothing waits, and the packages are fresh.
  done,

  /// Something is left to do. Try again after a while.
  again,

  /// The other one is sending at this moment.
  elsewhere,

  /// The phone is not connected, or the app is too old. What waits stays.
  blocked,
}

class SyncResult {
  const SyncResult(this.end, {this.after, this.reached = false});

  final SyncEnd end;

  /// The server said how long to wait.
  final Duration? after;

  /// The packages were read in this round.
  final bool reached;
}

/// Sends what waits, oldest first and one after another, and reads the packages after every answer. Each rule is from
/// "Repeating a step" and "When the phone is not connected" in docs/orders/courier-app-api.md.
class Sync {
  Sync({
    required CourierDatabase db,
    required this.api,
    required this.tokens,
    this.clock = CourierPhone.clock,
    Lease? lease,
  }) : journal = Journal(db),
       packages = PackageStore(db),
       connection = ConnectionStore(db),
       _lease = lease ?? Lease(db, length: const Patience().longest + const Duration(seconds: 5));

  final CourierApi api;
  final TokenSafe tokens;
  final Future<ClockReading> Function() clock;
  final Journal journal;
  final PackageStore packages;
  final ConnectionStore connection;
  final Lease _lease;

  /// A whole day of tries, every quarter of an hour. Afterwards only opening the app tries again.
  static const backgroundTriesWhileNotConnected = 96;

  Future<SyncResult> run({bool background = false}) async {
    await packages.forgetUnanswered(await clock());
    await _endRetiredToken();
    final token = await tokens.read();
    if (token == null) return const SyncResult(SyncEnd.blocked);
    if (background && !await _worthwhileInBackground()) return const SyncResult(SyncEnd.done);

    if (!await _lease.take(await clock())) return const SyncResult(SyncEnd.elsewhere);
    try {
      return await _run(token);
    } on NoAnswer {
      return const SyncResult(SyncEnd.again);
    } finally {
      await _lease.giveBack();
    }
  }

  Future<bool> _worthwhileInBackground() async {
    final obstacle = await connection.obstacle();
    if (obstacle == Obstacle.notConnected) {
      return await connection.countTryWhileNotConnected() <= backgroundTriesWhileNotConnected;
    }
    return await journal.count() > 0 || await packages.hasCustomers();
  }

  Future<SyncResult> _run(String token) async {
    if (await connection.obstacle() == Obstacle.notConnected || await connection.read() == null) {
      final answer = await _call('GET', '/connection', token);
      if (_blocked(await _standing(answer)) case final result?) return result;
      final body = answer!.body;
      if (!answer.ok || body == null) return _later(answer);
      await connection.save(Connection.fromJson(body));
    }

    var fresh = false;
    var askedForTime = false;
    for (var step = await journal.next(); step != null; step = await journal.next()) {
      // A press from before a restart of the phone: only the server's time can still say how long ago it was.
      final now = await clock();
      if (!askedForTime && step.canTellAfterRestart(now) && step.secondsAgo(now, await journal.anchor()) == null) {
        askedForTime = true;
        final read = await _readForTime(token);
        // Without the time the step goes out all the same, unless the server turned the phone away or asked for a pause.
        if (read != null && (read.end == SyncEnd.blocked || read.after != null)) return read;
        fresh = read == null;
      }

      final answer = await _sendStep(step, token);
      // Taken back a moment before it went out.
      if (answer == null) continue;
      if (_blocked(await _standing(answer)) case final result?) return result;
      switch (answer.status) {
        case >= 200 && < 300:
          await journal.finished(step, Journal.accepted, departures: _departures(answer));
        case HttpStatus.conflict:
          await journal.finished(step, answer.error ?? 'unknown');
        case HttpStatus.badRequest || HttpStatus.requestEntityTooLarge:
          await journal.finished(step, Journal.appFault);
        case HttpStatus.notFound:
          // An address that is missing for a moment answers the same. The step goes only when the packages answer.
          final read = await _read(token);
          if (read != null) return read;
          await journal.finished(step, Journal.notFound);
          fresh = true;
          continue;
        default:
          return _later(answer);
      }
      final read = await _read(token);
      if (read != null) return read;
      fresh = true;
    }
    if (!fresh) {
      final read = await _read(token);
      if (read != null) return read;
    }
    return const SyncResult(SyncEnd.done, reached: true);
  }

  Future<Answer?> _sendStep(Step step, String token) async {
    final now = await clock();
    return _call(
      'POST',
      step.path,
      token,
      body: step.body(pressedSecondsAgo: step.secondsAgo(now, await journal.anchor())),
      slow: step.kind == StepKind.leave,
      report: step.isReport,
      beforeFirstByte: () => journal.sending(step),
    );
  }

  Future<SyncResult?> _readForTime(String token) async {
    try {
      return await _read(token);
    } on NoAnswer {
      return const SyncResult(SyncEnd.again);
    }
  }

  /// Null when the packages were read and stored, otherwise why the round ends here.
  Future<SyncResult?> _read(String token) async {
    final answer = await _call('GET', '/packages', token);
    if (_blocked(await _standing(answer)) case final result?) return result;
    final body = answer!.body;
    if (!answer.ok || body == null || body['packages'] is! List) return _later(answer);
    await packages.replace(CourierRound.fromJson(body), await clock());
    return null;
  }

  Future<Answer?> _call(
    String method,
    String path,
    String token, {
    JsonMap? body,
    bool slow = false,
    bool report = false,
    Future<bool> Function()? beforeFirstByte,
  }) async {
    final before = await clock();
    await _lease.take(before);
    final answer = await api.send(
      method,
      path,
      token: token,
      body: body,
      slow: slow,
      report: report,
      beforeFirstByte: beforeFirstByte,
    );
    // Somebody signed out or used a new code meanwhile: this answer is about a phone that is no longer this one.
    if (await tokens.read() != token) throw const NoAnswer('another token');
    if (answer?.serverTime case final time?) await _rememberServerTime(time, before, await clock());
    return answer;
  }

  Future<void> _rememberServerTime(DateTime time, ClockReading before, ClockReading after) async {
    final boot = after.boot;
    if (boot == null || boot != before.boot) return;
    // The server wrote its time somewhere between the two readings. A long call would make that a wide guess.
    final took = after.elapsedMs - before.elapsedMs;
    final known = (await journal.anchor())?.boot == boot;
    if (took > (known ? 3000 : 10000)) return;
    await journal.setAnchor(
      ServerAnchor(serverMs: time.millisecondsSinceEpoch, elapsedMs: before.elapsedMs + took ~/ 2, boot: boot),
    );
  }

  /// Keeps what stands between the phone and its restaurant, as the last answer told it.
  Future<Obstacle?> _standing(Answer? answer) async {
    if (answer == null) return null;
    if (answer.status == HttpStatus.unauthorized) {
      await packages.forgetCustomers();
      await connection.setObstacle(Obstacle.notConnected);
      return Obstacle.notConnected;
    }
    if (answer.appTooOld) {
      await connection.setObstacle(Obstacle.appTooOld);
      return Obstacle.appTooOld;
    }
    if (answer.ok) await connection.setObstacle(null);
    return null;
  }

  SyncResult? _blocked(Obstacle? obstacle) => obstacle == null ? null : const SyncResult(SyncEnd.blocked);

  SyncResult _later(Answer answer) => SyncResult(SyncEnd.again, after: answer.retryAfter);

  static Map<String, String> _departures(Answer answer) {
    final packages = answer.body?['packages'];
    return {
      if (packages is List)
        for (final item in packages)
          if (item case {'id': final String id, 'result': final String result}) id: result,
    };
  }

  /// Signing out without internet leaves one thing to say: that the phone has ended.
  Future<void> _endRetiredToken() async {
    final token = await tokens.retired();
    if (token == null) return;
    try {
      final answer = await api.send('DELETE', '/connection', token: token);
      if (answer!.ok || answer.status == HttpStatus.unauthorized) await tokens.forgetRetired();
    } on NoAnswer {
      // With the next round.
    }
  }
}
