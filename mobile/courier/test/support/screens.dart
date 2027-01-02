import 'package:courier/app.dart';
import 'package:courier/connection/connection_store.dart';
import 'package:courier/round/courier_package.dart';
import 'package:courier/screens/connect_screens.dart';
import 'package:courier/screens/home_screen.dart';
import 'package:courier/screens/scan_screen.dart';
import 'package:courier/sync/session.dart';
import 'package:courier/ui/parts.dart';
import 'package:courier/ui/plates.dart';
import 'package:courier/ui/settings.dart';
import 'package:flutter/material.dart';

import 'server.dart';

/// A session whose state is what a test says, without a phone and without a server.
class StillSession extends ChangeNotifier implements Session {
  StillSession({
    this.signedIn = true,
    this.obstacle,
    List<JsonMap> packages = const [],
    this.readNow = true,
    this.failed = false,
    this.readAt,
    this.waiting = 0,
    this.connection = const Connection(
      courierName: 'Okan Örnek',
      restaurantName: 'Kurgu Ocakbaşı',
      restaurantPhone: '0324 000 00 00',
      restaurantAddress: 'Deneme Caddesi 1',
    ),
  }) : round = CourierRound(trip: null, packages: [for (final package in packages) CourierPackage.fromJson(package)]);

  @override
  bool started = true;
  @override
  bool signedIn;
  @override
  Obstacle? obstacle;
  @override
  CourierRound round;
  @override
  bool readNow;
  @override
  bool failed;
  @override
  DateTime? readAt;
  @override
  int waiting;
  @override
  Connection? connection;

  CodeFailure? codeFailure;
  final calls = <String>[];

  @override
  Future<CodeOwner> lookAt(String code) async {
    calls.add('lookAt $code');
    if (codeFailure case final failure?) throw CodeRefused(failure);
    return CodeOwner(code: code, courierName: 'Okan Örnek', restaurantName: 'Kurgu Ocakbaşı');
  }

  @override
  Future<void> connect(CodeOwner owner) async {
    calls.add('connect ${owner.code}');
    if (codeFailure case final failure?) throw CodeRefused(failure);
    signedIn = true;
    notifyListeners();
  }

  @override
  Future<void> signOut() async {
    calls.add('signOut');
    signedIn = false;
    notifyListeners();
  }

  @override
  Future<void> packagesLeft() async {
    calls.add('packagesLeft');
    round = CourierRound.empty;
    notifyListeners();
  }

  @override
  Future<void> retry() async => calls.add('retry');

  @override
  void opened() {}

  @override
  void closed() {}

  @override
  dynamic noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

class StillSettings extends ChangeNotifier implements Settings {
  StillSettings({this.appearance = ThemeMode.light, this.language = 'tr'});

  @override
  ThemeMode appearance;
  @override
  String? language;

  @override
  Future<void> read() async {}

  @override
  Future<void> setAppearance(ThemeMode mode) async {
    appearance = mode;
    notifyListeners();
  }

