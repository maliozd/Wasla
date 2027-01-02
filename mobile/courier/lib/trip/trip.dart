import '../journal/step.dart';
import '../round/courier_package.dart';
import 'trip_notes.dart';

/// A press that the list of packages does not show yet: it still waits on the phone, or it was answered and the list was
/// not read since.
class Press {
  const Press({
    required this.operationId,
    required this.kind,
    required this.packageIds,
    this.recipient,
    this.reason,
    this.undoOperationId,
    this.outcome,
    this.departures = const {},
  });

  Press.waiting(Step step)
    : this(
        operationId: step.operationId,
        kind: step.kind,
        packageIds: step.packageIds,
        recipient: step.recipient,
        reason: step.reason,
        undoOperationId: step.undoOperationId,
      );

  final String operationId;
  final StepKind kind;
  final List<String> packageIds;
  final String? recipient;
  final String? reason;
  final String? undoOperationId;

  /// Null while it waits.
  final String? outcome;
  final Map<String, String> departures;

  static Press fromJson(JsonMap json) => Press(
    operationId: json['operationId']! as String,
    kind: StepKind.values.byName(json['kind']! as String),
    packageIds: (json['packageIds']! as List<Object?>).cast<String>(),
    recipient: json['recipient'] as String?,
    reason: json['reason'] as String?,
    undoOperationId: json['undoOperationId'] as String?,
    outcome: json['outcome'] as String?,
    departures: (json['departures']! as JsonMap).cast<String, String>(),
  );

  JsonMap toJson() => {
    'operationId': operationId,
    'kind': kind.name,
    'packageIds': packageIds,
    'recipient': recipient,
    'reason': reason,
    'undoOperationId': undoOperationId,
    'outcome': outcome,
    'departures': departures,
  };
}

enum StopState {
  /// At the restaurant.
  given,

  /// The courier pressed "I'm leaving" and the server has not said yes or no.
  leaving,
  onTheWay,
  delivered,
  undelivered,
  cancelled,

  /// The restaurant took it back.
  withdrawn,
}

class Stop {
  const Stop(this.package, this.state, {required this.place, this.recipient, this.at});

  final CourierPackage package;
  final StopState state;

  /// One for the first stop of the trip.
  final int place;

  /// Whom a delivered package was handed to.
  final String? recipient;

  /// When it was delivered or not. Null while only the phone knows it.
  final DateTime? at;

  String get id => package.id;
  String get number => package.number;

  /// The courier still has to go there.
  bool get ahead => state == StopState.onTheWay || state == StopState.leaving;

  /// The courier has the package and brings it back.
  bool get comesBack => const {StopState.undelivered, StopState.cancelled, StopState.withdrawn}.contains(state);
}

/// Something the courier has to read before they go on. One at a time.
sealed class Notice {
  const Notice({required this.packages, this.results = const {}});

  /// What is ticked off as read.
  final Set<String> packages;
  final Set<String> results;

  /// The same message as long as it is about the same.
  String get key => [runtimeType, ...packages, ...results].join(' ');
}

/// "I'm leaving" did not work for every package (drawings 106 and 107).
class DepartureNotice extends Notice {
  const DepartureNotice({required this.parts, required super.packages, required super.results});

  final List<DeparturePart> parts;

  List<DeparturePart> of(DepartureResult result) => [
    for (final part in parts)
      if (part.result == result) part,
  ];

  /// What the courier is asked about first. The others stand beside it.
  DepartureResult get worst => parts.map((part) => part.result).reduce((a, b) => a.index > b.index ? a : b);
}

/// From the best to what needs the courier most.
enum DepartureResult {
  left,

  /// Left, and the platform said nothing. Wasla never tells it twice.
  silent,

  /// No longer this courier's.
  changed,

  /// Not at this moment.
  notPossible,

  /// The platform said no.
  refused,
}

class DeparturePart {
  const DeparturePart({required this.id, required this.number, required this.platform, required this.result});

  final String id;
  final String number;
  final String? platform;
  final DepartureResult result;
}

/// Cancelled, or taken back by the restaurant, while the courier had it on the way (drawing 68).
class StoppedNotice extends Notice {
  const StoppedNotice(this.stop, {required this.reported, required super.packages, super.results});

  final Stop stop;

  /// The courier had reported it before they could know.
  final bool reported;
}

/// Somebody else closed it as delivered (drawing 77).
class ClosedNotice extends Notice {
  const ClosedNotice(this.stop, {required super.packages, super.results});

  final Stop stop;
}

/// The ten seconds were over.
class NotTakenBackNotice extends Notice {
  const NotTakenBackNotice(this.number, {required super.packages, super.results});

  final String number;
}

/// The server did not accept a report, and the package is still the courier's.
class NotRecordedNotice extends Notice {
  const NotRecordedNotice(this.number, {required super.packages, super.results});

  final String number;
}

enum TripPhase {
  /// Nothing to deliver (drawing 11).
  waiting,

  /// A package the courier has not answered yet (12).
  offered,

