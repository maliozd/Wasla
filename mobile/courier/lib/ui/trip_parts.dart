import 'package:flutter/material.dart';
import 'package:flutter_svg/flutter_svg.dart';

import '../l10n/texts.dart';
import '../round/courier_package.dart';
import '../trip/trip.dart';
import 'colors.dart';
import 'parts.dart';
import 'plates.dart';
import 'type.dart';
import 'wording.dart';

/// How something stands. The sign and the words say it as well as the colour.
enum Tone {
  neutral,
  good,
  careful,
  bad,
  news;

  Color background(CourierColors colors) => switch (this) {
    neutral => colors.muted,
    good => colors.successBackground,
    careful => colors.warningBackground,
    bad => colors.dangerBackground,
    news => colors.infoBackground,
  };

  Color text(CourierColors colors) => switch (this) {
    neutral => colors.text,
    good => colors.success,
    careful => colors.warning,
    bad => colors.danger,
    news => colors.info,
  };
}

/// Tells something at the top of the screen without stopping anybody.
class Strip extends StatelessWidget {
  const Strip({required this.tone, required this.icon, required this.title, required this.text, this.onTap, super.key});

  final Tone tone;
  final CourierIcon icon;
  final String title;
  final String text;

  /// Puts it away.
  final VoidCallback? onTap;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    return Semantics(
      liveRegion: true,
      button: onTap != null,
      child: GestureDetector(
        behavior: HitTestBehavior.opaque,
        onTap: onTap,
        child: Container(
          color: tone.background(colors),
          padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 10),
          child: Row(
            children: [
              Sign(icon, color: tone.text(colors)),
              const SizedBox(width: 12),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(title, style: Type.textSmallBold.copyWith(color: tone.text(colors))),
                    Text(text, style: Type.caption.copyWith(color: colors.text)),
                  ],
                ),
              ),
            ],
          ),
        ),
      ),
    );
  }
}

/// One thing the courier needs at the door, in a box of its own. An amount to collect is large: forgetting it is the most
/// expensive mistake of all.
class InfoBox extends StatelessWidget {
  const InfoBox({
    required this.icon,
    required this.title,
    required this.value,
    this.tone = Tone.neutral,
    this.valueStyle = Type.text,
    this.theirWords = false,
    this.more,
    super.key,
  });

  /// What the customer has to pay, or that they have paid.
  factory InfoBox.payment(Texts texts, Payment payment, {String? title}) {
    if (!payment.toCollect) {
      final unknown = !payment.isPaid;
      return InfoBox(
        icon: unknown ? CourierIcon.warning : CourierIcon.checkCircle,
        tone: unknown ? Tone.careful : Tone.neutral,
        title: texts.payment,
        value: unknown ? texts.paymentUnknown : texts.paidOnline,
      );
    }
    final amount = payment.amount;
    final (given, change) = (payment.cashGiven, payment.cashChange);
    return InfoBox(
      icon: payment.method == 'cash' ? CourierIcon.cash : CourierIcon.card,
      tone: Tone.careful,
      title: title ?? collectTitle(texts, payment),
      value: amount == null ? texts.askAmount : money(texts, amount),
      valueStyle: amount == null ? Type.text : Type.number,
      more: given == null || change == null ? null : texts.change(money(texts, given), money(texts, change)),
    );
  }

  final CourierIcon icon;
  final String title;
  final String value;
  final Tone tone;
  final TextStyle valueStyle;

  /// Written by the customer: it keeps its own direction.
  final bool theirWords;
  final String? more;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final sentence = valueStyle == Type.text || valueStyle == Type.textSmall;
    final style = valueStyle.copyWith(color: sentence ? colors.text : tone.text(colors));
    return MergeSemantics(
      child: Container(
        padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 14),
        decoration: BoxDecoration(color: tone.background(colors), borderRadius: BorderRadius.circular(12)),
        child: Row(
          children: [
            Sign(icon, size: 26, color: tone.text(colors)),
            const SizedBox(width: 14),
            Expanded(
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  Text(
                    title,
                    style: Type.captionBold.copyWith(
                      color: tone == Tone.neutral ? colors.textSecondary : tone.text(colors),
                    ),
                  ),
                  if (theirWords) TheirText(value, style) else Text(value, style: style),
                  if (more case final more?) Text(more, style: Type.textSmall.copyWith(color: colors.text)),
                ],
              ),
            ),
          ],
        ),
      ),
    );
  }
}

