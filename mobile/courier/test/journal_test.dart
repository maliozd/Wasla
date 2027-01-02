import 'package:courier/journal/journal.dart';
import 'package:courier/journal/step.dart';
import 'package:flutter_test/flutter_test.dart';

import 'support/phone.dart';

void main() {
  late TestPhone phone;
  late Journal journal;

  setUp(() async {
    phone = await TestPhone.create();
    journal = Journal(await phone.startApp());
  });
  tearDown(() => phone.dispose());

  test('a press is there, with its number, when the app starts again without having been closed', () async {
    final number = await journal.delivered('a', recipient: 'customer', pressed: phone.now);
    phone.restart();

    final afterwards = Journal(await phone.startApp());

    final step = (await afterwards.waiting()).single;
    expect(step.operationId, number);
    expect(step.kind, StepKind.delivered);
    expect(step.packageIds, ['a']);
    expect(step.recipient, 'customer');
    expect(step.mayHaveArrived, isFalse);
  });

  test('steps come in the order of the presses', () async {
    await journal.leave(['a', 'b'], pressed: phone.now);
    await journal.delivered('b', recipient: null, pressed: phone.now);
    await journal.undelivered('a', reason: 'customer_unreachable', pressed: phone.now);

    expect(
      [for (final step in await journal.waiting()) step.kind],
      [StepKind.leave, StepKind.delivered, StepKind.undelivered],
    );
  });

  test('a second press for the same package is the first one again', () async {
    final first = await journal.delivered('a', recipient: 'customer', pressed: phone.now);
    final again = await journal.delivered('a', recipient: 'customer', pressed: phone.now);
    final other = await journal.undelivered('a', reason: 'address_not_found', pressed: phone.now);

    expect({first, again, other}, hasLength(1));
    expect(await journal.count(), 1);
  });

  test('two presses at the same moment, from the page and from elsewhere, are one', () async {
    final elsewhere = Journal(await phone.startApp());

    final numbers = await Future.wait([
      journal.delivered('a', recipient: null, pressed: phone.now),
      elsewhere.delivered('a', recipient: null, pressed: phone.now),
      journal.delivered('a', recipient: null, pressed: phone.now),
    ]);

    expect(numbers.toSet(), hasLength(1));
    expect(await journal.count(), 1);
  });

  test('a report taken back before it was sent is gone', () async {
    final number = await journal.delivered('a', recipient: null, pressed: phone.now);

    expect(await journal.takeBack('a', operationId: number, pressed: phone.now), TakeBack.neverSent);
    expect(await journal.count(), 0);
  });

  test('a report that may have arrived is undone, and the undo goes first', () async {
    await journal.undelivered('b', reason: 'customer_declined', pressed: phone.now);
    final number = await journal.delivered('a', recipient: null, pressed: phone.now);
    for (final step in await journal.waiting()) {
      expect(await journal.sending(step), isTrue);
    }

    expect(await journal.takeBack('a', operationId: number, pressed: phone.now), TakeBack.undoWaits);
    expect(await journal.takeBack('a', operationId: number, pressed: phone.now), TakeBack.undoWaits);

    expect(await journal.count(), 3, reason: 'a second press on "take back" is the first one again');
    final first = (await journal.next())!;
    expect(first.packageIds, ['b'], reason: 'what was pressed earlier is not overtaken');
    await journal.finished(first, Journal.accepted);
    final undo = (await journal.next())!;
    expect(undo.kind, StepKind.undo);
    expect(undo.undoOperationId, number);
    await journal.finished(undo, Journal.accepted);
    expect(await journal.count(), 0, reason: 'the report has nothing left to say');
  });

  test('a new report after an undo is a new step', () async {
    final number = await journal.undelivered('a', reason: 'customer_unreachable', pressed: phone.now);
    await journal.sending((await journal.next())!);
    await journal.takeBack('a', operationId: number, pressed: phone.now);

    final second = await journal.delivered('a', recipient: 'customer', pressed: phone.now);

    expect(second, isNot(number));
    expect(await journal.count(), 3);
  });

  test('a step that was taken back at the last moment is not sent', () async {
    final number = await journal.delivered('a', recipient: null, pressed: phone.now);
    final step = (await journal.next())!;
    await journal.takeBack('a', operationId: number, pressed: phone.now);

    expect(await journal.sending(step), isFalse);
  });

  test('a refusal stays until the courier has seen it, an accepted step leaves nothing', () async {
    await journal.refuse('a', reason: 'vehicle_problem', pressed: phone.now);
    await journal.finished((await journal.next())!, Journal.accepted);
    expect(await journal.results(), isEmpty);

    final number = await journal.leave(['b', 'c'], pressed: phone.now);
    await journal.finished(
      (await journal.next())!,
      Journal.accepted,
      departures: {'b': 'left', 'c': 'platform_refused'},
    );
    final result = (await journal.results()).single;
    expect(result.departures, {'b': 'left', 'c': 'platform_refused'});

    await journal.seen(number);
    expect(await journal.results(), isEmpty);
  });

  group('how long ago the press was', () {
    Future<double?> ago() async => (await journal.next())!.secondsAgo(phone.now, await journal.anchor());

    test('follows the running counter, whatever the clock says', () async {
      await journal.delivered('a', recipient: null, pressed: phone.now);
      phone
        ..wait(const Duration(minutes: 15))
        ..setWallClock(const Duration(hours: -5));

      expect(await ago(), 900);
    });

    test('is unknown after a restart when no time of the server is known', () async {
      await journal.delivered('a', recipient: null, pressed: phone.now);
      phone.restart();

      expect(await ago(), isNull);
    });

    test('is unknown after a restart although the counter is higher by now', () async {
      await journal.delivered('a', recipient: null, pressed: phone.now);
      phone
        ..restart()
        ..wait(const Duration(hours: 9));

      expect(await ago(), isNull);
    });

    test('is known after a restart when the server told its time before and after it', () async {
      final server = DateTime.utc(2027, 1, 2, 19).millisecondsSinceEpoch;
      await journal.setAnchor(ServerAnchor(serverMs: server, elapsedMs: phone.now.elapsedMs, boot: phone.now.boot!));
      phone.wait(const Duration(minutes: 10));
      await journal.delivered('a', recipient: null, pressed: phone.now);
      phone.restart();
      expect(await ago(), isNull);

      final later = server + const Duration(minutes: 25).inMilliseconds;
      await journal.setAnchor(ServerAnchor(serverMs: later, elapsedMs: phone.now.elapsedMs, boot: phone.now.boot!));

      expect(await ago(), 15 * 60);
    });

    test('is unknown when the phone does not say which start it is', () async {
      phone.tellsBoot = false;
      await journal.delivered('a', recipient: null, pressed: phone.now);

      expect(await ago(), isNull);
    });
  });
}
