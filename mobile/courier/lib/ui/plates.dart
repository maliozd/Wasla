import 'package:flutter/material.dart';
import 'package:intl/intl.dart' hide TextDirection;

import '../l10n/texts.dart';
import '../round/courier_package.dart';
import 'colors.dart';
import 'parts.dart';
import 'type.dart';

enum PlateSize {
  /// The stop the courier rides to.
  large,

  /// One of several in a list.
  medium,

  /// A stop that is over, or far off.
  small,

  /// In front of the house: the door is larger than anything else.
  door,
}

/// Where the stop stands on the way. Shape and brightness say it as well as the colour.
enum PlateState { now, next, done }

/// An address as the sign on a house: the street on the dark plate, the number on the orange one.
///
/// Trendyol Go sends the address as one text. That is an ordinary address here, with a plate of its own; it is shown as
/// it came and never taken apart.
class AddressPlate extends StatelessWidget {
  const AddressPlate(this.address, {this.size = PlateSize.large, this.state = PlateState.now, super.key});

  final Address address;
  final PlateSize size;
  final PlateState state;

  @override
  Widget build(BuildContext context) {
    final street = address.street?.trim() ?? '';
    final number = address.houseNumber?.trim() ?? '';
    final apart = street.isNotEmpty && number.isNotEmpty;
    return Semantics(
      label: spoken(Texts.of(context), address),
      excludeSemantics: true,
      child: MediaQuery.withClampedTextScaling(
        // The plate is large to begin with. Beyond this a street no longer fits on it.
        maxScaleFactor: 1.3,
        child: switch ((apart, size)) {
          (true, PlateSize.door) => _DoorPlate(street: street, number: number, address: address),
          (true, _) => _StreetPlate(street: street, number: number, area: address.area, size: size, state: state),
          (false, _) => _TextPlate(address: address, size: size, state: state),
        },
      ),
    );
  }

  /// The plate as one sentence.
  static String spoken(Texts texts, Address address) {
    final street = address.street?.trim() ?? '';
    final number = address.houseNumber?.trim() ?? '';
    if (street.isEmpty || number.isEmpty) return address.text;
    return [
      if (address.area case final area? when area.isNotEmpty) area,
      '$street $number',
      if (address.floor case final floor? when floor.isNotEmpty) '${texts.floor} $floor',
      if (address.flat case final flat? when flat.isNotEmpty) '${texts.flat} $flat',
    ].join(', ');
  }
}

/// Floor and flat under a street plate. Nothing when neither is known.
class FloorAndFlatPlate extends StatelessWidget {
  const FloorAndFlatPlate(this.address, {super.key});

  final Address address;

  @override
  Widget build(BuildContext context) {
    final texts = Texts.of(context);
    final parts = [
      if (address.floor?.trim() case final floor? when floor.isNotEmpty) (texts.floor, floor),
      if (address.flat?.trim() case final flat? when flat.isNotEmpty) (texts.flat, flat),
    ];
    return ExcludeSemantics(
      child: MediaQuery.withClampedTextScaling(
        maxScaleFactor: 1.3,
        child: Row(
          children: [
            for (final (index, (name, value)) in parts.indexed) ...[
              if (index > 0) const SizedBox(width: 6),
              Expanded(
                child: _Plate(
                  state: PlateState.now,
                  minHeight: 60,
                  padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 4),
                  center: true,
                  child: FittedBox(
                    fit: BoxFit.scaleDown,
                    child: Row(
                      children: [
                        Text(name, style: Type.streetSmall.copyWith(color: context.colors.plateSubtext)),
                        const SizedBox(width: 8),
                        _Value(value, Type.doorMedium.copyWith(color: context.colors.plateText)),
                      ],
                    ),
                  ),
                ),
              ),
            ],
          ],
        ),
      ),
    );
  }
}

