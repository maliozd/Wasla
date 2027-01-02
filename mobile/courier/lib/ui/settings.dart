import 'package:flutter/material.dart';

import '../store/courier_database.dart';
import 'outside.dart';

/// How the app looks and which language it speaks. Both follow the phone until the courier says otherwise.
class Settings extends ChangeNotifier {
  Settings(this._db);

  final CourierDatabase _db;

  static const appearanceName = 'appearance';
  static const languageName = 'language';
  static const mapAppName = 'map_app';

  /// Each language under its own name: whoever looks for theirs may not read the present one.
  static const languages = {'tr': 'Türkçe', 'en': 'English', 'ar': 'العربية', 'ru': 'Русский'};

  ThemeMode appearance = ThemeMode.system;

  /// Null: the phone's.
  String? language;

  /// The app that always leads the way. Null: ask every time.
  MapApp? mapApp;

  Future<void> read() async {
    final (appearanceText, languageText, mapAppText) = await _db.read(
      (db) => (db.fact(appearanceName), db.fact(languageName), db.fact(mapAppName)),
    );
    appearance = ThemeMode.values.asNameMap()[appearanceText] ?? ThemeMode.system;
    language = languages.containsKey(languageText) ? languageText : null;
    mapApp = MapApp.values.asNameMap()[mapAppText];
    notifyListeners();
  }

  Future<void> setAppearance(ThemeMode mode) async {
    appearance = mode;
    notifyListeners();
    await _db.write((txn) => txn.setFact(appearanceName, mode == ThemeMode.system ? null : mode.name));
  }

  Future<void> setLanguage(String? code) async {
    language = code;
    notifyListeners();
    await _db.write((txn) => txn.setFact(languageName, code));
  }

  Future<void> setMapApp(MapApp? app) async {
    mapApp = app;
    notifyListeners();
    await _db.write((txn) => txn.setFact(mapAppName, app?.name));
  }
}
