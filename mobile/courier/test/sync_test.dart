import 'package:courier/api/courier_api.dart';
import 'package:courier/connection/connection_store.dart';
import 'package:courier/journal/journal.dart';
import 'package:courier/sync/lease.dart';
import 'package:courier/sync/sync.dart';
import 'package:flutter_test/flutter_test.dart';

import 'support/phone.dart';
import 'support/server.dart';

void main() {
  late TestPhone phone;
  late TestServer server;
  late Sync sync;

  Future<Sync> startApp({int process = 1}) async {
    final db = await phone.startApp();
    return Sync(
      db: db,
      api: CourierApi(
        base: server.address,
        patience: const Patience(answer: Duration(milliseconds: 400), slowAnswer: Duration(milliseconds: 800)),
      ),
      tokens: phone.tokens,
      clock: phone.clock,
      lease: Lease(db, length: const Duration(seconds: 90), processId: process),
    );
  }

  Future<String> deliver([String id = 'a']) => sync.journal.delivered(id, recipient: 'customer', pressed: phone.now);

  setUp(() async {
    phone = await TestPhone.create();
    server = await TestServer.start();
    phone.tokens.token = server.token;
    sync = await startApp();
  });
  tearDown(() async {
    await server.stop();
    await phone.dispose();
  });

  group('a press counts exactly once', () {
    test('made without internet, with the app closed and the phone restarted before it was sent', () async {
      await sync.run();
      final address = server.address;
      await server.stop();
      phone.wait(const Duration(minutes: 3));
      final number = await deliver();
      expect((await sync.run()).end, SyncEnd.again);
      expect((await sync.journal.waiting()).single.mayHaveArrived, isFalse, reason: 'there was no connection');

      phone.restart();
      server = await TestServer.start();
      expect(server.address, isNot(address));
      server.time = server.time.add(const Duration(minutes: 10));
      sync = await startApp(process: 2);
      expect((await sync.run(background: true)).end, SyncEnd.done);

      expect(server.counted.keys, [number]);
      expect(server.counted[number]!['pressedSecondsAgo'], 7 * 60);
      expect(await sync.journal.count(), 0);
      await sync.run();
      expect(server.requests.where((request) => request.startsWith('POST')), hasLength(1));
    });

    test('although the answer was lost and the app was closed', () async {
      await sync.run();
      final number = await deliver();
      server.mishaps.add(Mishap.answerLost);
      expect((await sync.run()).end, SyncEnd.again);
      expect(server.counted, hasLength(1));

      sync = await startApp(process: 2);
      phone.wait(const Duration(minutes: 2));
      expect((await sync.run()).end, SyncEnd.done);

      final sent = server.bodies.where((body) => body != null).toList();
      expect([for (final body in sent) body!['operationId']], [number, number]);
      expect(sent.last!['pressedSecondsAgo'], 120);
      expect(server.counted, hasLength(1));
      expect(await sync.journal.count(), 0);
    });

    test('although the request was lost', () async {
      await sync.run();
      await deliver();
      server.mishaps.add(Mishap.requestLost);

      expect((await sync.run()).end, SyncEnd.again);
      expect((await sync.run()).end, SyncEnd.done);

      expect(server.counted, hasLength(1));
    });

    test('although the answer took too long', () async {
      await sync.run();
      await deliver();
      server.beforeAnswer = (_) => Future<void>.delayed(const Duration(milliseconds: 600));
      expect((await sync.run()).end, SyncEnd.again);
      server.beforeAnswer = null;

      expect((await sync.run()).end, SyncEnd.done);
      expect(server.counted, hasLength(1));
    });
  });

  group('how long ago a press was, after a restart of the phone,', () {
    // Pressed five minutes before the phone is on again and sends.
    Future<Map<String, Object?>> sentAfter(Future<void> Function() restart) async {
      final number = await deliver();
      await restart();
      server.time = server.time.add(const Duration(minutes: 5));
      sync = await startApp(process: 2);
      expect((await sync.run()).end, SyncEnd.done);
      expect(server.counted.keys, [number]);
      return server.counted[number]!;
    }

    test('does not come from the phone\'s clock, however wrong it is', () async {
      phone.setWallClock(const Duration(days: -400));
      await sync.run();
      final sent = await sentAfter(() async {
        phone
          ..restart()
          ..setWallClock(const Duration(days: 900));
      });
      expect(sent['pressedSecondsAgo'], 5 * 60);
    });

    test('is right after two restarts, also when the app ran between them', () async {
      await sync.run();
      final address = server.forced;
      final sent = await sentAfter(() async {
        phone.restart();
        sync = await startApp(process: 3);
        address[''] = (502, '');
        expect((await sync.run()).end, SyncEnd.again);
        address.clear();
        phone.restart();
      });
      expect(sent['pressedSecondsAgo'], 5 * 60);
    });

    test('is left out when the server\'s time was not known at the press', () async {
      final sent = await sentAfter(() async => phone.restart());
      expect(sent, isNot(contains('pressedSecondsAgo')));
    });

    test('is left out when no time comes after the restart, and the step does not wait for it', () async {
      await sync.run();
      server.forced['GET /packages'] = (500, '');
      final number = await deliver();
      phone.restart();
      sync = await startApp(process: 2);

      await sync.run();

      expect(server.counted.keys, [number]);
      expect(server.counted[number], isNot(contains('pressedSecondsAgo')));
    });

    test('is left out when that question gets no answer at all, and the step goes out', () async {
      await sync.run();
      final number = await deliver();
      phone.restart();
      sync = await startApp(process: 2);
      server.mishaps.add(Mishap.requestLost);

      await sync.run();

      expect(server.counted.keys, [number]);
      expect(server.counted[number], isNot(contains('pressedSecondsAgo')));
    });

    test('waits when the server asks for a pause', () async {
      await sync.run();
      await deliver();
      phone.restart();
      sync = await startApp(process: 2);
      server.forced['GET /packages'] = (429, '');
      server.headers['Retry-After'] = '20';

      expect((await sync.run()).after, const Duration(seconds: 20));
      expect(server.counted, isEmpty);
    });

    test('is left out when it would be less than nothing', () async {
      await sync.run();
      final number = await deliver();
      phone.restart();
      server.time = server.time.subtract(const Duration(hours: 1));
      sync = await startApp(process: 2);

      expect((await sync.run()).end, SyncEnd.done);

      expect(server.counted[number], isNot(contains('pressedSecondsAgo')));
    });

    test('is left out when the phone does not say which start this is', () async {
      await sync.run();
      phone.tellsBoot = false;
      final sent = await sentAfter(() async => phone.restart());
      expect(sent, isNot(contains('pressedSecondsAgo')));
    });
  });

  test('steps are sent in the order of the presses, and the packages are read after each', () async {
    await sync.journal.leave(['a', 'b'], pressed: phone.now);
    await deliver('b');
    await deliver();

    await sync.run();

    expect(server.requests, [
      'GET /connection',
      'POST /trips',
      'GET /packages',
      'POST /packages/b/delivered',
      'GET /packages',
      'POST /packages/a/delivered',
      'GET /packages',
    ]);
  });

  for (final status in [500, 502, 503, 429, 403, 302]) {
    test('a $status keeps the step and its number', () async {
      await sync.run();
      final number = await deliver();
      server
        ..forced['POST /packages'] = (status, '<html>nginx</html>')
        ..headers['Retry-After'] = '7';

      final result = await sync.run();

      expect(result.end, SyncEnd.again);
      expect(result.after, const Duration(seconds: 7));
      expect((await sync.journal.waiting()).single.operationId, number);
    });
  }

  for (final (status, body, outcome) in [
    (409, '{"error":"state_changed"}', 'state_changed'),
    (409, '{"error":"something_new"}', 'something_new'),
    (400, '{"error":"invalid_request"}', Journal.appFault),
    (413, '<html>nginx</html>', Journal.appFault),
    (404, '{"error":"not_found"}', Journal.notFound),
  ]) {
    test('a $status is final: $outcome', () async {
      await sync.run();
      await deliver();
      server.forced['POST /packages'] = (status, body);

      expect((await sync.run()).end, SyncEnd.done);

      expect(await sync.journal.count(), 0);
      expect((await sync.journal.results()).single.outcome, outcome);
    });
  }

  test('a 404 of the whole address ends no step', () async {
    await sync.run();
    await deliver();
    server.forced[''] = (404, '<html>nginx</html>');

    for (final _ in [1, 2]) {
      expect((await sync.run()).end, SyncEnd.again);
    }

    expect(await sync.journal.count(), 1);
  });

  test('an undo does not wait behind the report whose answer is missing', () async {
    await sync.run();
    final number = await deliver();
    server.beforeAnswer = (request) async {
      if (!request.endsWith('/delivered')) return;
      server.beforeAnswer = null;
      await sync.journal.takeBack('a', operationId: number, pressed: phone.now);
      sync.api.stopWaitingForReport();
      await Future<void>.delayed(const Duration(milliseconds: 50));
    };

    expect((await sync.run()).end, SyncEnd.again);
    server.requests.clear();
    expect((await sync.run()).end, SyncEnd.done);

    expect(server.requests, ['POST /packages/a/undo', 'GET /packages']);
    expect(await sync.journal.count(), 0);
  });

  group('not connected any more', () {
    test('deletes the customers at once, keeps the steps, and goes on by itself', () async {
      await sync.run();
      final number = await deliver();
      server.token = 'closed for ten minutes';

      expect((await sync.run()).end, SyncEnd.blocked);
      expect(await sync.packages.hasCustomers(), isFalse);
      expect((await sync.packages.read()).packages, hasLength(2));
      expect(await sync.connection.obstacle(), Obstacle.notConnected);
      expect(await sync.journal.count(), 1);
      expect(phone.tokens.token, isNotNull);

      server.token = phone.tokens.token!;
      expect((await sync.run(background: true)).end, SyncEnd.done);
      expect(await sync.connection.obstacle(), isNull);
      expect(server.counted.keys, [number]);
      expect(await sync.packages.hasCustomers(), isTrue);
    });

    test('is tried in the background for a day, and then only when the app is opened', () async {
      await sync.run();
      server.token = 'other';
      await sync.run();
      server.requests.clear();

      // A day of tries, but for the last one.
      final db = await phone.startApp();
      await db.write((txn) => txn.setFact('tries_while_not_connected', '95'));
      for (final _ in [1, 2, 3]) {
        await sync.run(background: true);
      }
      expect(server.requests, hasLength(1));
      await sync.run();
      expect(server.requests, hasLength(2));
    });
  });

  test('an app that is too old keeps its steps', () async {
    await sync.run();
    await deliver();
    server.forced[''] = (403, '{"error":"app_too_old","minimumVersion":"2.0.0"}');

    expect((await sync.run()).end, SyncEnd.blocked);
    expect(await sync.connection.obstacle(), Obstacle.appTooOld);
    expect(await sync.journal.count(), 1);

    server.forced.clear();
    expect((await sync.run()).end, SyncEnd.done);
    expect(await sync.connection.obstacle(), isNull);
  });

  test('signing out without internet tells Wasla later', () async {
    await phone.tokens.retire();
    server.mishaps.add(Mishap.requestLost);
    await sync.run();
    expect(phone.tokens.old, isNotNull);

    await sync.run();
    expect(phone.tokens.old, isNull);
    expect(server.token, 'ended');
    await sync.run();
    expect(server.requests, ['DELETE /connection', 'DELETE /connection']);
  });

  group('only one sends at a time', () {
    test('the page waits while the background work sends', () async {
      await sync.run();
      await deliver();
      final other = await startApp();

      final results = await Future.wait([sync.run(), other.run()]);

      expect({for (final result in results) result.end}, {SyncEnd.done, SyncEnd.elsewhere});
      expect(server.requests.where((request) => request.startsWith('POST')), hasLength(1));
    });

    test('a stopped app holds up nobody', () async {
      await sync.run();
      final stopped = Lease(await phone.startApp(), length: const Duration(seconds: 90), processId: 7);
      expect(await stopped.take(phone.now), isTrue);

      expect((await sync.run()).end, SyncEnd.done);
    });

    test('one that has gone silent holds up the other for a minute and a half at most', () async {
      await sync.run();
      final silent = Lease(await phone.startApp(), length: const Duration(seconds: 90), processId: 1);
      await silent.take(phone.now);

      expect((await sync.run()).end, SyncEnd.elsewhere);
      phone.wait(const Duration(seconds: 91));
      expect((await sync.run()).end, SyncEnd.done);
    });
  });

  test('with nothing to do the background work asks nobody', () async {
    server.packages = [];
    await sync.run();
    server.requests.clear();

    expect((await sync.run(background: true)).end, SyncEnd.done);
    expect(server.requests, isEmpty);
  });
}