class _StreetPlate extends StatelessWidget {
  const _StreetPlate({
    required this.street,
    required this.number,
    required this.area,
    required this.size,
    required this.state,
  });

  final String street;
  final String number;
  final String? area;
  final PlateSize size;
  final PlateState state;

  /// Three lines and more in the largest letters.
  static const _longStreet = 26;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final (height, doorWidth, gap, padding, streetStyle, areaStyle, doorStyle) = switch (size) {
      PlateSize.medium => (84.0, 80.0, 6.0, const EdgeInsets.all(14), Type.streetMedium, Type.caption, Type.doorMedium),
      PlateSize.small => (
        44.0,
        52.0,
        4.0,
        const EdgeInsets.symmetric(horizontal: 12, vertical: 8),
        Type.streetSmall,
        Type.caption,
        Type.doorSmall,
      ),
      _ => (132.0, 108.0, 6.0, const EdgeInsetsDirectional.fromSTEB(16, 18, 8, 18), Type.street, Type.area, Type.door),
    };
    final keyline = size != PlateSize.small;
    return IntrinsicHeight(
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Expanded(
            child: _Plate(
              state: state,
              minHeight: height,
              padding: padding,
              keyline: keyline,
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                mainAxisAlignment: MainAxisAlignment.center,
                children: [
                  if (size != PlateSize.small && (area?.isNotEmpty ?? false)) ...[
                    _Value(area!, areaStyle.copyWith(color: _subtext(colors, state)), lines: 1),
                    if (size == PlateSize.large) const SizedBox(height: 4),
                  ],
                  _Value(
                    street,
                    (size == PlateSize.large && street.length > _longStreet ? Type.streetMedium : streetStyle).copyWith(
                      color: _text(colors, state),
                    ),
                    // Where the courier rides to, the name is never shortened.
                    lines: switch (size) {
                      PlateSize.small => 1,
                      PlateSize.medium => 3,
                      _ => null,
                    },
                  ),
                ],
              ),
            ),
          ),
          SizedBox(width: gap),
          ConstrainedBox(
            // "14/2-B" gets a wider door before it gets smaller letters.
            constraints: BoxConstraints(minWidth: doorWidth, maxWidth: doorWidth * 1.5),
            child: IntrinsicWidth(
              child: _Plate(
                state: state,
                door: true,
                minHeight: height,
                padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 8),
                keyline: keyline,
                center: true,
                child: _Fitted(number, doorStyle.copyWith(color: _doorText(colors, state))),
              ),
            ),
          ),
        ],
      ),
    );
  }
}

class _DoorPlate extends StatelessWidget {
  const _DoorPlate({required this.street, required this.number, required this.address});

  final String street;
  final String number;
  final Address address;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);

    Widget part(String name, String value, {bool door = false}) => _Plate(
      state: PlateState.now,
      door: door,
      minHeight: 132,
      padding: EdgeInsets.symmetric(horizontal: door ? 18 : 8, vertical: 10),
      center: true,
      child: Column(
        mainAxisSize: MainAxisSize.min,
        children: [
          Text(name, maxLines: 1, style: Type.area.copyWith(color: door ? colors.doorText : colors.plateSubtext)),
          if (!door) const SizedBox(height: 4),
          _Fitted(
            value,
            (door ? Type.doorGiant : Type.doorMedium).copyWith(color: door ? colors.doorText : colors.plateText),
          ),
        ],
      ),
    );

    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        _Plate(
          state: PlateState.now,
          minHeight: 48,
          keyline: false,
          padding: const EdgeInsets.symmetric(horizontal: 18, vertical: 10),
          child: _Value(street, Type.streetMedium.copyWith(color: colors.plateText), lines: 3),
        ),
        const SizedBox(height: 6),
        IntrinsicHeight(
          child: Row(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              Expanded(flex: 138, child: part(texts.houseNumber, number, door: true)),
              if (address.floor?.trim() case final floor? when floor.isNotEmpty) ...[
                const SizedBox(width: 6),
                Expanded(flex: 100, child: part(texts.floor, floor)),
              ],
              if (address.flat?.trim() case final flat? when flat.isNotEmpty) ...[
                const SizedBox(width: 6),
                Expanded(flex: 100, child: part(texts.flat, flat)),
              ],
            ],
          ),
        ),
      ],
    );
  }
}

