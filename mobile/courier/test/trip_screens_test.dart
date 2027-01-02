import 'package:courier/screens/home_screen.dart';
import 'package:courier/trip/trip_notes.dart';
import 'package:courier/ui/outside.dart';
import 'package:courier/ui/trip_parts.dart';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';

import 'support/letters.dart';
import 'support/screens.dart';
import 'support/server.dart';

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

  group('on the road', () {
    late StillOutside outside;

    setUp(() {
      outside = StillOutside();
      Outside.phone = outside;
    });
    tearDown(() => Outside.phone = const Outside());

    StillSession onTheWay() => StillSession(
      packages: [
        testPackage('a', state: 'on_the_way'),
        ...threePackages('on_the_way').skip(1),
      ],
    );

    testWidgets('the door has what the door needs, and the road has not', (tester) async {
      await open(tester, onTheWay());
      expect(find.text('24 dk oldu', findRichText: true), findsOneWidget);
      expect(find.text('₺340,00'), findsNothing);
      await press(tester, 'Kapı');
      expect(find.textContaining('340,00'), findsOneWidget);
      expect(find.textContaining('para üstü'), findsOneWidget);
      expectLettersOnScreen(tester, 'tr');
      expect(find.text('Zili çalmayın'), findsOneWidget);
      expect(find.text('Hesap'), findsNothing);
    });

    testWidgets('a delivery names the money and the one it was handed to', (tester) async {
      final session = onTheWay();
      await open(tester, session);
      await press(tester, 'Kapı');
      await press(tester, 'Teslim ettim');
      expect(find.text('Paketi vermeden nakit al'), findsOneWidget);
      await press(tester, 'Vazgeç');
      expect(session.calls, isEmpty);

      await press(tester, 'Teslim ettim');
      await press(tester, 'Güvenliğe ya da kapıcıya');
      expect(session.calls, ['delivered a security_or_doorman']);
      expect(find.textContaining('teslim edildi'), findsOneWidget);
      expect(find.text('Sıradaki durak'), findsOneWidget);
      expect(find.text('Deneme Cad. No:52 K:1 D:2'), findsOneWidget);
    });

    testWidgets('only an online payment is called paid', (tester) async {
      for (final (method, toCollect, short, atDoor) in [
        ('online', false, 'Online ödendi', 'Online ödendi'),
        ('cash', false, 'Fişe bak', 'Bilgi gelmedi, fişe bak'),
        ('card', false, 'Fişe bak', 'Bilgi gelmedi, fişe bak'),
        ('unknown', false, 'Fişe bak', 'Bilgi gelmedi, fişe bak'),
      ]) {
        final payment = {'method': method, 'toCollect': toCollect};
        final given = packageWith('a', number: '149', state: 'given', payment: payment);
        await open(tester, StillSession(packages: [given]));
        expect(find.textContaining(short), findsOneWidget, reason: method);

        await open(
          tester,
          StillSession(
            packages: [
              {...given, 'state': 'on_the_way'},
            ],
          ),
        );
        await press(tester, 'Kapı');
        expect(find.text(atDoor), findsOneWidget, reason: method);
        await press(tester, 'Teslim ettim');
        expect(find.text(atDoor), findsNWidgets(method == 'online' ? 1 : 2), reason: method);
        await press(tester, 'Vazgeç');
      }
    });

    testWidgets('a report that is taken back leads to the same door', (tester) async {
      final session = onTheWay();
      await open(tester, session);
      await press(tester, 'Kapı');
      await press(tester, 'Teslim ettim');
      await press(tester, 'Müşteriye');
      expect(find.bySemanticsLabel('Geri al'), findsOneWidget);
      await press(tester, 'Geri al');
      expect(session.calls.last, 'takeBack a');
      expect(find.text('Teslim ettim'), findsOneWidget);
      expect(find.text('Deneme Sokağı'), findsOneWidget);
    });

    testWidgets('the next stop begins with its road when the ten seconds are over', (tester) async {
      final session = onTheWay();
      await open(tester, session);
      await press(tester, 'Kapı');
      await press(tester, 'Teslim ettim');
      await press(tester, 'Müşteriye');
      session.goOn();
      await tester.pumpAndSettle();
      expect(find.text('Yol tarifi'), findsOneWidget);
      expect(find.text('Teslim ettim'), findsNothing);
    });

    testWidgets('a reason is needed for "I couldn\'t deliver", and the calls stand beside it', (tester) async {
      final at = DateTime(2027, 1, 2, 14, 36).millisecondsSinceEpoch;
      final session = onTheWay()
        ..notes = TripNotes(
          calls: {
            'a': [at, at + 180000],
          },
        );
      await open(tester, session);
      await press(tester, 'Kapı');
      await press(tester, 'Teslim edemedim');
      expect(find.textContaining('2 kez aradın'), findsOneWidget);
      expect(find.textContaining('14:39'), findsOneWidget);
      await press(tester, 'Müşteriye ulaşamadım');
      expect(session.calls, ['undelivered a customer_unreachable']);
      expect(find.textContaining('restorana dönecek'), findsOneWidget);
    });

    testWidgets('a call shows the code first and is remembered', (tester) async {
      final session = onTheWay();
      await open(tester, session);
      await press(tester, 'Ara');
      expect(find.text('418'), findsOneWidget);
      expect(find.textContaining('platformun numarası'), findsOneWidget);
      expect(outside.opened, isEmpty);
      await press(tester, 'Ara');
      expect(outside.opened.single.toString(), 'tel:08500000000');
      expect(session.calls, ['called a']);
    });

    testWidgets('without the customer\'s number the restaurant is called', (tester) async {
      await open(tester, StillSession(packages: twoPackages));
      await press(tester, 'Restoran');
      expect(outside.opened.single.toString(), 'tel:03240000000');
    });

    testWidgets('one app opens at once, of several the courier chooses and it is remembered', (tester) async {
      await open(tester, StillSession(packages: [...threePackages('on_the_way').skip(1)]));
      await press(tester, 'Yol tarifi');
      expect(outside.opened.single.queryParameters['destination'], 'Deneme Cad. No:52 K:1 D:2');

      final both = StillOutside(yandex: true);
      Outside.phone = both;
      await press(tester, 'Yol tarifi');
      expect(both.opened, isEmpty);
      await press(tester, 'Yandex Navigasyon');
      await press(tester, 'Yol tarifi');
      expect([for (final address in both.opened) address.scheme], ['yandexnavi', 'yandexnavi']);
    });

    testWidgets('the order can be changed on the way', (tester) async {
      final session = onTheWay();
      await open(tester, session);
      await tester.tap(find.byType(ProgressLine));
      await tester.pumpAndSettle();
      expect(find.text('3 durak kaldı'), findsOneWidget);
      await press(tester, 'Sırayı değiştir');
      await tester.tap(find.bySemanticsLabel('152, yukarı taşı'));
      await tester.pumpAndSettle();
      await press(tester, 'Sırayı kaydet');
      expect(session.calls, ['route a c b']);
    });

    testWidgets('the end of the trip adds up the cash, and its button waits for the finger', (tester) async {
      final session = StillSession(
        packages: [
          endedPackage('a', '149', payment: {'method': 'cash', 'amount': 285.5}),
          endedPackage('b', '150', payment: {'method': 'cash', 'amount': 120}),
          endedPackage('c', '151', payment: {'method': 'card', 'amount': 70}),
          endedPackage('d', '152', state: 'cancelled', payment: {'method': 'cash', 'amount': 1000}),
          // Paid already, or not known to be open: nobody gave the courier money for these.
          endedPackage('e', '153', payment: {'method': 'online', 'toCollect': false, 'amount': 2000}),
          endedPackage('f', '154', payment: {'method': 'cash', 'toCollect': false, 'amount': 4000}),
        ],
      );
      await open(tester, session);
      expect(find.textContaining('405,50'), findsOneWidget);
      expect(find.textContaining(RegExp('149.*ve.*150.*numaralı')), findsOneWidget);
      expect(find.textContaining('70,00'), findsOneWidget);
      expect(find.textContaining('1 paket geri dönüyor'), findsOneWidget);
      // pumpAndSettle does not wait for a timer.
      await press(tester, 'Paketi geri verdim');
      expect(session.calls, isEmpty);
      await tester.pump(const Duration(seconds: 3));
      await press(tester, 'Paketi geri verdim');
      expect(session.calls, ['closeTrip']);
      expect(find.text('Teslimat bekleniyor'), findsOneWidget);
    });
  });

  group('something went wrong', () {
    /// A message takes no press in its first second.
    Future<void> answer(WidgetTester tester, String text) async {
      await tester.pump(const Duration(seconds: 1));
      await press(tester, text);
    }

    Future<StillSession> openWith(WidgetTester tester, String name) async {
      final session = everyScreen[name]!.$2 as StillSession;
      await open(tester, session);
      return session;
    }

    testWidgets('a cancelled stop has the whole screen, and then the next one is there', (tester) async {
      final session = await openWith(tester, 'cancelled');
      expect(find.text('Teslim ettim'), findsNothing);
      await press(tester, 'Sıradaki durağa geç');
      expect(session.calls, isEmpty, reason: 'it came up under the finger');
      await answer(tester, 'Sıradaki durağa geç');
      expect(session.calls, ['acknowledge']);
      expect(find.text('Yol tarifi'), findsOneWidget);
    });

    testWidgets('a message makes room for itself', (tester) async {
      final session = StillSession(packages: threePackages('on_the_way'));
      await open(tester, session);
      await press(tester, 'Kapı');
      await press(tester, 'Teslim ettim');
      session.packages = [
        endedPackage('a', '149', state: 'cancelled', by: 'platform'),
        ...threePackages('on_the_way').skip(1),
      ];
      await tester.pumpAndSettle();
      expect(find.text('Paketi kime verdin?'), findsNothing);
      expect(find.textContaining('iptal edildi'), findsOneWidget);
    });

    testWidgets('a refused departure can be tried again', (tester) async {
      final session = await openWith(tester, 'refused');
      expect(find.textContaining('Trendyol Go'), findsWidgets);
      expect(find.text('Yola çıktı'), findsNWidgets(2));
      await answer(tester, 'Tekrar dene');
      expect(session.calls, ['acknowledge', 'leave b']);
    });

    testWidgets('or the package stays, and the restaurant hears why', (tester) async {
      final session = await openWith(tester, 'refused');
      await tester.pump(const Duration(seconds: 1));
      await tester.tap(find.textContaining('olmadan yola çık'));
      await tester.pumpAndSettle();
      expect(session.calls, ['acknowledge', 'refuse b platform_refused']);
    });

    testWidgets('a package that only cannot leave now stays the courier\'s', (tester) async {
      final session = await openWith(tester, 'not-possible');
      await answer(tester, 'Paketi restoranda bırak');
      expect(session.calls, ['acknowledge']);
      expect(find.text('1 teslimat var'), findsOneWidget);
    });

    testWidgets('a silent platform holds nobody up', (tester) async {
      final session = await openWith(tester, 'silent');
      await answer(tester, '3 paketle devam et');
      expect(session.calls, ['acknowledge']);
      expect(find.text('Yol tarifi'), findsOneWidget);
    });

    testWidgets('a package that left the list is named, and the line goes by itself', (tester) async {
      final session = await openWith(tester, 'gone');
      expect(find.textContaining('listenden çıkarıldı'), findsOneWidget);
      await tester.pump(const Duration(seconds: 30));
      await tester.pumpAndSettle();
      expect(session.calls, ['acknowledgeGone']);
      expect(find.textContaining('listenden çıkarıldı'), findsNothing);
    });
  });
}