  /// Packages wait at the restaurant (14 and 19).
  given,

  /// "I'm leaving" is being sent.
  departing,

  /// On the way, at a door or between two (30 to 47).
  road,

  /// Every stop is over, and the courier is not back yet (37 and 72).
  over,
}

/// What the courier sees: the server's list, with the presses it does not know yet on top. The screens are drawn from
/// this alone, so they are the same after the app was closed, the phone restarted or the internet gone.
class TripView {
  const TripView._({
    required this.phase,
    required this.given,
    required this.stops,
    required this.departing,
    required this.notices,
    required this.readAlready,
    required this.notes,
  });

  final TripPhase phase;

  /// At the restaurant, in the courier's order.
  final List<Stop> given;

  /// The stops of this trip in the courier's order, the ones that are over included.
  final List<Stop> stops;

  /// Packages of a departure that is being sent.
  final List<Stop> departing;
  final List<Notice> notices;

  /// Results that say nothing the screens do not show anyway.
  final Set<String> readAlready;
  final TripNotes notes;

  static const empty = TripView._(
    phase: TripPhase.waiting,
    given: [],
    stops: [],
    departing: [],
    notices: [],
    readAlready: {},
    notes: TripNotes(),
  );

  List<Stop> get ahead => [...stops.where((stop) => stop.ahead)];

  /// Where the courier goes now.
  Stop? get current => stops.where((stop) => stop.ahead).firstOrNull;

  /// The package the courier is asked about.
  Stop? get offered => given.where((stop) => !notes.taken.contains(stop.id)).firstOrNull;

  /// How many packages came while the courier was away.
  int get newOnes => given.where((stop) => !notes.taken.contains(stop.id)).length;

  List<Stop> get delivered => [...stops.where((stop) => stop.state == StopState.delivered)];
  List<Stop> get comingBack => [...stops.where((stop) => stop.comesBack)];

  /// [offline]: the last try had no answer, so a departure that waits does not hold the courier up.
  static TripView of({
    required CourierRound round,
    required TripNotes notes,
    Iterable<Press> presses = const [],
    Iterable<StepResult> results = const [],
    bool offline = false,
  }) {
    final refusing = <String>{};
    final leaving = <String>{};
    final left = <String>{};
    final undone = <String>{};
    final reports = <String, Press>{};
    for (final press in presses) {
      final accepted = press.outcome == null || press.outcome == 'accepted';
      switch (press.kind) {
        case StepKind.refuse:
          if (accepted) refusing.addAll(press.packageIds);
        case StepKind.leave:
          if (press.outcome == null) leaving.addAll(press.packageIds);
          left.addAll([
            for (final MapEntry(:key, :value) in press.departures.entries)
              if (value.startsWith('left')) key,
          ]);
        // Until the list is read again a refused report still hides the door: the list says in a moment what happened.
        case StepKind.delivered || StepKind.undelivered:
          reports[press.packageIds.single] = press;
        case StepKind.undo:
          if (accepted) undone.add(press.undoOperationId!);
      }
    }

    final states = <CourierPackage, (StopState, String?, DateTime?)>{};
    for (final package in round.packages) {
      final report = package.report;
      final press = reports[package.id];
      final (StopState, String?, DateTime?)? state = switch (package.state) {
        'given' || 'on_the_way' when press != null && !undone.contains(press.operationId) => (
          press.kind == StepKind.delivered ? StopState.delivered : StopState.undelivered,
          press.recipient,
          report?.operationId == press.operationId ? report?.reportedAt : null,
        ),
        'on_the_way' when report != null && !undone.contains(report.operationId) => (
          report.kind == 'delivered' ? StopState.delivered : StopState.undelivered,
          report.recipient,
          report.reportedAt,
        ),
        'on_the_way' => (StopState.onTheWay, null, null),
        'given' when refusing.contains(package.id) => null,
        'given' when left.contains(package.id) => (StopState.onTheWay, null, null),
        'given' when leaving.contains(package.id) => (StopState.leaving, null, null),
        'given' => (StopState.given, null, null),
        'delivered' => (StopState.delivered, package.end?.recipient, package.end?.at),
        'undelivered' => (StopState.undelivered, null, package.end?.at),
        'cancelled' => (StopState.cancelled, null, package.end?.at),
        'withdrawn' || 'refused' => (StopState.withdrawn, null, package.end?.at),
        // A state this version does not know. The package is not at a door the courier could be sent to.
        _ => null,
      };
      if (state != null) states[package] = state;
    }

    final sorted = [...states.keys]..sort((a, b) => _byRoute(a, b, notes.route));
    final given = <Stop>[];
    final stops = <Stop>[];
    for (final package in sorted) {
      final (state, recipient, at) = states[package]!;
      if (state == StopState.given) {
        given.add(Stop(package, state, place: given.length + 1));
      } else if (!notes.closed.contains(package.id)) {
        stops.add(Stop(package, state, place: stops.length + 1, recipient: recipient, at: at));
      }
    }

    final (notices, readAlready) = _notices(round, notes, results, {
      for (final MapEntry(key: package, value: (state, recipient, at)) in states.entries)
        package.id: Stop(package, state, place: 0, recipient: recipient, at: at),
    });
    final departing = offline ? const <Stop>[] : [...stops.where((stop) => stop.state == StopState.leaving)];
    return TripView._(
      phase: switch (null) {
        _ when departing.isNotEmpty => TripPhase.departing,
        _ when stops.any((stop) => stop.ahead) => TripPhase.road,
        _ when stops.isNotEmpty => TripPhase.over,
        _ when given.isEmpty => TripPhase.waiting,
        _ when given.any((stop) => !notes.taken.contains(stop.id)) => TripPhase.offered,
        _ => TripPhase.given,
      },
      given: given,
      stops: stops,
      departing: departing,
      notices: notices,
      readAlready: readAlready,
      notes: notes,
    );
  }

