import 'dart:async';

import 'package:courier/api/courier_api.dart';
import 'package:courier/connection/connection_store.dart';
import 'package:courier/sync/background.dart';
import 'package:courier/sync/session.dart';
import 'package:courier/sync/sync.dart';
import 'package:courier/trip/trip.dart';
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

  group('a trip', () {
    List<String> states() => [for (final stop in session.trip.stops) '${stop.id} ${stop.state.name}'];

    setUp(() => server.plays = true);

    test('from the new packages to the restaurant', () async {
      await connect();
      expect((session.trip.phase, session.trip.offered!.id), (TripPhase.offered, 'a'));
      await session.take('a');
      await session.take('b');
      expect(session.trip.phase, TripPhase.given);

      await session.leave(['b', 'a']);
      expect(session.trip.phase, TripPhase.departing);
      await session.refresh();
      expect(states(), ['b onTheWay', 'a onTheWay']);

      await session.delivered('b', recipient: 'customer');
      expect(states(), ['b delivered', 'a onTheWay']);
      expect(session.freshReport!.stop.id, 'b');
      await session.refresh();
      expect(states(), ['b delivered', 'a onTheWay']);

      await session.takeBack('b', operationId: session.freshReport!.operationId);
      expect(states(), ['b onTheWay', 'a onTheWay']);
      await session.refresh();
      expect(states(), ['b onTheWay', 'a onTheWay']);

      await session.delivered('b', recipient: 'customer');
      await session.undelivered('a', reason: 'customer_unreachable');
      await session.refresh();
      expect(session.trip.phase, TripPhase.over);
      expect(session.trip.comingBack.single.id, 'a');
      await session.closeTrip();
      expect(session.trip.phase, TripPhase.waiting);
      expect(server.counted, hasLength(5));
    });

    test('goes on when the packages cannot be read after a step', () async {
      await connect();
      await session.leave(['a', 'b']);
      await session.refresh();
      server.forced['GET /packages'] = (500, '');

      await session.delivered('a', recipient: 'customer');
      await session.refresh();

      expect(session.waiting, 0, reason: 'the report arrived');
      expect(states(), ['a delivered', 'b onTheWay']);
    });

    test('without internet is the same after the app was closed', () async {
      await connect();
      server.forced[''] = (502, '');
      await session.refresh();
      await session.leave(['a', 'b']);
      await session.delivered('a', recipient: 'left_at_door');
      await session.refresh();
      session.closed();

      session = await startApp();
      await session.refresh();
      expect(states(), ['a delivered', 'b leaving']);
      expect((session.trip.phase, session.trip.current!.id), (TripPhase.road, 'b'));
      expect(server.counted, isEmpty);

      server.forced.clear();
      await session.refresh();
      expect(states(), ['a delivered', 'b onTheWay']);
      expect([for (final step in server.counted.values) step['path']], ['/trips', '/packages/a/delivered']);
    });

    test('a package that is taken back before leaving is said, one the courier refused is not', () async {
      await connect();
      await session.refuse('a', reason: 'vehicle_problem');
      server.packages = [];
      await session.refresh();
      expect(session.trip.notes.gone.keys, ['b']);

      await session.acknowledgeGone();
      await session.refresh();
      expect(session.trip.notes.gone, isEmpty);
    });

    test('that ended before this phone was connected is no news', () async {
      server.packages = [testPackage('a', state: 'on_the_way'), testPackage('b', state: 'on_the_way')];
      server
        ..end('a', 'cancelled', by: 'platform')
        ..end('b', 'delivered', by: 'courier');
      await connect();
      expect(session.trip.phase, TripPhase.waiting);
      expect(session.trip.notices, isEmpty);
    });

    test('a message is read once', () async {
      await connect();
      server.departures['b'] = 'platform_refused';
      await session.leave(['a', 'b']);
      await session.refresh();
      expect(session.trip.notices.single, isA<DepartureNotice>());

      await session.acknowledge(session.trip.notices.single);
      await session.refresh();
      expect(session.trip.notices, isEmpty);
      expect(session.trip.given.single.id, 'b');
    });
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