class _TextPlate extends StatelessWidget {
  const _TextPlate({required this.address, required this.size, required this.state});

  final Address address;
  final PlateSize size;
  final PlateState state;

  /// A longer text would need five lines and more in the largest letters.
  static const _longAtDoor = 45;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final small = size == PlateSize.medium || size == PlateSize.small;
    final style = switch (size) {
      PlateSize.medium || PlateSize.small => Type.streetSmall.copyWith(fontWeight: FontWeight.w700),
      PlateSize.door when address.text.length <= _longAtDoor => Type.addressTextAtDoor,
      _ => Type.addressText,
    };
    final height = switch (size) {
      PlateSize.small => 44.0,
      PlateSize.medium => 84.0,
      PlateSize.large => 132.0,
      PlateSize.door => 186.0,
    };
    final above = address.area ?? '';
    return IntrinsicHeight(
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Expanded(
            child: _Plate(
              state: state,
              minHeight: height,
              keyline: size != PlateSize.small,
              padding: small
                  ? const EdgeInsetsDirectional.fromSTEB(14, 10, 12, 10)
                  : const EdgeInsetsDirectional.fromSTEB(16, 16, 12, 16),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                mainAxisAlignment: MainAxisAlignment.center,
                children: [
                  if (above.isNotEmpty && size != PlateSize.small) ...[
                    _Value(
                      above,
                      (small ? Type.caption : Type.area).copyWith(color: _subtext(colors, state)),
                      lines: 1,
                    ),
                    const SizedBox(height: 2),
                  ],
                  _Value(
                    address.text,
                    style.copyWith(color: _text(colors, state)),
                    // Shortened only where the whole text stands on the next screen.
                    lines: switch (size) {
                      PlateSize.small => 1,
                      PlateSize.medium => 3,
                      _ => null,
                    },
                  ),
                ],
              ),
            ),
          ),
          SizedBox(width: size == PlateSize.small ? 4 : 6),
          SizedBox(
            width: small ? 48 : 64,
            child: _Plate(
              state: state,
              door: true,
              minHeight: height,
              keyline: size != PlateSize.small,
              padding: EdgeInsets.zero,
              center: true,
              child: Sign(CourierIcon.location, size: small ? 26 : 32, color: _doorText(colors, state)),
            ),
          ),
        ],
      ),
    );
  }
}

/// Where the next address will be.
class EmptyPlate extends StatelessWidget {
  const EmptyPlate(this.text, {super.key});

  final String text;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final edge = _DashedEdge(colors.control);
    return IntrinsicHeight(
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Expanded(
            child: CustomPaint(
              painter: edge,
              child: Container(
                constraints: const BoxConstraints(minHeight: 132),
                padding: const EdgeInsets.all(18),
                alignment: AlignmentDirectional.centerStart,
                child: Text(text, style: Type.streetMedium.copyWith(color: colors.textSecondary)),
              ),
            ),
          ),
          const SizedBox(width: 6),
          CustomPaint(painter: edge, child: const SizedBox(width: 108)),
        ],
      ),
    );
  }
}

Color _text(CourierColors colors, PlateState state) => switch (state) {
  PlateState.now => colors.plateText,
  PlateState.next => colors.text,
  PlateState.done => colors.textSecondary,
};

Color _subtext(CourierColors colors, PlateState state) =>
    state == PlateState.now ? colors.plateSubtext : colors.textSecondary;

Color _doorText(CourierColors colors, PlateState state) =>
    state == PlateState.now ? colors.doorText : _text(colors, state);