  @override
  Future<void> setLanguage(String? code) async {
    language = code;
    notifyListeners();
  }
}

const streetAddress = Address(
  text: 'Çınar Sokağı 14, Örnek Mahallesi',
  street: 'Çınar Sokağı',
  houseNumber: '14',
  floor: '3',
  flat: '8',
  area: 'Örnek Mahallesi',
);
const textAddress = Address(text: 'Deneme Cad. No:52 K:1 D:2');
const longAddress = Address(
  text:
      'Uzun Örnek Bulvarı, Kurgu Sitesi A Blok No:148/B Kat:12 Daire:47, eczanenin üstü, zil çalışmıyor, kapıda arayın',
);
const longStreet = Address(
  text: 'Şehit Örnek Kahraman Deneme Bulvarı 1482/B-14, Uzunca Kurgu Mahallesi',
  street: 'Şehit Örnek Kahraman Deneme Bulvarı',
  houseNumber: '1482/B-14',
  floor: 'Zemin',
  flat: '112-A',
  area: 'Uzunca Kurgu Mahallesi Yanı',
);

JsonMap packageWith(String id, {required String number, required String state, JsonMap? address}) => {
  ...testPackage(id, state: state),
  'number': number,
  if (address != null) 'customer': {'name': 'Selin K.', 'address': address},
};

final twoPackages = [
  packageWith(
    'a',
    number: '149',
    state: 'on_the_way',
    address: {'text': streetAddress.text, 'street': 'Çınar Sokağı', 'houseNumber': '14', 'area': 'Örnek Mahallesi'},
  ),
  packageWith('b', number: '151', state: 'on_the_way', address: {'text': textAddress.text}),
];

/// Every screen of the app in each of its states, by name.
Map<String, (Widget, Session)> get everyScreen => {
  'connect': (const HomeScreen(), StillSession(signedIn: false)),
  'scan': (const ScanScreen(camera: ColoredBox(color: Color(0xFF2C2824))), StillSession(signedIn: false)),
  'type-code': (const TypeCodeScreen(), StillSession(signedIn: false)),
  'code-owner': (
    const CodeOwnerScreen(CodeOwner(code: '1', courierName: 'Okan Örnek', restaurantName: 'Kurgu Ocakbaşı')),
    StillSession(signedIn: false),
  ),
  'waiting': (const HomeScreen(), StillSession()),
  'packages': (const HomeScreen(), StillSession(packages: twoPackages)),
  'offline': (const HomeScreen(), StillSession(packages: twoPackages, failed: true, waiting: 2)),
  'loading': (const HomeScreen(), StillSession(readNow: false)),
  'load-failed': (const HomeScreen(), StillSession(readNow: false, failed: true, readAt: DateTime(2027, 1, 2, 14, 20))),
  'not-connected': (const HomeScreen(), StillSession(obstacle: Obstacle.notConnected)),
  'not-connected-on-the-way': (
    const HomeScreen(),
    StillSession(obstacle: Obstacle.notConnected, packages: twoPackages),
  ),
  'update': (const HomeScreen(), StillSession(obstacle: Obstacle.appTooOld)),
  'plates': (const PlatesPage(), StillSession()),
  'plates-long': (const PlatesPage(long: true), StillSession()),
};

/// Every form of the plate on one page.
class PlatesPage extends StatelessWidget {
  const PlatesPage({this.long = false, super.key});

  final bool long;

  @override
  Widget build(BuildContext context) {
    final street = long ? longStreet : streetAddress;
    final text = long ? longAddress : textAddress;
    return CourierPage(
      children: [
        for (final plate in <Widget>[
          AddressPlate(street),
          FloorAndFlatPlate(street),
          AddressPlate(street, size: PlateSize.door),
          AddressPlate(street, size: PlateSize.medium),
          AddressPlate(street, size: PlateSize.medium, state: PlateState.next),
          AddressPlate(street, size: PlateSize.medium, state: PlateState.done),
          AddressPlate(street, size: PlateSize.small),
          AddressPlate(street, size: PlateSize.small, state: PlateState.next),
          AddressPlate(street, size: PlateSize.small, state: PlateState.done),
          AddressPlate(text),
          AddressPlate(text, size: PlateSize.medium),
          AddressPlate(text, size: PlateSize.medium, state: PlateState.next),
          AddressPlate(text, size: PlateSize.medium, state: PlateState.done),
          AddressPlate(text, size: PlateSize.small),
          AddressPlate(text, size: PlateSize.door),
        ]) ...[plate, const SizedBox(height: 14)],
      ],
    );
  }
}

Widget appWith(Widget home, Session session, {ThemeMode appearance = ThemeMode.light, String language = 'tr'}) =>
    CourierApp(
      session: session,
      settings: StillSettings(appearance: appearance, language: language),
      home: home,
    );