/// A large choice in a sheet. Pressing it is choosing it; nothing is asked after that.
class ChoiceRow extends StatelessWidget {
  const ChoiceRow({required this.icon, required this.title, required this.onTap, this.text, super.key});

  final CourierIcon icon;
  final String title;
  final String? text;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    return MergeSemantics(
      child: Semantics(
        button: true,
        child: GestureDetector(
          behavior: HitTestBehavior.opaque,
          onTap: onTap,
          child: Container(
            constraints: const BoxConstraints(minHeight: 72),
            padding: const EdgeInsets.symmetric(horizontal: 18, vertical: 12),
            decoration: BoxDecoration(
              color: colors.raised,
              border: Border.all(color: colors.control, width: 1.5),
              borderRadius: BorderRadius.circular(12),
            ),
            child: Row(
              children: [
                Sign(icon, size: 28),
                const SizedBox(width: 16),
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    mainAxisSize: MainAxisSize.min,
                    children: [
                      Text(title, style: Type.subtitle.copyWith(color: colors.text)),
                      if (text case final text?) Text(text, style: Type.caption.copyWith(color: colors.textSecondary)),
                    ],
                  ),
                ),
              ],
            ),
          ),
        ),
      ),
    );
  }
}

/// The second thing to do, beside the main button.
class SquareButton extends StatelessWidget {
  const SquareButton(this.label, {required this.icon, required this.onPressed, super.key});

  final String label;
  final CourierIcon icon;
  final VoidCallback onPressed;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    return Semantics(
      button: true,
      child: GestureDetector(
        behavior: HitTestBehavior.opaque,
        onTap: onPressed,
        child: Container(
          width: 80,
          constraints: const BoxConstraints(minHeight: 64),
          padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 6),
          decoration: BoxDecoration(
            color: colors.raised,
            border: Border.all(color: colors.control, width: 1.5),
            borderRadius: BorderRadius.circular(12),
          ),
          child: Column(
            mainAxisAlignment: MainAxisAlignment.center,
            children: [
              Sign(icon),
              const SizedBox(height: 2),
              FittedBox(
                fit: BoxFit.scaleDown,
                child: Text(label, style: Type.captionBold.copyWith(color: colors.text)),
              ),
            ],
          ),
        ),
      ),
    );
  }
}

/// The main button and the second one beside it.
class ActionPair extends StatelessWidget {
  const ActionPair({required this.main, required this.second, super.key});

  final Widget main;
  final Widget second;

  @override
  Widget build(BuildContext context) => IntrinsicHeight(
    child: Row(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Expanded(child: main),
        const SizedBox(width: 10),
        second,
      ],
    ),
  );
}

/// An order number on one line. A platform's own code can be long.
class OrderNumber extends StatelessWidget {
  const OrderNumber(this.number, this.style, {super.key});

  final String number;
  final TextStyle style;

  @override
  Widget build(BuildContext context) => Semantics(
    label: Texts.of(context).packageNumber(number),
    excludeSemantics: true,
    child: FittedBox(
      fit: BoxFit.scaleDown,
      child: Text(number, maxLines: 1, textDirection: TextDirection.ltr, style: style),
    ),
  );
}

/// What a stop is called in few letters: the number on its door, or its place when the address is one text.
String stopMark(Stop stop) {
  final address = stop.package.customer?.address;
  final number = address?.houseNumber?.trim() ?? '';
  return number.isEmpty || (address?.street?.trim() ?? '').isEmpty ? '${stop.place}.' : number;
}

