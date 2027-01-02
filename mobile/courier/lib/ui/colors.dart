import 'package:flutter/material.dart';

import 'type.dart';

/// The colours of the design, by what they are for (Figma "Temeller"). One set for the day, one for the night.
@immutable
class CourierColors extends ThemeExtension<CourierColors> {
  const CourierColors({
    required this.screen,
    required this.raised,
    required this.muted,
    required this.selected,
    required this.plate,
    required this.plateText,
    required this.plateSubtext,
    required this.keyline,
    required this.door,
    required this.doorText,
    required this.action,
    required this.actionPressed,
    required this.actionText,
    required this.text,
    required this.textSecondary,
    required this.accent,
    required this.line,
    required this.control,
    required this.warning,
    required this.warningBackground,
    required this.danger,
    required this.dangerBackground,
    required this.routeRest,
    required this.success,
    required this.successBackground,
    required this.info,
    required this.infoBackground,
  });

  final Color screen;
  final Color raised;
  final Color muted;
  final Color selected;
  final Color plate;
  final Color plateText;
  final Color plateSubtext;
  final Color keyline;
  final Color door;
  final Color doorText;
  final Color action;
  final Color actionPressed;
  final Color actionText;
  final Color text;
  final Color textSecondary;
  final Color accent;
  final Color line;
  final Color control;
  final Color warning;
  final Color warningBackground;
  final Color danger;
  final Color dangerBackground;
  final Color routeRest;
  final Color success;
  final Color successBackground;
  final Color info;
  final Color infoBackground;

  static const day = CourierColors(
    screen: Color(0xFFFFFEFA),
    raised: Color(0xFFFFFFFF),
    muted: Color(0xFFF4F0E9),
    selected: Color(0xFFFBE9DF),
    plate: Color(0xFF28231F),
    plateText: Color(0xFFFFFEFA),
    plateSubtext: Color(0xFFD3CABD),
    keyline: Color(0xFF5A534C),
    door: Color(0xFFE87342),
    doorText: Color(0xFF28231F),
    action: Color(0xFF28231F),
    actionPressed: Color(0xFF4A423B),
    actionText: Color(0xFFFFFEFA),
    text: Color(0xFF28231F),
    textSecondary: Color(0xFF5A534C),
    accent: Color(0xFFB94F2A),
    line: Color(0xFFD3CABD),
    control: Color(0xFF8C8378),
    warning: Color(0xFF7A4B00),
    warningBackground: Color(0xFFFBEBC8),
    danger: Color(0xFFA5281F),
    dangerBackground: Color(0xFFFBE5E2),
    routeRest: Color(0xFFD3CABD),
    success: Color(0xFF1B6B43),
    successBackground: Color(0xFFE2F1E7),
    info: Color(0xFF1F55A8),
    infoBackground: Color(0xFFE4EDFA),
  );

  static const night = CourierColors(
    screen: Color(0xFF1B1916),
    raised: Color(0xFF23201C),
    muted: Color(0xFF2C2824),
    selected: Color(0xFF3A281F),
    plate: Color(0xFF36312B),
    plateText: Color(0xFFF6F1E8),
    plateSubtext: Color(0xFFB1A89C),
    keyline: Color(0xFF787066),
    door: Color(0xFFE87342),
    doorText: Color(0xFF1B1916),
    action: Color(0xFFE6DFD4),
    actionPressed: Color(0xFFB1A89C),
    actionText: Color(0xFF1B1916),
    text: Color(0xFFE6DFD4),
    textSecondary: Color(0xFFB1A89C),
    accent: Color(0xFFF0895C),
    line: Color(0xFF36312B),
    control: Color(0xFF787066),
    warning: Color(0xFFE8BA4E),
    warningBackground: Color(0xFF3A301B),
    danger: Color(0xFFF29595),
    dangerBackground: Color(0xFF3D2725),
    routeRest: Color(0xFF4A443C),
    success: Color(0xFF7FCB9A),
    successBackground: Color(0xFF26342A),
    info: Color(0xFF92B9EE),
    infoBackground: Color(0xFF262E39),
  );

  @override
  CourierColors copyWith() => this;

  /// Day and night change at once: nothing of the app is ever between the two.
  @override
  CourierColors lerp(CourierColors? other, double t) => t < 0.5 || other == null ? this : other;
}

extension ColorsOfContext on BuildContext {
  CourierColors get colors => Theme.of(this).extension<CourierColors>()!;
}

ThemeData courierTheme(Brightness brightness) {
  final colors = brightness == Brightness.dark ? CourierColors.night : CourierColors.day;
  return ThemeData(
    brightness: brightness,
    fontFamily: 'Figtree',
    fontFamilyFallback: bodyFallback,
    scaffoldBackgroundColor: colors.screen,
    colorScheme: ColorScheme.fromSeed(
      seedColor: colors.door,
      brightness: brightness,
      primary: colors.action,
      onPrimary: colors.actionText,
      surface: colors.screen,
      onSurface: colors.text,
      error: colors.danger,
    ),
    splashFactory: NoSplash.splashFactory,
    highlightColor: Colors.transparent,
    extensions: [colors],
  );
}