  /// The courier's own order, then the ones they have not put anywhere: what is over first, the rest as it was given.
  static int _byRoute(CourierPackage a, CourierPackage b, List<String> route) {
    int place(CourierPackage package) => switch (route.indexOf(package.id)) {
      -1 => package.held ? route.length : -1,
      final at => at,
    };
    final byPlace = place(a).compareTo(place(b));
    if (byPlace != 0) return byPlace;
    final byTime = (a.end?.at ?? a.assignedAt).compareTo(b.end?.at ?? b.assignedAt);
    return byTime != 0 ? byTime : a.id.compareTo(b.id);
  }

  static (List<Notice>, Set<String>) _notices(
    CourierRound round,
    TripNotes notes,
    Iterable<StepResult> results,
    Map<String, Stop> stops,
  ) {
    final packages = {for (final package in round.packages) package.id: package};
    final notices = <Notice>[];
    final used = <String>{};
    String? number(String id) => packages[id]?.number ?? notes.gone[id];

    // What somebody else ended, together with the courier's own reports about it.
    for (final package in round.packages) {
      final end = package.end;
      final stop = stops[package.id];
      if (package.held || end == null || stop == null || end.by == 'courier' || notes.told.contains(package.id)) {
        continue;
      }
      final own = {
        for (final result in results)
          if (result.packageIds.length == 1 && result.packageIds.single == package.id) result.operationId,
      };
      used.addAll(own);
      final reported = results.any((result) => own.contains(result.operationId) && result.isReport);
      notices.add(
        stop.state == StopState.delivered
            ? ClosedNotice(stop, packages: {package.id}, results: own)
            : StoppedNotice(stop, reported: reported, packages: {package.id}, results: own),
      );
    }

    final departures = <Notice>[];
    for (final result in results) {
      if (used.contains(result.operationId)) continue;
      switch (result.kind) {
        case StepKind.leave:
          final parts = [
            for (final id in result.packageIds)
              if (number(id) case final number?)
                if (_departure(result, id, packages[id]) case final part?)
                  DeparturePart(id: id, number: number, platform: packages[id]?.platform, result: part),
          ];
          if (parts.any((part) => part.result != DepartureResult.left)) {
            final changed = {
              for (final part in parts)
                if (part.result == DepartureResult.changed) part.id,
            };
            // The courier pressed more about a package that was not theirs any more: one message is enough.
            final more = {
              for (final other in results)
                if (other.kind != StepKind.leave && other.packageIds.every(changed.contains)) other.operationId,
            };
            used
              ..add(result.operationId)
              ..addAll(more);
            departures.add(DepartureNotice(parts: parts, packages: changed, results: {result.operationId, ...more}));
          }
        case StepKind.undo when result.outcome == 'too_late':
          final package = packages[result.packageIds.single];
          if (package != null) {
            used.add(result.operationId);
            notices.add(NotTakenBackNotice(package.number, packages: const {}, results: {result.operationId}));
          }
        case StepKind.delivered || StepKind.undelivered
            when !const {'undone', 'already_reported'}.contains(result.outcome):
          final package = packages[result.packageIds.single];
          if (package != null && package.held && stops[package.id]!.ahead) {
            used.add(result.operationId);
            notices.add(NotRecordedNotice(package.number, packages: const {}, results: {result.operationId}));
          }
        case _:
      }
    }
    return (
      [...departures, ...notices],
      {
        for (final result in results)
          if (!used.contains(result.operationId)) result.operationId,
      },
    );
  }

  static DepartureResult? _departure(StepResult result, String id, CourierPackage? package) {
    // The list is newer than the answer. An end has its own message, and what has left meanwhile has left.
    if (package != null && !package.held) return null;
    return switch (result.departures[id]) {
      'left_platform_silent' => DepartureResult.silent,
      'left' => DepartureResult.left,
      _ when package == null => DepartureResult.changed,
      _ when package.state == 'on_the_way' => DepartureResult.left,
      'platform_refused' => DepartureResult.refused,
      _ => DepartureResult.notPossible,
    };
  }
}
