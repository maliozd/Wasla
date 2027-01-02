import 'package:flutter/painting.dart';

/// The text styles of the design. Size and line height in logical pixels; the phone's own text size comes on top.
abstract final class Type {
  static const title = _Body(28, 34, bold: true, spacing: -0.28);
  static const titleSmall = _Body(22, 28, bold: true, spacing: -0.22);
  static const subtitle = _Body(18, 24, bold: true);
  static const text = _Body(18, 26);
  static const textSmall = _Body(16, 22);
  static const textSmallBold = _Body(16, 22, bold: true);
  static const caption = _Body(14, 20);
  static const captionBold = _Body(14, 20, bold: true);
  static const action = _Body(20, 24, bold: true);
  static const actionSmall = _Body(17, 22, bold: true);

  static const doorGiant = _Plate(88, 80);
  static const door = _Plate(60, 60);
  static const doorMedium = _Plate(44, 44);
  static const doorSmall = _Plate(22, 24);
  static const street = _Plate(36, 38);
  static const streetMedium = _Plate(26, 28);
  static const streetSmall = _Plate(20, 24, semi: true);
  static const addressText = _Plate(30, 34);
  static const addressTextAtDoor = _Plate(40, 44);
  static const area = _Plate(17, 20, semi: true);
  static const number = _Plate(30, 32);
}

/// Figtree has no lira sign. The plates' font has it, so no phone has to bring one.
const bodyFallback = ['Plate'];

class _Body extends TextStyle {
  const _Body(double size, double line, {bool bold = false, double spacing = 0})
    : super(
        fontFamily: 'Figtree',
        fontFamilyFallback: bodyFallback,
        fontSize: size,
        height: line / size,
        letterSpacing: spacing,
        fontWeight: bold ? FontWeight.w700 : FontWeight.w500,
        fontVariations: bold ? const [FontVariation('wght', 700)] : const [FontVariation('wght', 500)],
        leadingDistribution: TextLeadingDistribution.even,
      );
}

class _Plate extends TextStyle {
  const _Plate(double size, double line, {bool semi = false})
    : super(
        fontFamily: 'Plate',
        fontSize: size,
        height: line / size,
        fontWeight: semi ? FontWeight.w600 : FontWeight.w700,
        leadingDistribution: TextLeadingDistribution.even,
      );
}
