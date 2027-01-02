import 'dart:async';

import 'package:courier/api/courier_api.dart';
import 'package:courier/connection/connection_store.dart';
import 'package:courier/sync/background.dart';
import 'package:courier/sync/session.dart';
import 'package:courier/sync/sync.dart';
import 'package:flutter_test/flutter_test.dart';

import 'support/phone.dart';
import 'support/server.dart';

class QuietBackground implements BackgroundWork {
  final calls = <String>[];

  @override
  Future<void> sendSoon() async => calls.add('sendSoon');

  @override
  Future<void> keepWatch() async => calls.add('keepWatch');

  @override
  Future<void> endWatch() async => calls.add('endWatch');
}

void main() {
  late TestPhone phone;
  late TestServer server;
  late QuietBackground background;
  late Sync sync;
  late Session session;

  Future<Session> startApp({bool iPhone = false}) async {
    sync = Sync(
      db: await phone.startApp(),
      api: CourierApi(base: server.address),
      tokens: phone.tokens,
      clock: phone.clock,
    );
    final session = Session(sync, background, keepsTokenAfterRemoval: iPhone);
    await session.start();
    return session;
  }

  Future<void> connect() async {
    server.codes['418207'] = 'token-2';
    await session.connect(await session.lookAt('418207'));
    await session.refresh();
  }

  setUp(() async {
    phone = await TestPhone.create();
    server = await TestServer.start();
    background = QuietBackground();
    session = await startApp();
  });
  tearDown(() async {
    session.closed();
    await session.refresh();
    await server.stop();
    await phone.dispose();
  });

  test('looking at a code changes nothing, connecting keeps the token out of the file', () async {
    server.codes['418207'] = 'a-very-secret-token';
    final owner = await session.lookAt('418207');
    expect(owner.restaurantName, 'Kurgu Ocakbaşı');
    expect(session.signedIn, isFalse);
    expect(server.codes, hasLength(1));

    await session.connect(owner);
    await session.refresh();

    expect(session.signedIn, isTrue);
    expect(session.connection!.restaurantPhone, '0324 000 00 00');
    expect(session.round.packages, hasLength(2));
    expect(background.calls, ['keepWatch']);
    expect(phone.tokens.token, 'a-very-secret-token');
    expect(String.fromCharCodes(phone.file.readAsBytesSync()), isNot(contains('a-very-secret-token')));
  });

  test('each refusal of a code has its own answer', () async {
    Future<CodeFailure> failure() async {
      try {
        await session.lookAt('000000');
      } on CodeRefused catch (refused) {
        return refused.failure;
      }
      fail('not refused');
    }

    expect(await failure(), CodeFailure.invalid);
    for (final (status, body, expected) in [
      (429, '{"error":"too_many_typed_codes"}', CodeFailure.tooManyTyped),
      (429, '<html>nginx</html>', CodeFailure.tooMany),
      (403, '{"error":"app_too_old"}', CodeFailure.appTooOld),
      (502, '<html>nginx</html>', CodeFailure.noAnswer),
    ]) {
      server.forced[''] = (status, body);
      expect(await failure(), expected, reason: '$status $body');
    }
    server.forced.clear();
    server.mishaps.add(Mishap.requestLost);
    expect(await failure(), CodeFailure.noAnswer);
  });

  test('a press is on the phone before it is sent, and wakes the background work', () async {
    await connect();
    await session.delivered('a', recipient: 'customer');
    expect(background.calls.last, 'sendSoon');
    await session.refresh();
    expect(server.counted, hasLength(1));
    expect(session.waiting, 0);
  });

  test('a new code keeps what waits, and sends it with the new token', () async {
    await connect();
    server.forced['POST /packages'] = (502, '');
    await session.delivered('a');
    await session.refresh();
    expect(session.waiting, 1);
    server
      ..forced.clear()
      ..token = 'nobody';
    await session.refresh();
    expect(session.obstacle, Obstacle.notConnected);

    server.codes['111111'] = 'token-3';
    await session.connect(await session.lookAt('111111'));
    await session.refresh();

    expect(session.obstacle, isNull);
    expect(server.counted, hasLength(1));
    expect(session.waiting, 0);
  });

  group('signing out', () {
    test('without internet deletes everything at once and tells Wasla later', () async {
      await connect();
      server.forced[''] = (502, '');
      await session.delivered('a');
      await session.refresh();

      await session.signOut();
      await session.refresh();

      expect(session.signedIn, isFalse);
      expect(session.waiting, 0);
      expect(session.connection, isNull);
      expect(session.round.packages, isEmpty);
      expect(phone.tokens.token, isNull);
      expect(phone.tokens.old, 'token-2');
      expect(background.calls, containsAllInOrder(['sendSoon', 'endWatch']));
      final file = String.fromCharCodes(phone.file.readAsBytesSync());
      for (final word in ['Deneme Soka', '0850 000 00 00', 'Kurgu Ocak', 'Okan']) {
        expect(file, isNot(contains(word)));
      }

      server.forced.clear();
      await session.refresh();
      expect(server.token, 'ended');
      expect(phone.tokens.old, isNull);
    });

    test('while an answer is on its way does not bring the packages back', () async {
      await connect();
      final arrived = Completer<void>();
      final answer = Completer<void>();
      server.beforeAnswer = (_) {
        server.beforeAnswer = null;
        arrived.complete();
        return answer.future;
      };
      unawaited(session.refresh());
      await arrived.future;

      await session.signOut();
      answer.complete();
      await session.refresh();

      expect((await sync.packages.read()).packages, isEmpty);
      expect(session.signedIn, isFalse);
    });

    test('is finished at the next start when the app was stopped in between', () async {
      await connect();
      await sync.connection.startSigningOut();

      session = await startApp();

      expect(session.signedIn, isFalse);
      expect(session.round.packages, isEmpty);
    });
  });

  test('an iPhone that kept the secret of a removed app is not connected', () async {
    phone.tokens.token = 'of the removed app';
    await phone.dispose();
    final tokens = phone.tokens;
    phone = await TestPhone.create();
    phone.tokens.token = tokens.token;
    session = await startApp(iPhone: true);
    expect(session.signedIn, isFalse);

    await connect();
    session = await startApp(iPhone: true);
    expect(session.signedIn, isTrue);
  });

  test('pauses grow, and never are shorter than the server asks for', () {
    Duration pause(SyncEnd end, int failures, [Duration? after]) =>
        Session.pauseAfter(SyncResult(end, after: after), failures);

    expect([for (var i = 1; i < 7; i++) pause(SyncEnd.again, i).inSeconds], [2, 4, 8, 15, 30, 30]);
    expect(pause(SyncEnd.blocked, 50), const Duration(minutes: 15));
    expect(pause(SyncEnd.done, 0), const Duration(seconds: 15));
    expect(pause(SyncEnd.again, 1, const Duration(seconds: 40)), const Duration(seconds: 40));
  });
}