/// The trip in one line: the restaurant, then each stop by the number on its door.
class ProgressLine extends StatelessWidget {
  const ProgressLine(this.trip, {this.onTap, super.key});

  final TripView trip;
  final VoidCallback? onTap;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final stops = trip.stops;
    final current = trip.current;
    final at = current == null ? stops.length : stops.indexOf(current);
    // Three stops fit. Of more, the line shows where the courier is, and how many follow.
    var (from, to) = (0, stops.length);
    if (stops.length > 3) {
      from = (at - 1).clamp(0, stops.length - 2);
      to = from + 2;
      if (to == stops.length - 1) to = stops.length;
      if (to == stops.length) from = stops.length - 3;
    }
    final rest = stops.length - to;
    Widget line(bool done) => Container(width: 18, height: 3, color: done ? colors.door : colors.routeRest);
    Widget square({required Color color, required Widget child, bool edge = false}) => Container(
      height: 36,
      constraints: const BoxConstraints(minWidth: 36, maxWidth: 72),
      padding: const EdgeInsets.symmetric(horizontal: 8),
      decoration: BoxDecoration(
        color: color,
        border: edge ? Border.all(color: colors.control, width: 1.5) : null,
        borderRadius: BorderRadius.circular(6),
      ),
      child: Center(widthFactor: 1, child: child),
    );
    Widget number(String text, Color color) => FittedBox(
      fit: BoxFit.scaleDown,
      child: Text(
        text,
        textDirection: TextDirection.ltr,
        style: Type.doorSmall.copyWith(color: color),
      ),
    );
    final texts = Texts.of(context);
    return Semantics(
      button: onTap != null,
      // At the end the title below says it.
      label: [
        if (trip.ahead.isNotEmpty) texts.stopsLeft(trip.ahead.length),
        if (onTap != null) texts.seeAllStops,
      ].join('. '),
      excludeSemantics: true,
      child: GestureDetector(
        behavior: HitTestBehavior.opaque,
        onTap: onTap,
        child: MediaQuery.withNoTextScaling(
          child: ConstrainedBox(
            constraints: const BoxConstraints(minHeight: 48),
            child: Align(
              alignment: AlignmentDirectional.centerStart,
              child: FittedBox(
                fit: BoxFit.scaleDown,
                child: Row(
                  children: [
                    square(
                      color: colors.plate,
                      child: Sign(CourierIcon.restaurant, size: 20, color: colors.plateText),
                    ),
                    for (var i = from; i < to; i++) ...[
                      line(i <= at),
                      switch (stops[i]) {
                        final stop when stop == current => square(
                          color: colors.door,
                          child: number(stopMark(stop), colors.doorText),
                        ),
                        final stop when stop.ahead => square(
                          color: colors.raised,
                          edge: true,
                          child: number(stopMark(stop), colors.text),
                        ),
                        final stop when stop.comesBack => square(
                          color: colors.dangerBackground,
                          child: Sign(CourierIcon.bringBack, size: 20, color: colors.danger),
                        ),
                        _ => square(
                          color: colors.successBackground,
                          child: Sign(CourierIcon.done, size: 20, color: colors.success),
                        ),
                      },
                    ],
                    if (rest > 0) ...[line(false), square(color: colors.muted, child: number('+$rest', colors.text))],
                    if (current == null) ...[
                      line(true),
                      square(
                        color: colors.door,
                        child: Sign(CourierIcon.restaurant, size: 20, color: colors.doorText),
                      ),
                    ],
                  ],
                ),
              ),
            ),
          ),
        ),
      ),
    );
  }
}

/// The line of the trip, and how long ago the customer of this stop ordered.
class TripHeader extends StatelessWidget {
  const TripHeader(this.trip, {required this.now, this.onTap, super.key});

