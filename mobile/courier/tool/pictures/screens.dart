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

import 'package:courier/screens/home_screen.dart';
import 'package:courier/sync/session.dart';

import '../../test/support/screens.dart';
import '../../test/support/server.dart';

/// What has to be pressed first, in Turkish.
const _pressed = {
  'door': ['Kapı'],
  'door-text': ['Kapı'],
  'door-missing': ['Kapı'],
  'to-whom': ['Kapı', 'Teslim ettim'],
  'why-not': ['Kapı', 'Teslim edemedim'],
  'call': ['Ara'],
  'why-not-take': ['Alamıyorum'],
  'leave-question': ['149', '151', '2 paketle yola çık'],
};

/// With everything Yemeksepeti can send.
final callable = testPackage('a', state: 'on_the_way');

(Widget, Session) _start(String name) {
  final missing = packageWith(
    'a',
    number: '149',
    state: 'on_the_way',
    name: '',
    customer: {
      'phone': null,
      'note': 'Zil bozuk, kapıyı çalın.',
      'address': {
        'text': 'Çınar Sokağı 14',
        'street': 'Çınar Sokağı',
        'houseNumber': '14',
        'floor': '3',
        'building': 'Örnek Apt.',
        'entrance': 'B',
        'doorCode': '1907#',
      },
    },
  );
  return switch (name) {
    'why-not-take' => everyScreen['offered']!,
    'leave-question' => everyScreen['pick-up']!,
    'door-text' => everyScreen['road-text']!,
    'door-missing' => (const HomeScreen(), StillSession(packages: [missing])),
    _ => (const HomeScreen(), StillSession(packages: [callable, ...threePackages('on_the_way').skip(1)])),
  };
}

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
      for (final name in [...everyScreen.keys, if (language == 'tr') ..._pressed.keys]) {
        testWidgets('$language ${appearance.name} $name', (tester) async {
          tester.view
            ..devicePixelRatio = 2
            ..physicalSize = name.startsWith('plates') ? const Size(780, 3700) : const Size(780, 1688)
            ..padding = const FakeViewPadding(top: 94, bottom: 52);
          addTearDown(tester.view.reset);
          final (screen, session) = everyScreen[name] ?? _start(name);
          final key = GlobalKey();
          await tester.pumpWidget(
            RepaintBoundary(
              key: key,
              child: appWith(screen, session, appearance: appearance, language: language),
            ),
          );
          await tester.runAsync(() => Future<void>.delayed(const Duration(milliseconds: 60)));
          await tester.pumpAndSettle();
          for (final text in _pressed[name] ?? const <String>[]) {
            await tester.tap(find.text(text).last);
            await tester.pumpAndSettle();
          }
          // The buttons that take no press at first do by now.
          await tester.pump(const Duration(seconds: 3));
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
