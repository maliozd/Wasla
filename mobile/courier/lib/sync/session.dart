import 'dart:async';
import 'dart:io';

import 'package:courier_phone/courier_phone.dart';
import 'package:flutter/foundation.dart';

import '../api/courier_api.dart';
import '../connection/connection_store.dart';
import '../journal/journal.dart';
import '../round/courier_package.dart';
import 'background.dart';
import 'sync.dart';

/// Whose code it is, before the courier says "connect".
class CodeOwner {
  const CodeOwner({required this.code, required this.courierName, required this.restaurantName});

  final String code;
  final String courierName;
  final String restaurantName;
}

enum CodeFailure {
  /// Wrong, used, replaced or too old. The server does not say which.
  invalid,

  /// Too many wrong digits. Scanning still works.
  tooManyTyped,

  /// Too many tries from this network.
  tooMany,
  noAnswer,
  appTooOld,
}

class CodeRefused implements Exception {
  const CodeRefused(this.failure);

  final CodeFailure failure;
}

/// What the screens show, and what they can ask for. While the app is open it also decides when to send and read again.
class Session extends ChangeNotifier {
  Session(this._sync, this._background, {bool? keepsTokenAfterRemoval})
    : _keepsTokenAfterRemoval = keepsTokenAfterRemoval ?? Platform.isIOS;

  final Sync _sync;
  final BackgroundWork _background;
  final bool _keepsTokenAfterRemoval;

  /// False until the phone's own storage was read.
  bool started = false;
  bool signedIn = false;
  Connection? connection;
  Obstacle? obstacle;
  CourierRound round = CourierRound.empty;

  /// Null: no list was ever read for this courier.
  DateTime? readAt;

  /// The list was read since the app was opened.
  bool readNow = false;

  /// The last try to read the list had no answer.
  bool failed = false;

  /// How many steps are still on the phone.
  int waiting = 0;

  Timer? _timer;
  Future<void>? _running;
  var _again = false;
  var _open = false;
  var _failures = 0;

  Future<void> start() async {
    if (await _sync.connection.firstStart() && _keepsTokenAfterRemoval) await _sync.tokens.retire();
    if (await _sync.connection.isSigningOut()) await _finishSigningOut();
    await _sync.packages.forgetUnanswered(await _sync.clock());
    await _show();
    started = true;
    notifyListeners();
  }

  /// The app is on the screen.
  void opened() {
    _open = true;
    _failures = 0;
    unawaited(refresh());
  }

  /// The app is no longer on the screen. What still waits is the background work's now.
  void closed() {
    _open = false;
    _timer?.cancel();
  }

  /// Sends and reads now. Ends when that is done, whatever came of it.
  Future<void> refresh() {
    _timer?.cancel();
    if (_running case final running?) {
      _again = true;
      return running;
    }
    return _running = _rounds().whenComplete(() => _running = null);
  }

  /// The courier asks for it, so the screen shows that something happens.
  Future<void> retry() {
    failed = false;
    notifyListeners();
    return refresh();
  }

  Future<void> _rounds() async {
    SyncResult result;
    do {
      _again = false;
      try {
        result = await _sync.run();
      } on Exception {
        // The phone's own storage did not answer. What waits is still in it.
        result = const SyncResult(SyncEnd.again);
      }
      _failures = result.end == SyncEnd.done ? 0 : _failures + 1;
      failed = result.end == SyncEnd.again;
      readNow = readNow || result.reached;
      await _show();
      notifyListeners();
    } while (_again);
    if (_open && signedIn) _timer = Timer(pauseAfter(result, _failures), refresh);
  }

  @visibleForTesting
  static Duration pauseAfter(SyncResult result, int failures) {
    Duration growing(List<int> seconds) => Duration(seconds: seconds[(failures - 1).clamp(0, seconds.length - 1)]);
    final pause = switch (result.end) {
      SyncEnd.done => const Duration(seconds: 15),
      SyncEnd.elsewhere => const Duration(seconds: 1),
      SyncEnd.again => growing(const [2, 4, 8, 15, 30]),
      SyncEnd.blocked => growing(const [15, 30, 60, 120, 300, 900]),
    };
    final after = result.after;
    return after != null && after > pause ? after : pause;
  }

  Future<void> _show() async {
    signedIn = await _sync.tokens.read() != null;
    connection = await _sync.connection.read();
    obstacle = await _sync.connection.obstacle();
    round = await _sync.packages.read();
    readAt = await _sync.packages.readAt();
    waiting = await _sync.journal.count();
  }

