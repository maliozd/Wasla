// Draws every screen of the app into PNG files, with its real fonts: each state, by day and by night.
//
//   flutter test tool/pictures/screens.dart --dart-define=PICTURES=<an existing folder>
//
// Not a test of anything. It uses the test runner because that draws without a phone. Arabic and Russian are missing:
// the phone's own fonts write them, and the runner has none. See those on a phone.
import 'dart:io';
import 'dart:ui' as ui;

import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';

import '../../test/support/screens.dart';

const _folder = String.fromEnvironment('PICTURES');

void main() {
  setUpAll(() async {
    Future<void> load(String family, List<String> files) async {
      final loader = FontLoader(family);
      for (final file in files) {
        loader.addFont(File(file).readAsBytes().then((bytes) => ByteData.sublistView(bytes)));
      }
      await loader.load();
    }

    await load('Figtree', ['assets/fonts/Figtree.ttf']);
    await load('Plate', ['assets/fonts/BarlowSemiCondensed-SemiBold.ttf', 'assets/fonts/BarlowSemiCondensed-Bold.ttf']);
  });

  for (final language in const ['tr', 'en']) {
    for (final appearance in [ThemeMode.light, ThemeMode.dark]) {
      for (final name in everyScreen.keys) {
        testWidgets('$language ${appearance.name} $name', (tester) async {
          tester.view
            ..devicePixelRatio = 2
            ..physicalSize = name.startsWith('plates') ? const Size(780, 3700) : const Size(780, 1688)
            ..padding = const FakeViewPadding(top: 94, bottom: 52);
          addTearDown(tester.view.reset);
          final (screen, session) = everyScreen[name]!;
          final key = GlobalKey();
          await tester.pumpWidget(
            RepaintBoundary(
              key: key,
              child: appWith(screen, session, appearance: appearance, language: language),
            ),
          );
          await tester.runAsync(() => Future<void>.delayed(const Duration(milliseconds: 60)));
          await tester.pumpAndSettle();
          await tester.runAsync(() async {
            final boundary = key.currentContext!.findRenderObject()! as RenderRepaintBoundary;
            final image = await boundary.toImage(pixelRatio: 2);
            final bytes = await image.toByteData(format: ui.ImageByteFormat.png);
            final day = appearance == ThemeMode.light ? 'gunduz' : 'gece';
            await File('$_folder/$language-$day-$name.png').writeAsBytes(bytes!.buffer.asUint8List());
          });
        });
      }
    }
  }
}