/// One enamel plate: a flat colour with a thin line inside its edge.
class _Plate extends StatelessWidget {
  const _Plate({
    required this.state,
    required this.minHeight,
    required this.padding,
    required this.child,
    this.door = false,
    this.keyline = true,
    this.center = false,
  });

  final PlateState state;
  final double minHeight;
  final EdgeInsetsGeometry padding;
  final Widget child;
  final bool door;
  final bool keyline;
  final bool center;

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final now = state == PlateState.now;
    return Container(
      constraints: BoxConstraints(minHeight: minHeight),
      decoration: BoxDecoration(
        color: switch (state) {
          PlateState.now => door ? colors.door : colors.plate,
          PlateState.next => colors.raised,
          PlateState.done => colors.muted,
        },
        border: state == PlateState.next ? Border.all(color: colors.control, width: 1.5) : null,
        borderRadius: BorderRadius.circular(6),
      ),
      foregroundDecoration: now && keyline
          ? _Keyline(color: door ? colors.doorText : colors.keyline, inset: minHeight < 84 ? 3 : 4)
          : null,
      padding: padding,
      alignment: center ? Alignment.center : null,
      child: child,
    );
  }
}

class _Keyline extends Decoration {
  const _Keyline({required this.color, required this.inset});

  final Color color;
  final double inset;

  @override
  BoxPainter createBoxPainter([VoidCallback? onChanged]) => _KeylinePainter(this);
}

class _KeylinePainter extends BoxPainter {
  _KeylinePainter(this.line);

  final _Keyline line;

  @override
  void paint(Canvas canvas, Offset offset, ImageConfiguration configuration) {
    final rect = (offset & configuration.size!).deflate(line.inset + 0.75);
    canvas.drawRRect(
      RRect.fromRectAndRadius(rect, const Radius.circular(3)),
      Paint()
        ..style = PaintingStyle.stroke
        ..strokeWidth = 1.5
        ..color = line.color,
    );
  }
}

class _DashedEdge extends CustomPainter {
  const _DashedEdge(this.color);

  final Color color;

  @override
  void paint(Canvas canvas, Size size) {
    final edge = Path()..addRRect(RRect.fromRectAndRadius((Offset.zero & size).deflate(1), const Radius.circular(6)));
    final paint = Paint()
      ..style = PaintingStyle.stroke
      ..strokeWidth = 2
      ..color = color;
    for (final part in edge.computeMetrics()) {
      for (var at = 0.0; at < part.length; at += 12) {
        canvas.drawPath(part.extractPath(at, at + 7), paint);
      }
    }
  }

  @override
  bool shouldRepaint(_DashedEdge old) => old.color != color;
}

/// A number or a short word on one line: smaller letters when it would not fit, and never cut off.
class _Fitted extends StatelessWidget {
  const _Fitted(this.text, this.style);

  final String text;
  final TextStyle style;

  @override
  Widget build(BuildContext context) => SizedBox(
    height: MediaQuery.textScalerOf(context).scale(style.fontSize!) * style.height!,
    child: FittedBox(fit: BoxFit.scaleDown, child: _Value(text, style)),
  );
}

/// A text of somebody else's. It keeps the direction of its own letters, also on an Arabic screen: "No:52 K:1" turned
/// around is another address.
class _Value extends StatelessWidget {
  const _Value(this.text, this.style, {this.lines});

  final String text;
  final TextStyle style;
  final int? lines;

  @override
  Widget build(BuildContext context) => Text(
    text,
    style: style,
    maxLines: lines,
    overflow: lines == null ? null : TextOverflow.ellipsis,
    textDirection: Bidi.detectRtlDirectionality(text) ? TextDirection.rtl : TextDirection.ltr,
    textAlign: Directionality.of(context) == TextDirection.rtl ? TextAlign.right : TextAlign.left,
  );
}
