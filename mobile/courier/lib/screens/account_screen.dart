import 'dart:async';

import 'package:flutter/material.dart';

import '../app.dart';
import '../l10n/texts.dart';
import '../ui/colors.dart';
import '../ui/parts.dart';
import '../ui/settings.dart';
import '../ui/type.dart';
import 'blocked_screens.dart';

/// Whose phone this is, and what can be set (drawing 50, as far as it exists).
class AccountScreen extends StatelessWidget {
  const AccountScreen({super.key});

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final AppScope(:session, :settings) = AppScope.of(context);
    final connection = session.connection;
    final appearances = {ThemeMode.system: texts.sameAsPhone, ThemeMode.light: texts.day, ThemeMode.dark: texts.night};
    return CourierPage(
      safeBottom: false,
      children: [
        Row(
          children: [
            ExcludeSemantics(
              child: Container(
                width: 56,
                height: 56,
                alignment: Alignment.center,
                decoration: BoxDecoration(color: colors.plate, borderRadius: BorderRadius.circular(6)),
                child: Text(
                  _initials(connection?.courierName ?? ''),
                  textScaler: TextScaler.noScaling,
                  style: Type.doorSmall.copyWith(color: colors.plateText),
                ),
              ),
            ),
            const SizedBox(width: 16),
            Expanded(
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text(connection?.courierName ?? '', style: Type.titleSmall.copyWith(color: colors.text)),
                  Text(connection?.restaurantName ?? '', style: Type.textSmall.copyWith(color: colors.textSecondary)),
                ],
              ),
            ),
          ],
        ),
        const SizedBox(height: 12),
        CourierRow(
          icon: CourierIcon.appearance,
          title: texts.appearance,
          value: appearances[settings.appearance],
          onTap: () => _choose(context, texts.appearance, appearances, settings.appearance, settings.setAppearance),
        ),
        CourierRow(
          icon: CourierIcon.language,
          title: texts.language,
          value: Settings.languages[settings.language] ?? texts.sameAsPhone,
          onTap: () => _choose(
            context,
            texts.language,
            {null: texts.sameAsPhone, ...Settings.languages},
            settings.language,
            settings.setLanguage,
          ),
        ),
        if (connection?.restaurantPhone case final phone?)
          CourierRow(icon: CourierIcon.phone, title: texts.callRestaurant, onTap: () => callRestaurant(phone)),
        const SizedBox(height: 12),
        CourierButton(
          texts.signOut,
          kind: ButtonKind.text,
          icon: CourierIcon.signOut,
          onPressed: () => showCourierSheet(context, (_) => const SignOutSheet()),
        ),
      ],
    );
  }

  static String _initials(String name) {
    final words = name.trim().split(RegExp(r'\s+')).where((word) => word.isNotEmpty).toList();
    return [
      if (words.isNotEmpty) words.first.characters.first,
      if (words.length > 1) words.last.characters.first,
    ].join();
  }

  static Future<void> _choose<T>(
    BuildContext context,
    String title,
    Map<T, String> choices,
    T now,
    Future<void> Function(T) choose,
  ) => showCourierSheet(
    context,
    (sheet) => Column(
      mainAxisSize: MainAxisSize.min,
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Semantics(
          header: true,
          child: Text(title, style: Type.titleSmall.copyWith(color: sheet.colors.text)),
        ),
        const SizedBox(height: 12),
        for (final MapEntry(key: choice, value: name) in choices.entries)
          Semantics(
            button: true,
            selected: choice == now,
            child: GestureDetector(
              behavior: HitTestBehavior.opaque,
              onTap: () {
                Navigator.of(sheet).pop();
                unawaited(choose(choice));
              },
              child: Container(
                constraints: const BoxConstraints(minHeight: 56),
                padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 8),
                decoration: BoxDecoration(
                  color: choice == now ? sheet.colors.selected : null,
                  borderRadius: BorderRadius.circular(12),
                ),
                child: Row(
                  children: [
                    Expanded(
                      child: Text(
                        name,
                        style: (choice == now ? Type.subtitle : Type.text).copyWith(color: sheet.colors.text),
                      ),
                    ),
                    if (choice == now) const Sign(CourierIcon.done),
                  ],
                ),
              ),
            ),
          ),
      ],
    ),
  );
}

Future<void> showCourierSheet(BuildContext context, WidgetBuilder content) => showModalBottomSheet<void>(
  context: context,
  isScrollControlled: true,
  useSafeArea: true,
  backgroundColor: context.colors.screen,
  shape: const RoundedRectangleBorder(borderRadius: BorderRadius.vertical(top: Radius.circular(20))),
  builder: (sheet) => SafeArea(
    child: SingleChildScrollView(padding: const EdgeInsets.fromLTRB(20, 24, 20, 16), child: content(sheet)),
  ),
);

/// Everything of this phone goes at once, so it asks first, and says what has not been sent yet.
class SignOutSheet extends StatelessWidget {
  const SignOutSheet({super.key});

  @override
  Widget build(BuildContext context) {
    final colors = context.colors;
    final texts = Texts.of(context);
    final session = AppScope.of(context).session;
    return Column(
      mainAxisSize: MainAxisSize.min,
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Lead(texts.signOutTitle, text: texts.signOutText),
        if (session.waiting > 0) ...[
          const SizedBox(height: 16),
          Container(
            padding: const EdgeInsets.all(16),
            decoration: BoxDecoration(color: colors.warningBackground, borderRadius: BorderRadius.circular(12)),
            child: Text(
              texts.signOutWaiting(session.waiting),
              style: Type.textSmallBold.copyWith(color: colors.warning),
            ),
          ),
        ],
        const SizedBox(height: 24),
        CourierButton(
          texts.signOut,
          icon: CourierIcon.signOut,
          onPressed: () {
            Navigator.of(context).pop();
            unawaited(session.signOut());
          },
        ),
        const SizedBox(height: 8),
        CourierButton(texts.cancel, kind: ButtonKind.second, onPressed: () => Navigator.of(context).pop()),
      ],
    );
  }
}
