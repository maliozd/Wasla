import 'package:courier_phone/courier_phone.dart';

/// What the courier did. The names are also what stands in the database, so none is ever renamed.
enum StepKind { refuse, leave, delivered, undelivered, undo }

/// One press of the courier, as it waits on the phone. Ids, times and fixed choices, nothing of a customer.
class Step {
  const Step({
    required this.seq,
    required this.operationId,
    required this.kind,
    required this.packageIds,
    required this.pressedElapsedMs,
    required this.pressedBoot,
    required this.pressedServerMs,
    required this.mayHaveArrived,
    required this.tries,
    this.reason,
    this.recipient,
    this.undoOperationId,
  });

  final int seq;

  /// The number that makes a repeat count once. Made at the press and never again.
  final String operationId;
  final StepKind kind;
  final List<String> packageIds;
  final String? reason;
  final String? recipient;

  /// The report an undo takes back.
  final String? undoOperationId;

  final int pressedElapsedMs;
  final String? pressedBoot;

  /// The server's time at the press, when an earlier answer since the same start of the phone told it.
  final int? pressedServerMs;

  /// True from just before the first byte went out. Until then the server cannot know the step.
  final bool mayHaveArrived;
  final int tries;

  bool get isReport => kind == StepKind.delivered || kind == StepKind.undelivered;

  String get path => switch (kind) {
    StepKind.refuse => '/packages/${packageIds.single}/refuse',
    StepKind.leave => '/trips',
    StepKind.delivered => '/packages/${packageIds.single}/delivered',
    StepKind.undelivered => '/packages/${packageIds.single}/undelivered',
    StepKind.undo => '/packages/${packageIds.single}/undo',
  };

  /// The same content every time, but for how long ago the press was.
  Map<String, Object?> body({required double? pressedSecondsAgo}) => {
    'operationId': operationId,
    ...switch (kind) {
      StepKind.refuse => {'reason': reason},
      StepKind.leave => {'packageIds': packageIds},
      StepKind.delivered => {'recipient': ?recipient},
      StepKind.undelivered => {'reason': reason},
      StepKind.undo => {'undoOperationId': undoOperationId},
    },
    if (isReport) 'pressedSecondsAgo': ?pressedSecondsAgo,
  };

  /// A report whose moment the server's time may still tell: the other half is the time at which the phone now runs.
  bool canTellAfterRestart(ClockReading now) => isReport && pressedServerMs != null && now.boot != null;

  /// How long ago the press was, or null when that is not certain.
  double? secondsAgo(ClockReading now, ServerAnchor? anchor) {
    final sinceRestart = now.since(elapsedMs: pressedElapsedMs, boot: pressedBoot);
    if (sinceRestart != null) return sinceRestart / 1000;

    // The phone was restarted since. The counter began again, but the server's time of both moments may be known.
    final pressed = pressedServerMs;
    final serverNow = anchor?.serverMsAt(now);
    if (pressed == null || serverNow == null) return null;
    final ago = serverNow - pressed;
    // Something is wrong with one of the two. The server then takes the moment the step arrives.
    if (ago < 0) return null;
    // The press was before the restart, so it is at least as old as that.
    return (ago < now.elapsedMs ? now.elapsedMs : ago) / 1000;
  }
}

/// The server's time at one moment of the phone's running counter. From it follows the server's time of every other
/// moment of the same start of the phone, without internet and without the phone's own clock.
class ServerAnchor {
  const ServerAnchor({required this.serverMs, required this.elapsedMs, required this.boot});

  final int serverMs;
  final int elapsedMs;
  final String boot;

  int? serverMsAt(ClockReading at) => at.boot == boot ? serverMs + at.elapsedMs - elapsedMs : null;
}

/// What a step came to, when the list of packages alone does not say it.
class StepResult {
  const StepResult({
    required this.operationId,
    required this.kind,
    required this.packageIds,
    required this.outcome,
    required this.departures,
  });

  final String operationId;
  final StepKind kind;
  final List<String> packageIds;

  /// `accepted`, a refusal's code from the contract, `not_found`, or `app_fault`.
  final String outcome;

  /// For a departure: each package's own result, by its id.
  final Map<String, String> departures;

  bool get isReport => kind == StepKind.delivered || kind == StepKind.undelivered;
}
