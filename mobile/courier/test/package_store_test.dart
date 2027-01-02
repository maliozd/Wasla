import 'dart:convert';
import 'dart:io';

import 'package:courier/round/courier_package.dart';
import 'package:courier/round/package_store.dart';
import 'package:flutter_test/flutter_test.dart';

import 'support/phone.dart';
import 'support/server.dart';

void main() {
  late TestPhone phone;
  late PackageStore store;

  CourierRound round(List<JsonMap> packages) => CourierRound.fromJson({'trip': null, 'packages': packages});

  setUp(() async {
    phone = await TestPhone.create();
    store = PackageStore(await phone.startApp());
  });
  tearDown(() => phone.dispose());

  /// The file, and whatever SQLite keeps beside it.
  bool onThePhone(String text) => phone.folder.listSync().whereType<File>().any(
    (file) => latin1.decode(file.readAsBytesSync()).contains(latin1.decode(utf8.encode(text))),
  );

  const secrets = ['Gizli Sokak 7', 'Deniz Ö.', '0850 000 00 00', 'Zili çalmayın', '36.8'];

  void expectNothingOfTheCustomer() {
    for (final secret in secrets) {
      expect(onThePhone(secret), isFalse, reason: secret);
    }
  }

  test('a package is read as it was stored', () async {
    final package = testPackage('a', address: 'Gizli Sokak 7');
    await store.replace(round([package]), phone.now);

    final read = (await store.read()).packages.single;
    expect(read.customer!.address.text, 'Gizli Sokak 7');
    expect(read.customer!.address.flat, '7');
    expect(read.customer!.address.longitude, 34.6);
    expect(read.payment.cashChange, 60);
    expect(read.expectedAt, DateTime.utc(2027, 1, 2, 17, 25));
    expect(onThePhone('Gizli Sokak 7'), isTrue, reason: 'the next tests look for the same bytes');
  });

  test('the customer leaves the file, not only the table, when the package ends', () async {
    await store.replace(round([testPackage('a', address: 'Gizli Sokak 7')]), phone.now);

    await store.replace(round([testPackage('a', state: 'delivered', address: 'Gizli Sokak 7')]), phone.now);

    expectNothingOfTheCustomer();
    final read = (await store.read()).packages.single;
    expect(read.customer, isNull);
    expect(read.payment.cashGiven, isNull);
    expect(read.payment.amount, 340);
  });

  test('the customer leaves the file when the package is no longer in the list', () async {
    await store.replace(round([testPackage('a', address: 'Gizli Sokak 7')]), phone.now);
    await store.replace(round([]), phone.now);
    expectNothingOfTheCustomer();
  });

  test('the customer leaves the file when the phone is not connected', () async {
    await store.replace(round([testPackage('a', address: 'Gizli Sokak 7')]), phone.now);
    await store.forgetCustomers();
    expectNothingOfTheCustomer();
    expect((await store.read()).packages.single.number, '149');
  });

  test('a code the app does not know is a package without a customer', () async {
    await store.replace(round([testPackage('a', state: 'something_new', address: 'Gizli Sokak 7')]), phone.now);
    expectNothingOfTheCustomer();
  });

  group('without an answer for twelve hours the customers are deleted', () {
    setUp(() => store.replace(round([testPackage('a', address: 'Gizli Sokak 7')]), phone.now));

    test('not before', () async {
      phone.wait(const Duration(hours: 11, minutes: 59));
      expect(await store.forgetUnanswered(phone.now), isFalse);
      expect(await store.hasCustomers(), isTrue);
    });

    test('whatever the clock says', () async {
      phone
        ..wait(const Duration(hours: 12))
        ..setWallClock(const Duration(days: -3));
      expect(await store.forgetUnanswered(phone.now), isTrue);
      expectNothingOfTheCustomer();
    });

    test('also when the phone was off', () async {
      phone.restart(off: const Duration(hours: 13));
      expect(await store.forgetUnanswered(phone.now), isTrue);
      expectNothingOfTheCustomer();
    });
  });
}
