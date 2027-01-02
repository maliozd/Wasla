import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'package:flutter/widgets.dart';

import 'api/courier_api.dart';
import 'app.dart';
import 'connection/token_safe.dart';
import 'screens/home_screen.dart';
import 'store/courier_database.dart';
import 'sync/background.dart';
import 'sync/session.dart';
import 'sync/sync.dart';
import 'ui/settings.dart';

/// Opens the phone's own storage and shows the app. [api] and [home] are for the trial builds in tool/trial.
Future<void> startCourier({CourierApi? api, Widget home = const HomeScreen()}) async {
  WidgetsFlutterBinding.ensureInitialized();
  await SystemChrome.setPreferredOrientations([DeviceOrientation.portraitUp]);
  LicenseRegistry.addLicense(_fontLicences);
  await PhoneBackgroundWork.initialize();

  final db = await CourierDatabase.open();
  final settings = Settings(db);
  await settings.read();
  final session = Session(
    Sync(db: db, api: api ?? CourierApi(), tokens: const PhoneTokenSafe()),
    const PhoneBackgroundWork(),
  );
  await session.start();
  runApp(CourierApp(session: session, settings: settings, home: home));
}

Stream<LicenseEntry> _fontLicences() async* {
  for (final (font, file) in [('Figtree', 'Figtree-OFL'), ('Barlow Semi Condensed', 'BarlowSemiCondensed-OFL')]) {
    yield LicenseEntryWithLineBreaks([font], await rootBundle.loadString('assets/fonts/$file.txt'));
  }
}
