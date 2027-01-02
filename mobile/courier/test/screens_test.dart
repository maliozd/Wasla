import 'package:courier/round/courier_package.dart';
import 'package:courier/connection/connection_store.dart';
import 'package:courier/screens/home_screen.dart';
import 'package:courier/sync/session.dart';
import 'package:courier/ui/parts.dart';
import 'package:courier/ui/plates.dart';
import 'package:courier/ui/settings.dart';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';

import 'support/letters.dart';
import 'support/screens.dart';

void main() {
  void phone(WidgetTester tester, {Size size = const Size(390, 844), double text = 1}) {
    tester.view
      ..devicePixelRatio = 1
      ..physicalSize = size;
    tester.platformDispatcher.textScaleFactorTestValue = text;
    addTearDown(tester.view.reset);
    addTearDown(tester.platformDispatcher.clearAllTestValues);
  }

  // A text that does not fit is an error of the framework, and with it of the test.
  for (final language in Settings.languages.keys) {
    for (final name in everyScreen.keys) {
      testWidgets('$name fits in $language, with every letter: on a small phone, and in large type', (tester) async {
        for (final (size, text) in [(const Size(320, 568), 1.0), (const Size(390, 844), 2.0)]) {
          phone(tester, size: size, text: text);
          final (screen, session) = everyScreen[name]!;
          await tester.pumpWidget(appWith(screen, session, language: language));
          await tester.pump();
          expect(tester.takeException(), isNull, reason: '$size $text');
          expectLettersOnScreen(tester, language);
          await tester.pumpWidget(const SizedBox());
        }
      });
    }
  }

  testWidgets('a typed code shows the restaurant and the courier first, and only then connects', (tester) async {
    phone(tester);
    final session = StillSession(signedIn: false);
    await tester.pumpWidget(appWith(const HomeScreen(), session));

    await tester.tap(find.text('Kodu elle yaz'));
    await tester.pumpAndSettle();
    await tester.enterText(find.byType(TextField), '418 207');
    await tester.pumpAndSettle();

    expect(find.textContaining('Okan Örnek'), findsOneWidget);
    expect(find.text('Kurgu Ocakbaşı'), findsOneWidget);
    expect(session.calls, ['lookAt 418207']);

    await tester.tap(find.text('Bağlan'));
    await tester.pumpAndSettle();
    expect(session.calls.last, 'connect 418207');
    expect(find.text('Teslimat bekleniyor'), findsOneWidget);
  });

  testWidgets('"not my restaurant" connects nothing and leaves the code', (tester) async {
    phone(tester);
    final session = StillSession(signedIn: false);
    await tester.pumpWidget(appWith(const HomeScreen(), session));
    await tester.tap(find.text('Kodu elle yaz'));
    await tester.pumpAndSettle();
    await tester.enterText(find.byType(TextField), '418207');
    await tester.pumpAndSettle();

    await tester.tap(find.text('Bu restoran benim değil'));
    await tester.pumpAndSettle();

    expect(session.calls, ['lookAt 418207']);
    expect(tester.widget<TextField>(find.byType(TextField)).controller!.text, isEmpty);
  });

  testWidgets('a wrong code says so in words', (tester) async {
    phone(tester);
    final session = StillSession(signedIn: false)..codeFailure = CodeFailure.invalid;
    await tester.pumpWidget(appWith(const HomeScreen(), session));
    await tester.tap(find.text('Kodu elle yaz'));
    await tester.pumpAndSettle();
    await tester.enterText(find.byType(TextField), '482913');
    await tester.pumpAndSettle();

    expect(find.textContaining('geçersiz'), findsOneWidget);
  });

  testWidgets('signing out asks first, and says what was not sent yet', (tester) async {
    phone(tester);
    final session = StillSession(waiting: 2);
    await tester.pumpWidget(appWith(const HomeScreen(), session));
    await tester.tap(find.text('Hesap'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Çıkış yap'));
    await tester.pumpAndSettle();

    expect(find.textContaining('2 işlem daha gönderilmedi'), findsOneWidget);
    expect(session.calls, isEmpty);

    await tester.tap(find.widgetWithText(CourierButton, 'Çıkış yap').last);
    await tester.pumpAndSettle();
    expect(session.calls, ['signOut']);
    expect(find.text('Restoranına bağlan'), findsOneWidget);
  });

  testWidgets('not connected on the way: the numbers stay until the packages are back', (tester) async {
    phone(tester);
    final session = StillSession(obstacle: Obstacle.notConnected, packages: twoPackages);
    await tester.pumpWidget(appWith(const HomeScreen(), session));
    expect(find.text('149'), findsOneWidget);
    expect(find.text('151'), findsOneWidget);

    await tester.tap(find.text('Paketleri bıraktım'));
    await tester.pumpAndSettle();
    expect(find.text('Bağlantın kesildi'), findsOneWidget);
  });

  testWidgets('without an answer the last list is opened only when asked for', (tester) async {
    phone(tester);
    final session = StillSession(
      readNow: false,
      failed: true,
      readAt: DateTime(2027, 1, 2, 14, 20),
      packages: threePackages('given'),
      notes: allTaken,
    );
    await tester.pumpWidget(appWith(const HomeScreen(), session));
    expect(find.textContaining('14:20'), findsOneWidget);

    await tester.tap(find.text('Son listeyi aç'));
    await tester.pumpAndSettle();
    expect(find.text('149'), findsOneWidget);
    expect(find.text('Bağlantı yok'), findsOneWidget);
  });

  testWidgets('on the way the addresses are there without internet and without a question', (tester) async {
    phone(tester);
    await tester.pumpWidget(
      appWith(const HomeScreen(), StillSession(readNow: false, failed: true, packages: twoPackages)),
    );
    expect(find.text('Çınar Sokağı'), findsOneWidget);
  });

  testWidgets('a screen reader hears a plate as one sentence', (tester) async {
    phone(tester);
    final semantics = tester.ensureSemantics();
    await tester.pumpWidget(appWith(const Center(child: AddressPlate(streetAddress)), StillSession()));
    expect(find.bySemanticsLabel('Örnek Mahallesi, Çınar Sokağı 14, Kat 3, Daire 8'), findsOneWidget);
    semantics.dispose();
  });

  testWidgets('a name keeps its own direction on an Arabic screen', (tester) async {
    phone(tester);
    final (screen, session) = everyScreen['packages']!;
    await tester.pumpWidget(appWith(screen, session, language: 'ar'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('الباب'));
    await tester.pumpAndSettle();

    final name = tester.widget<Text>(find.text('Deniz A.').first);
    expect(name.textDirection, TextDirection.ltr);
    expect(name.textAlign, TextAlign.right);
  });

  testWidgets('a long house number gets a wider door, and a short one the drawn width', (tester) async {
    phone(tester);
    Future<double> door(String number) async {
      final address = Address(text: 'Çınar Sokağı $number', street: 'Çınar Sokağı', houseNumber: number);
      await tester.pumpWidget(appWith(Scaffold(body: AddressPlate(address)), StillSession()));
      return tester.getSize(find.ancestor(of: find.text(number), matching: find.byType(IntrinsicWidth)).first).width;
    }

    // One letter of the test font is as wide as two digits of the real one.
    expect(await door('7'), 108);
    expect(await door('1482/B-14'), greaterThan(108));
  });

  testWidgets('an address that came as one text is shown as it came, also in Arabic', (tester) async {
    phone(tester);
    await tester.pumpWidget(
      appWith(
        const Scaffold(body: AddressPlate(longAddress, size: PlateSize.door)),
        StillSession(),
        language: 'ar',
      ),
    );
    final text = tester.widget<Text>(find.text(longAddress.text));
    expect(text.textDirection, TextDirection.ltr);
    expect(text.maxLines, isNull);
  });
}