  final TripView trip;
  final DateTime now;
  final VoidCallback? onTap;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final current = trip.current;
    return Row(
      children: [
        Expanded(flex: 5, child: ProgressLine(trip, onTap: onTap)),
        if (current != null) ...[
          const SizedBox(width: 10),
          Expanded(
            flex: 3,
            child: MediaQuery.withClampedTextScaling(
              maxScaleFactor: 1.3,
              child: FittedBox(
                fit: BoxFit.scaleDown,
                alignment: AlignmentDirectional.centerEnd,
                child: Text.rich(
                  TextSpan(
                    text: ageOf(texts, current.package.orderedAt, now),
                    style: Type.number.copyWith(color: colors.text),
                    children: [
                      TextSpan(
                        text: ' ${texts.passed}',
                        style: Type.textSmall.copyWith(color: colors.textSecondary),
                      ),
                    ],
                  ),
                ),
              ),
            ),
          ),
        ],
      ],
    );
  }
}

/// How a stop stands in a list, and the line that leads through it.
enum StopMark { now, next, done, back }

class StopRow extends StatelessWidget {
  const StopRow({required this.mark, required this.child, this.first = false, this.last = false, super.key});

  /// One stop of a list, with its plate and what belongs to it.
  factory StopRow.stop(
    Texts texts,
    CourierColors colors,
    Stop stop, {
    required bool now,
    required String line,
    bool first = false,
    bool last = false,
  }) {
    final address = stop.package.customer?.address;
    return StopRow(
      mark: switch (stop) {
        _ when now => StopMark.now,
        _ when stop.comesBack => StopMark.back,
        _ when stop.state == StopState.delivered => StopMark.done,
        _ => StopMark.next,
      },
      first: first,
      last: last,
      child: Padding(
        padding: const EdgeInsets.only(bottom: 20),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            // After the end the phone has no address any more.
            if (address != null) ...[
              AddressPlate(
                address,
                size: stop.ahead || stop.state == StopState.given ? PlateSize.medium : PlateSize.small,
                state: now
                    ? PlateState.now
                    : stop.ahead || stop.state == StopState.given
                    ? PlateState.next
                    : PlateState.done,
              ),
              const SizedBox(height: 8),
            ] else
              const SizedBox(height: 15),
            Row(
              children: [
                ConstrainedBox(
                  constraints: const BoxConstraints(maxWidth: 140),
                  child: OrderNumber(stop.number, Type.doorSmall.copyWith(color: colors.text)),
                ),
                const SizedBox(width: 10),
                Expanded(
                  child: Text(
                    line,
                    style: (stop.comesBack ? Type.textSmallBold : Type.textSmall).copyWith(
                      color: stop.comesBack ? colors.danger : colors.textSecondary,
                    ),
                  ),
                ),
              ],
            ),
          ],
        ),
      ),
    );
  }

  final StopMark mark;
  final Widget child;
  final bool first;
  final bool last;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final (before, after) = switch (mark) {
      StopMark.now => (colors.door, colors.routeRest),
      StopMark.next => (colors.routeRest, colors.routeRest),
      StopMark.done => (colors.success, colors.success),
      StopMark.back => (colors.success, colors.routeRest),
    };
    final (fill, size) = switch (mark) {
      StopMark.now => (colors.door, 26.0),
      StopMark.next => (colors.screen, 20.0),
      StopMark.done => (colors.success, 26.0),
      StopMark.back => (colors.danger, 26.0),
    };
    return CustomPaint(
      painter: _LinePainter(
        before: first ? null : before,
        after: last ? null : after,
        dot: size,
        right: Directionality.of(context) == TextDirection.rtl,
      ),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Padding(
            padding: const EdgeInsets.only(top: 14),
            child: SizedBox(
              width: 28,
              child: Center(
                child: Container(
                  width: size,
                  height: size,
                  decoration: BoxDecoration(
                    color: fill,
                    shape: BoxShape.circle,
                    border: mark == StopMark.next ? Border.all(color: colors.control, width: 3) : null,
                  ),
                  child: Center(
                    child: switch (mark) {
                      StopMark.now => Container(
                        width: 10,
                        height: 10,
                        decoration: BoxDecoration(color: colors.doorText, shape: BoxShape.circle),
                      ),
                      StopMark.done => Sign(CourierIcon.done, size: 16, color: colors.screen),
                      StopMark.back => Sign(CourierIcon.bringBack, size: 16, color: colors.screen),
                      StopMark.next => null,
                    },
                  ),
                ),
              ),
            ),
          ),
          const SizedBox(width: 12),
          Expanded(child: child),
        ],
      ),
    );
  }
}

