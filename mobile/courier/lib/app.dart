import 'package:flutter/material.dart';

import 'l10n/texts.dart';
import 'screens/home_screen.dart';
import 'sync/session.dart';
import 'ui/colors.dart';
import 'ui/settings.dart';

/// Hands the session and the settings down to every screen, and rebuilds them when something changes.
class AppScope extends InheritedNotifier<Listenable> {
  AppScope({required this.session, required this.settings, required super.child, super.key})
    : super(notifier: Listenable.merge([session, settings]));

  final Session session;
  final Settings settings;

  static AppScope of(BuildContext context) => context.dependOnInheritedWidgetOfExactType<AppScope>()!;

  /// Without following the changes, for what a press does.
  static AppScope read(BuildContext context) => context.getInheritedWidgetOfExactType<AppScope>()!;
}

class CourierApp extends StatefulWidget {
  const CourierApp({required this.session, required this.settings, this.home = const HomeScreen(), super.key});

  final Session session;
  final Settings settings;
  final Widget home;

  @override
  State<CourierApp> createState() => _CourierAppState();
}

class _CourierAppState extends State<CourierApp> {
  late final AppLifecycleListener _lifecycle;

  @override
  void initState() {
    super.initState();
    _lifecycle = AppLifecycleListener(onShow: widget.session.opened, onHide: widget.session.closed);
    widget.session.opened();
  }

  @override
  void dispose() {
    _lifecycle.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => AppScope(
    session: widget.session,
    settings: widget.settings,
    child: Builder(
      builder: (context) {
        final settings = AppScope.of(context).settings;
        return MaterialApp(
          title: 'Wasla Kurye',
          debugShowCheckedModeBanner: false,
          theme: courierTheme(Brightness.light),
          darkTheme: courierTheme(Brightness.dark),
          themeMode: settings.appearance,
          themeAnimationDuration: Duration.zero,
          locale: settings.language == null ? null : Locale(settings.language!),
          localizationsDelegates: Texts.localizationsDelegates,
          // The first one is what a phone in any other language gets: Turkish.
          supportedLocales: [for (final code in Settings.languages.keys) Locale(code)],
          home: widget.home,
        );
      },
    ),
  );
}
