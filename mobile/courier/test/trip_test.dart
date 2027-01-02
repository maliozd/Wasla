import 'package:courier/journal/step.dart';
import 'package:courier/round/courier_package.dart';
import 'package:courier/trip/trip.dart';
import 'package:courier/trip/trip_notes.dart';
import 'package:flutter_test/flutter_test.dart';

import 'support/server.dart';

void main() {
  CourierRound round(List<JsonMap> packages) =>
      CourierRound(trip: null, packages: [for (final package in packages) CourierPackage.fromJson(package)]);
  JsonMap ended(String id, String state, {String by = 'courier', String? recipient}) => {
    ...testPackage(id, state: state),
    'customer': null,
    'end': {'at': '2027-01-02T17:40:00Z', 'by': by, 'recipient': recipient, 'reason': null},
  };
  Press press(
    StepKind kind,
    List<String> ids, {
    String id = '1',
    String? undo,
    String? outcome,
    Map<String, String>? departures,
  }) => Press(
    operationId: id,
    kind: kind,
    packageIds: ids,
    undoOperationId: undo,
    outcome: outcome,
    departures: departures ?? const {},
  );
  StepResult result(
    StepKind kind,
    List<String> ids,
    String outcome, {
    String id = '1',
    Map<String, String>? departures,
  }) => StepResult(operationId: id, kind: kind, packageIds: ids, outcome: outcome, departures: departures ?? const {});
  TripView view(
    List<JsonMap> packages, {
    TripNotes notes = const TripNotes(),
    List<Press> presses = const [],
    List<StepResult> results = const [],
    bool offline = false,
  }) => TripView.of(round: round(packages), notes: notes, presses: presses, results: results, offline: offline);
  List<String> states(TripView trip) => [for (final stop in trip.stops) '${stop.id} ${stop.state.name}'];

  group('before leaving', () {
    test('a new package is offered until the courier takes it', () {
      final packages = [testPackage('a'), testPackage('b')];
      expect(view(const []).phase, TripPhase.waiting);
      final first = view(packages, notes: const TripNotes(taken: {'a'}));
      expect((first.phase, first.offered!.id, first.offered!.place), (TripPhase.offered, 'b', 2));
      expect(view(packages, notes: const TripNotes(taken: {'a', 'b'})).phase, TripPhase.given);
    });

    test('a package the courier refused is gone at once, and back when the server did not accept that', () {
      final packages = [testPackage('a')];
      expect(
        view(
          packages,
          presses: [
            press(StepKind.refuse, ['a']),
          ],
        ).phase,
        TripPhase.waiting,
      );
      expect(
        view(
          packages,
          presses: [
            press(StepKind.refuse, ['a'], outcome: 'reason_not_allowed'),
          ],
        ).given,
        hasLength(1),
      );
    });

    test('the courier\'s own order counts, and a new package stands last', () {
      final trip = view([
        testPackage('a'),
        testPackage('b'),
        testPackage('c'),
      ], notes: const TripNotes(route: ['b', 'a']));
      expect([for (final stop in trip.given) stop.id], ['b', 'a', 'c']);
    });
  });

  group('leaving', () {
    final packages = [testPackage('a'), testPackage('b')];
    final leave = [
      press(StepKind.leave, ['a']),
    ];

    test('is shown as being sent, and holds nobody up without internet', () {
      expect(view(packages, presses: leave).phase, TripPhase.departing);
      final offline = view(packages, presses: leave, offline: true);
      expect((offline.phase, offline.current!.id), (TripPhase.road, 'a'));
      expect([for (final stop in offline.given) stop.id], ['b']);
    });

    test('counts from the answer on, also before the packages are read again', () {
      final trip = view(
        packages,
        offline: true,
        presses: [
          press(StepKind.leave, ['a', 'b'], outcome: 'accepted', departures: {'a': 'left', 'b': 'platform_refused'}),
        ],
      );
      expect(states(trip), ['a onTheWay']);
      expect([for (final stop in trip.given) stop.id], ['b']);
    });

    test('a refused package is asked about, with the others beside it', () {
      final trip = view(
        [testPackage('a', state: 'on_the_way'), testPackage('b'), testPackage('c', state: 'on_the_way')],
        results: [
          result(
            StepKind.leave,
            ['a', 'b', 'c'],
            'accepted',
            departures: {'a': 'left', 'b': 'platform_refused', 'c': 'left_platform_silent'},
          ),
        ],
      );
      final notice = trip.notices.single as DepartureNotice;
      expect(notice.worst, DepartureResult.refused);
      expect(
        [for (final part in notice.parts) part.result],
        [DepartureResult.left, DepartureResult.refused, DepartureResult.silent],
      );
    });

    test('is no message any more when the package left after all', () {
      final trip = view(
        [testPackage('a', state: 'on_the_way')],
        results: [
          result(StepKind.leave, ['a'], 'accepted', departures: {'a': 'platform_refused'}),
        ],
      );
      expect(trip.notices, isEmpty);
      expect(trip.readAlready, {'1'});
    });

    test('a package that was taken back while the phone had no internet has its number, and one message', () {
      final trip = view(
        const [],
        notes: const TripNotes(gone: {'a': '149'}),
        results: [
          result(StepKind.leave, ['a'], 'not_found'),
          result(StepKind.delivered, ['a'], 'not_found', id: '2'),
        ],
      );
      final notice = trip.notices.single as DepartureNotice;
      expect((notice.worst, notice.parts.single.number), (DepartureResult.changed, '149'));
      expect(notice.results, {'1', '2'});
    });
  });

  group('at the door', () {
    final packages = [testPackage('a', state: 'on_the_way'), testPackage('b', state: 'on_the_way')];

    test('a report hides the door at once and the next stop is the current one', () {
      final trip = view(
        packages,
        presses: [
          press(StepKind.delivered, ['a']),
        ],
      );
      expect(states(trip), ['a delivered', 'b onTheWay']);
      expect(trip.current!.id, 'b');
    });

    test('a report that was taken back shows the door again, also before the server knows', () {
      final report = {
        'operationId': '1',
        'kind': 'delivered',
        'recipient': 'customer',
        'reportedAt': '2027-01-02T17:40:00Z',
        'undoUntil': '2027-01-02T17:40:10Z',
      };
      final reported = [
        {...packages.first, 'report': report},
        packages.last,
      ];
      expect(view(reported).current!.id, 'b');
      expect(
        view(
          reported,
          presses: [
            press(StepKind.undo, ['a'], id: '2', undo: '1'),
          ],
        ).current!.id,
        'a',
      );
    });

    test('a report that waits hides the door also when its departure still waits', () {
      final trip = view(
        [testPackage('a')],
        offline: true,
        presses: [
          press(StepKind.leave, ['a']),
          press(StepKind.delivered, ['a'], id: '2'),
        ],
      );
      expect(states(trip), ['a delivered']);
      expect(trip.phase, TripPhase.over);
    });

    test('a refused report is said when the package is still the courier\'s', () {
      final trip = view(
        packages,
        results: [
          result(StepKind.delivered, ['a'], 'app_fault'),
        ],
      );
      expect((trip.notices.single as NotRecordedNotice).number, '149');
    });

    test('a report that was taken back before it arrived needs no message', () {
      expect(
        view(
          packages,
          results: [
            result(StepKind.delivered, ['a'], 'undone'),
          ],
        ).notices,
        isEmpty,
      );
    });

    test('an undo that came too late is said', () {
      final trip = view(
        [ended('a', 'delivered')],
        results: [
          result(StepKind.undo, ['a'], 'too_late'),
        ],
      );
      expect(trip.notices.single, isA<NotTakenBackNotice>());
    });
  });

  group('ended by somebody else', () {
    test('a cancelled stop is said once', () {
      final packages = [ended('a', 'cancelled', by: 'platform'), testPackage('b', state: 'on_the_way')];
      final notice = view(packages).notices.single as StoppedNotice;
      expect((notice.stop.state, notice.reported), (StopState.cancelled, false));
      expect(view(packages, notes: const TripNotes(told: {'a'})).notices, isEmpty);
    });

    test('the courier\'s late report belongs to the same message', () {
      final notice =
          view(
                [ended('a', 'cancelled', by: 'restaurant')],
                results: [
                  result(StepKind.delivered, ['a'], 'state_changed'),
                ],
              ).notices.single
              as StoppedNotice;
      expect(notice.reported, isTrue);
      expect(notice.results, {'1'});
    });

    test('closed as delivered is another message', () {
      expect(view([ended('a', 'delivered', by: 'wasla')]).notices.single, isA<ClosedNotice>());
    });

    test('what the courier ended is no news', () {
      expect(view([ended('a', 'delivered'), ended('b', 'undelivered')]).notices, isEmpty);
    });
  });

  test('the trip is over when every stop is, until the courier is back', () {
    final packages = [ended('a', 'delivered'), ended('b', 'undelivered')];
    final trip = view(packages);
    expect(trip.phase, TripPhase.over);
    expect((trip.delivered.single.id, trip.comingBack.single.id), ('a', 'b'));
    expect(view(packages, notes: const TripNotes(closed: {'a', 'b'})).phase, TripPhase.waiting);
  });
}
