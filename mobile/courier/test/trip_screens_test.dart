import 'package:courier/screens/home_screen.dart';
import 'package:courier/trip/trip_notes.dart';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';

import 'support/screens.dart';

void main() {
  Future<void> open(WidgetTester tester, StillSession session, {String language = 'tr'}) async {
    tester.view
      ..devicePixelRatio = 1
      ..physicalSize = const Size(390, 844);
    addTearDown(tester.view.reset);
    await tester.pumpWidget(appWith(const HomeScreen(), session, language: language));
    await tester.pumpAndSettle();
  }

  Future<void> press(WidgetTester tester, String text) async {
    await tester.tap(find.text(text).last);
    await tester.pumpAndSettle();
  }

  group('at the restaurant', () {
    testWidgets('a new package is answered before anything else', (tester) async {
      final session = StillSession(
        packages: threePackages('given'),
        notes: const TripNotes(taken: {'a', 'b'}),
      );
      await open(tester, session);
      expect(find.text('Kurgu Sokağı'), findsOneWidget);
      expect(find.textContaining('3. durak'), findsOneWidget);
      expect(find.text('Hesap'), findsNothing);

      await press(tester, 'Alıyorum');
      expect(session.calls, ['take c']);
      expect(find.text('3 teslimat var'), findsOneWidget);
      expect(find.text('Hesap'), findsOneWidget);
    });

    testWidgets('a reason is the answer to "I can\'t take it", and leaving the question is none', (tester) async {
      final session = StillSession(
        packages: threePackages('given'),
        notes: const TripNotes(taken: {'a', 'b'}),
      );
      await open(tester, session);
      await press(tester, 'Alamıyorum');
      await press(tester, 'Vazgeç');
      expect(session.calls, isEmpty);

      await press(tester, 'Alamıyorum');
      await press(tester, 'Aracımda sorun var');
      expect(session.calls, ['refuse c vehicle_problem']);
      expect(find.text('2 teslimat var'), findsOneWidget);
    });

    testWidgets('only what was ticked leaves, and only after the question', (tester) async {
      final session = StillSession(packages: threePackages('given'), notes: allTaken);
      await open(tester, session);
      await press(tester, 'Paketleri al');
      expect(find.text('Henüz paket işaretlemedin.'), findsOneWidget);
      await press(tester, 'Yola çık');
      expect(find.text('Yola çıkıyorum'), findsNothing);

      await press(tester, '149');
      await press(tester, '152');
      expect(find.textContaining('151'), findsNWidgets(2));
      await press(tester, '2 paketle yola çık');
      await press(tester, 'Vazgeç');
      expect(session.calls, isEmpty);

      await press(tester, '2 paketle yola çık');
      await press(tester, 'Yola çıkıyorum');
      expect(session.calls, ['leave a c']);
      expect(find.text('Gönderiliyor'), findsOneWidget);
      double top(String number) => tester.getTopLeft(find.text(number)).dy;
      expect([top('149') < top('151'), top('151') < top('152')], [true, true], reason: 'nothing moved');
    });

    testWidgets('the order of the stops is the courier\'s', (tester) async {
      final session = StillSession(packages: threePackages('given'), notes: allTaken);
      await open(tester, session);
      await press(tester, 'Paketleri al');
      for (final number in ['149', '151', '152']) {
        await press(tester, number);
      }
      await press(tester, 'Durak sırasını değiştir');
      await tester.tap(find.bySemanticsLabel('152, yukarı taşı'));
      await tester.pumpAndSettle();
      await tester.tap(find.bySemanticsLabel('152, yukarı taşı'));
      await tester.pumpAndSettle();
      await press(tester, 'Sırayı kaydet');
      expect(session.calls, ['route c a b']);

      await press(tester, '3 paketle yola çık');
      await press(tester, 'Yola çıkıyorum');
      expect(session.calls.last, 'leave c a b');
    });

    testWidgets('a package that came meanwhile can be ticked, and one that went is not in the way', (tester) async {
      final session = StillSession(packages: [...threePackages('given').take(2)], notes: allTaken);
      await open(tester, session);
      await press(tester, 'Paketleri al');
      await press(tester, '149');
      await press(tester, '151');

      session
        ..notes = const TripNotes(taken: {'a', 'b'})
        ..packages = [...threePackages('given').skip(1)];
      await tester.pumpAndSettle();
      expect(find.text('149'), findsNothing);
      await press(tester, '152');
      await press(tester, '2 paketle yola çık');
      await press(tester, 'Yola çıkıyorum');
      expect(session.calls, ['leave b c']);
    });

    testWidgets('the way back leads from the packages to the list', (tester) async {
      await open(tester, StillSession(packages: threePackages('given'), notes: allTaken));
      await press(tester, 'Paketleri al');
      await tester.binding.handlePopRoute();
      await tester.pumpAndSettle();
      expect(find.text('3 teslimat var'), findsOneWidget);
    });
  });
}
