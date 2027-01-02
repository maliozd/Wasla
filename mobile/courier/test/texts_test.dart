import 'dart:convert';
import 'dart:io';

import 'package:courier/api/courier_api.dart';
import 'package:flutter_test/flutter_test.dart';

void main() {
  Map<String, Object?> texts(String language) =>
      jsonDecode(File('lib/l10n/app_$language.arb').readAsStringSync()) as Map<String, Object?>;
  Map<String, String> only(Map<String, Object?> all) => {
    for (final MapEntry(:key, :value) in all.entries)
      if (!key.startsWith('@')) key: value! as String,
  };
  Set<String> placeholders(String text) => {
    for (final match in RegExp(r'\{(name|number|time|restaurant|count)\b').allMatches(text)) match[1]!,
  };

  final turkish = only(texts('tr'));

  for (final language in ['en', 'ar', 'ru']) {
    test('$language has every text, with the same places for values', () {
      final other = only(texts(language));
      expect(other.keys.toSet(), turkish.keys.toSet());
      for (final MapEntry(:key, :value) in other.entries) {
        expect(value.trim(), isNotEmpty, reason: key);
        expect(placeholders(value), placeholders(turkish[key]!), reason: key);
      }
    });
  }

  test('Arabic and Russian are written in their own letters', () {
    for (final (language, letter) in [('ar', RegExp('[\u0600-\u06FF]')), ('ru', RegExp('[\u0400-\u04FF]'))]) {
      for (final MapEntry(:key, :value) in only(texts(language)).entries) {
        expect(letter.hasMatch(value), isTrue, reason: '$language $key');
      }
    }
  });

  test('the version that is sent is the version that is built', () {
    final version = RegExp(r'^version: (\S+)\+', multiLine: true).firstMatch(File('pubspec.yaml').readAsStringSync())!;
    expect(appVersion, version[1]);
  });
}
