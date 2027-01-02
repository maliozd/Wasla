import 'package:flutter/services.dart';

/// One look at the phone's clocks.
class ClockReading {
  const ClockReading({required this.elapsedMs, required this.boot, required this.wallMs});

  /// The running counter: milliseconds since the phone started, also while it slept. Nobody can set it.
  final int elapsedMs;

  /// Which start of the phone the counter belongs to. Null when the phone does not say.
  final String? boot;

  /// The ordinary clock. It can be wrong by any amount, so nothing that is sent is ever worked out from it.
  final int wallMs;

  /// Milliseconds since an earlier reading, or null when the phone was restarted in between or cannot tell.
  int? since({required int elapsedMs, required String? boot}) =>
      boot != null && boot == this.boot && elapsedMs <= this.elapsedMs ? this.elapsedMs - elapsedMs : null;
}

abstract final class CourierPhone {
  static const _channel = MethodChannel('tr.wasla.courier/phone');

  static Future<ClockReading> clock() async {
    final map = (await _channel.invokeMapMethod<String, Object?>('clock'))!;
    return ClockReading(
      elapsedMs: map['elapsedMs']! as int,
      boot: map['boot'] as String?,
      wallMs: map['wallMs']! as int,
    );
  }

  /// A folder of the app's own that no backup contains.
  static Future<String> privateFolder() async => (await _channel.invokeMethod<String>('privateFolder'))!;
}
