import 'package:courier/store/courier_database.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:sqlite3/sqlite3.dart';

import 'support/phone.dart';

void main() {
  late TestPhone phone;

  setUp(() async => phone = await TestPhone.create());
  tearDown(() => phone.dispose());

  test('what a transaction began is undone when it fails, and the file is free again', () async {
    final page = await phone.startApp();
    final background = await phone.startApp();
    await page.write((txn) => txn.setFact('kept', 'yes'));

    await expectLater(
      background.write((txn) {
        txn.setFact('kept', 'no');
        throw const FormatException();
      }),
      throwsFormatException,
    );

    expect(await page.read((db) => db.fact('kept')), 'yes');
  });

  test('a transaction that would wait for something is refused and leaves nothing behind', () async {
    final page = await phone.startApp();
    final background = await phone.startApp();

    await expectLater(background.write((txn) async => txn.setFact('half', 'yes')), throwsStateError);

    expect(await page.read((db) => db.fact('half')), isNull);
  });

  test('the page waits while another has the file, without standing still', () async {
    final page = await phone.startApp();
    final other = sqlite3.open(phone.file.path)..execute('BEGIN EXCLUSIVE');
    addTearDown(other.close);

    var ticks = 0;
    final press = page.write((txn) => txn.setFact('pressed', 'yes'));
    while (ticks < 5) {
      await Future<void>.delayed(const Duration(milliseconds: 10));
      ticks++;
    }
    other.execute('COMMIT');
    await press;

    expect(await page.read((db) => db.fact('pressed')), 'yes');
  });

  test('the page and the background work open the file at the same moment', () async {
    final apps = await Future.wait([for (var i = 0; i < 4; i++) phone.startApp()]);
    await Future.wait([for (final (i, app) in apps.indexed) app.write((txn) => txn.setFact('app$i', 'yes'))]);

    expect(await apps.first.read((db) => db.select("SELECT name FROM fact WHERE name LIKE 'app%'")), hasLength(4));
  });

  test('a file that nobody can read any more is begun anew', () async {
    await phone.file.writeAsString('not a database, ' * 500);

    final app = await phone.startApp();

    expect(await app.read((db) => db.select('SELECT * FROM step')), isEmpty);
  });
}