class _LinePainter extends CustomPainter {
  const _LinePainter({required this.before, required this.after, required this.dot, required this.right});

  final Color? before;
  final Color? after;
  final double dot;
  final bool right;

  @override
  void paint(Canvas canvas, Size size) {
    final left = right ? size.width - 15.5 : 12.5;
    if (before case final color?) canvas.drawRect(Rect.fromLTWH(left, 0, 3, 14), Paint()..color = color);
    if (after case final color?) {
      canvas.drawRect(Rect.fromLTRB(left, 14 + dot, left + 3, size.height), Paint()..color = color);
    }
  }

  @override
  bool shouldRepaint(_LinePainter old) =>
      old.before != before || old.after != after || old.dot != dot || old.right != right;
}

/// The platform's own sign, as on the receipt. The restaurant's own order page has none.
class PlatformLogo extends StatelessWidget {
  const PlatformLogo(this.platform, {super.key});

  final String platform;

  @override
  Widget build(BuildContext context) => switch (platform) {
    'yemeksepeti' => SvgPicture.asset('assets/platforms/yemeksepeti.svg', height: 20, semanticsLabel: 'Yemeksepeti'),
    'trendyol_go' => ClipRRect(
      borderRadius: BorderRadius.circular(5),
      child: SvgPicture.asset('assets/platforms/trendyol_go.svg', height: 26, semanticsLabel: 'Trendyol Go'),
    ),
    _ => const SizedBox(),
  };
}

/// A package to compare with the receipt. The whole row is the place to press.
class TickCard extends StatelessWidget {
  const TickCard(this.stop, {required this.ticked, required this.onTap, super.key});

  final Stop stop;
  final bool ticked;

  /// Null while it cannot be changed.
  final VoidCallback? onTap;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final address = stop.package.customer?.address;
    final where = switch (address) {
      Address(street: final street?, houseNumber: final number?) => '$street $number',
      _ => address?.text ?? '',
    };
    return MergeSemantics(
      child: Semantics(
        checked: ticked,
        enabled: onTap != null,
        child: GestureDetector(
          behavior: HitTestBehavior.opaque,
          onTap: onTap,
          child: Container(
            // The edge grows inwards: nothing moves when a package is ticked.
            padding: EdgeInsets.symmetric(horizontal: ticked ? 16 : 17, vertical: ticked ? 14 : 15),
            decoration: BoxDecoration(
              color: colors.raised,
              border: Border.all(color: ticked ? colors.action : colors.control, width: ticked ? 2.5 : 1.5),
              borderRadius: BorderRadius.circular(12),
            ),
            child: Row(
              children: [
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Row(
                        children: [
                          Flexible(child: OrderNumber(stop.number, Type.doorMedium.copyWith(color: colors.text))),
                          const SizedBox(width: 12),
                          PlatformLogo(stop.package.platform),
                        ],
                      ),
                      const SizedBox(height: 2),
                      Text(
                        [
                          if (where.isNotEmpty) theirs(where),
                          texts.items(stop.package.itemCount),
                        ].join(texts.localeName == 'ar' ? '، ' : ', '),
                        style: Type.textSmall.copyWith(color: colors.text),
                      ),
                    ],
                  ),
                ),
                const SizedBox(width: 14),
                Container(
                  width: 48,
                  height: 48,
                  alignment: Alignment.center,
                  decoration: BoxDecoration(
                    color: ticked ? colors.action : null,
                    border: ticked ? null : Border.all(color: colors.control, width: 2),
                    borderRadius: BorderRadius.circular(12),
                  ),
                  child: ticked ? Sign(CourierIcon.done, size: 30, color: colors.actionText) : null,
                ),
              ],
            ),
          ),
        ),
      ),
    );
  }
}