  // Connecting

  /// Whose the code is. Nothing changes, here or there.
  Future<CodeOwner> lookAt(String code) async {
    final body = await _ask('/connection/preview', code);
    if (body case {'courier': {'name': final String courier}, 'restaurant': {'name': final String restaurant}}) {
      return CodeOwner(code: code, courierName: courier, restaurantName: restaurant);
    }
    throw const CodeRefused(CodeFailure.noAnswer);
  }

  Future<void> connect(CodeOwner owner) async {
    final body = await _ask('/connection', owner.code);
    final token = body?['token'];
    if (token is! String) throw const CodeRefused(CodeFailure.noAnswer);
    // Steps that still wait stay and go out with the new token: for the same courier they count, for another one the
    // server does not know them and they are deleted.
    await _sync.tokens.save(token);
    await _stopRunning();
    await _sync.packages.clear();
    await _sync.connection.save(Connection.fromJson(body!));
    failed = false;
    readNow = false;
    _failures = 0;
    await _show();
    notifyListeners();
    await _background.keepWatch();
    unawaited(refresh());
  }

  Future<JsonMap?> _ask(String path, String code) async {
    final Answer answer;
    try {
      answer = (await _sync.api.send('POST', path, body: {'code': code}))!;
    } on NoAnswer {
      throw const CodeRefused(CodeFailure.noAnswer);
    }
    if (answer.ok) return answer.body;
    throw CodeRefused(switch (answer.status) {
      HttpStatus.conflict || HttpStatus.badRequest || HttpStatus.requestEntityTooLarge => CodeFailure.invalid,
      HttpStatus.tooManyRequests =>
        answer.error == 'too_many_typed_codes' ? CodeFailure.tooManyTyped : CodeFailure.tooMany,
      _ => answer.appTooOld ? CodeFailure.appTooOld : CodeFailure.noAnswer,
    });
  }

  /// Everything of this phone is deleted at once, also without internet. Wasla is told as soon as there is some.
  Future<void> signOut() async {
    await _sync.connection.startSigningOut();
    await _finishSigningOut();
    failed = false;
    await _show();
    notifyListeners();
    unawaited(refresh());
  }

  Future<void> _finishSigningOut() async {
    await _sync.tokens.retire();
    await _stopRunning();
    await _sync.connection.forgetEverything();
    await _background.sendSoon();
    await _background.endWatch();
  }

  /// An answer that is still on its way must not bring back what is being deleted.
  Future<void> _stopRunning() async {
    _timer?.cancel();
    _again = false;
    _sync.api.stop();
    await _running;
    _timer?.cancel();
  }

  /// Not connected, and the packages are back at the restaurant: the phone forgets their numbers too.
  Future<void> packagesLeft() async {
    await _sync.packages.clear();
    await _show();
    notifyListeners();
  }

  // Steps

  Future<void> refuse(String packageId, {required String reason}) =>
      _pressed((journal, now) => journal.refuse(packageId, reason: reason, pressed: now));

  Future<void> leave(List<String> packageIds) => _pressed((journal, now) => journal.leave(packageIds, pressed: now));

  Future<void> delivered(String packageId, {String? recipient}) =>
      _pressed((journal, now) => journal.delivered(packageId, recipient: recipient, pressed: now));

  Future<void> undelivered(String packageId, {required String reason}) =>
      _pressed((journal, now) => journal.undelivered(packageId, reason: reason, pressed: now));

  /// The number of the report about a package that can still be taken back: one that waits here, or the one that the
  /// server has.
  Future<String?> lastReport(String packageId) async {
    for (final step in (await _sync.journal.waiting()).reversed) {
      if (step.packageIds.contains(packageId)) return step.isReport ? step.operationId : null;
    }
    return round.packages.where((package) => package.id == packageId).firstOrNull?.report?.operationId;
  }

  Future<void> takeBack(String packageId, {required String operationId}) => _pressed((journal, now) async {
    if (await journal.takeBack(packageId, operationId: operationId, pressed: now) == TakeBack.undoWaits) {
      _sync.api.stopWaitingForReport();
    }
  });

  /// Returns when the press is on the phone's storage. Sending is not waited for.
  Future<void> _pressed(Future<void> Function(Journal journal, ClockReading now) press) async {
    await press(_sync.journal, await _sync.clock());
    waiting = await _sync.journal.count();
    notifyListeners();
    unawaited(_background.sendSoon());
    _failures = 0;
    unawaited(refresh());
  }

  @override
  void dispose() {
    closed();
    super.dispose();
  }
}
