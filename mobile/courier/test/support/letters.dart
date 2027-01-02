import 'dart:io';
import 'dart:typed_data';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';

/// The letters the app brings in its own font files.
final Map<String, Set<int>> packagedLetters = {
  'Figtree': lettersOf('assets/fonts/Figtree.ttf'),
  // A letter counts only when both weights have it.
  'Plate': lettersOf('assets/fonts/BarlowSemiCondensed-SemiBold.ttf')
      .intersection(lettersOf('assets/fonts/BarlowSemiCondensed-Bold.ttf')),
};

/// Neither file has Arabic or Cyrillic letters: every phone that shows these languages writes them with its own font.
final Map<String, RegExp> lettersOfThePhone = {'ar': RegExp('[\u0600-\u06FF]'), 'ru': RegExp('[\u0400-\u04FF]')};

/// Marks of the writing direction and line breaks. They are not drawn.
final _unseen = RegExp('[\u200E\u200F\u202A-\u202E\u2066-\u2069\n]');

/// What of [text] no packaged font of [families] draws, apart from what the phone writes in [language].
Set<String> missingLetters(String text, Iterable<String> families, String language) => {
  for (final rune in text.replaceAll(_unseen, '').runes)
    if (String.fromCharCode(rune) case final letter
        when !families.any((family) => packagedLetters[family]?.contains(rune) ?? false) &&
            !(lettersOfThePhone[language]?.hasMatch(letter) ?? false))
      letter,
};

/// Every text on the screen, in the fonts it is really drawn with.
void expectLettersOnScreen(WidgetTester tester, String language) {
  var seen = 0;
  void look(InlineSpan span, TextStyle above) {
    if (span is! TextSpan) return;
    final style = above.merge(span.style);
    if (span.text case final text?) {
      seen++;
      final families = [?style.fontFamily, ...?style.fontFamilyFallback];
      expect(missingLetters(text, families, language), isEmpty, reason: '"$text" in $families');
    }
    for (final child in span.children ?? const <InlineSpan>[]) {
      look(child, style);
    }
  }

  for (final text in tester.widgetList<RichText>(find.byType(RichText))) {
    look(text.text, const TextStyle());
  }
  for (final field in tester.widgetList<EditableText>(find.byType(EditableText))) {
    look(TextSpan(text: field.controller.text), field.style);
  }
  expect(seen, isPositive);
}

/// The characters a TrueType file has a drawing for, from its `cmap` table in format 4.
Set<int> lettersOf(String path) {
  final data = ByteData.sublistView(File(path).readAsBytesSync());
  final tables = data.getUint16(4);
  final table = [
    for (var i = 0; i < tables; i++)
      if (data.getUint32(12 + 16 * i) == 0x636D6170) data.getUint32(12 + 16 * i + 8),
  ].single;
  final letters = <int>{};
  for (var i = 0; i < data.getUint16(table + 2); i++) {
    final start = table + data.getUint32(table + 4 + 8 * i + 4);
    if (data.getUint16(start) != 4) continue;
    final size = data.getUint16(start + 6);
    final ends = start + 14, starts = ends + size + 2, deltas = starts + size, offsets = deltas + size;
    for (var s = 0; s < size; s += 2) {
      final first = data.getUint16(starts + s), offset = data.getUint16(offsets + s);
      for (var letter = first; letter <= data.getUint16(ends + s) && letter != 0xFFFF; letter++) {
        var glyph = offset == 0 ? letter : data.getUint16(offsets + s + offset + 2 * (letter - first));
        if (offset == 0 || glyph != 0) glyph = (glyph + data.getUint16(deltas + s)) & 0xFFFF;
        if (glyph != 0) letters.add(letter);
      }
    }
  }
  return letters;
}
