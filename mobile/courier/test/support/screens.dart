import 'package:courier/app.dart';
import 'package:courier/connection/connection_store.dart';
import 'package:courier/journal/step.dart';
import 'package:courier/round/courier_package.dart';
import 'package:courier/screens/connect_screens.dart';
import 'package:courier/screens/home_screen.dart';
import 'package:courier/screens/pick_up_screens.dart';
import 'package:courier/screens/road_screens.dart';
import 'package:courier/screens/scan_screen.dart';
import 'package:courier/sync/session.dart';
import 'package:courier/trip/trip.dart';
import 'package:courier/trip/trip_notes.dart';
import 'package:courier/ui/outside.dart';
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
    this.notes = const TripNotes(),
    this.presses = const [],
    this.results = const [],
    this.freshReport,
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
  TripNotes notes;
  List<Press> presses;
  List<StepResult> results;
  @override
  FreshReport? freshReport;

  /// 24 minutes after the orders of these tests.
  @override
  DateTime get now => DateTime.utc(2027, 1, 2, 16, 55);

  @override
  TripView get trip => TripView.of(round: round, notes: notes, presses: presses, results: results, offline: failed);
  @override
  Connection? connection;

  set packages(List<JsonMap> packages) {
    round = CourierRound(trip: null, packages: [for (final package in packages) CourierPackage.fromJson(package)]);
    notifyListeners();
  }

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
  Future<void> take(String packageId) async {
    calls.add('take $packageId');
    notes = notes.copyWith(taken: {...notes.taken, packageId});
    notifyListeners();
  }

  @override
  Future<void> setRoute(List<String> packageIds) async {
    calls.add('route ${packageIds.join(' ')}');
    notes = notes.copyWith(route: packageIds);
    notifyListeners();
  }

  void _press(StepKind kind, List<String> packageIds, {String? recipient, String? reason, String? undo}) {
    presses = [
      ...presses,
      Press(
        operationId: '${presses.length + 1}',
        kind: kind,
        packageIds: packageIds,
        recipient: recipient,
        reason: reason,
        undoOperationId: undo,
      ),
    ];
    notifyListeners();
  }

  @override
  Future<void> refuse(String packageId, {required String reason}) async {
    calls.add('refuse $packageId $reason');
    _press(StepKind.refuse, [packageId]);
  }

  @override
  Future<void> leave(List<String> packageIds) async {
    calls.add('leave ${packageIds.join(' ')}');
    _press(StepKind.leave, packageIds);
  }

  void _report(StepKind kind, String id, {String? recipient, String? reason}) {
    final stop = trip.stops.firstWhere((stop) => stop.id == id);
    _press(kind, [id], recipient: recipient, reason: reason);
    freshReport = FreshReport(
      stop: stop,
      operationId: presses.last.operationId,
      delivered: kind == StepKind.delivered,
      recipient: recipient,
      pressedAt: DateTime(2027, 1, 2, 14, 41),
    );
    notifyListeners();
  }

  @override
  Future<void> delivered(String packageId, {String? recipient}) async {
    calls.add('delivered $packageId $recipient');
    _report(StepKind.delivered, packageId, recipient: recipient);
  }

  @override
  Future<void> undelivered(String packageId, {required String reason}) async {
    calls.add('undelivered $packageId $reason');
    _report(StepKind.undelivered, packageId, reason: reason);
  }

  @override
  Future<void> takeBack(String packageId, {required String operationId}) async {
    calls.add('takeBack $packageId');
    freshReport = null;
    _press(StepKind.undo, [packageId], undo: operationId);
  }

  @override
  void goOn() {
    freshReport = null;
    notifyListeners();
  }

  @override
  Future<void> closeTrip() async {
    calls.add('closeTrip');
    notes = notes.copyWith(closed: {for (final stop in trip.stops) stop.id});
    notifyListeners();
  }

  @override
  Future<void> acknowledge(Notice notice) async {
    calls.add('acknowledge');
    results = [...results.where((result) => !notice.results.contains(result.operationId))];
    notes = notes.copyWith(told: {...notes.told, ...notice.packages});
    notifyListeners();
  }

  @override
  Future<void> acknowledgeGone() async {
    calls.add('acknowledgeGone');
    notes = notes.copyWith(gone: const {});
    notifyListeners();
  }

  @override
  Future<void> calledCustomer(String packageId) async => calls.add('called $packageId');

  @override
  void opened() {}

  @override
  void closed() {}

  @override
  dynamic noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

class StillSettings extends ChangeNotifier implements Settings {
  StillSettings({this.appearance = ThemeMode.light, this.language = 'tr', this.mapApp});

  @override
  MapApp? mapApp;

  @override
  Future<void> setMapApp(MapApp? app) async {
    mapApp = app;
    notifyListeners();
  }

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

/// Keeps what would open in another app.
class StillOutside extends Outside {
  StillOutside({this.isIPhone = false, this.yandex = false});

  final opened = <Uri>[];
  final bool yandex;
  @override
  final bool isIPhone;

  @override
  Future<bool> has(Uri address) async => yandex;

  @override
  Future<void> open(Uri address) async => opened.add(address);
}

JsonMap packageWith(
  String id, {
  required String number,
  required String state,
  JsonMap? address,
  String name = 'Selin K.',
  String platform = 'yemeksepeti',
  JsonMap? payment,
  JsonMap? customer,
  int itemCount = 2,
}) {
  final package = testPackage(id, state: state);
  return {
    ...package,
    'number': number,
    'platform': platform,
    'itemCount': itemCount,
    if (payment != null) 'payment': {...package['payment']! as JsonMap, 'cash': null, ...payment},
    if (address != null || customer != null) 'customer': {'name': name, 'address': ?address, ...?customer},
  };
}

final _streetJson = {
  'text': streetAddress.text,
  'street': 'Çınar Sokağı',
  'houseNumber': '14',
  'floor': '3',
  'flat': '8',
  'area': 'Örnek Mahallesi',
};

/// As Yemeksepeti and as Trendyol Go send an address, and a third one.
List<JsonMap> threePackages(String state) => [
  packageWith('a', number: '149', state: state, name: 'Deniz A.', itemCount: 6, address: _streetJson),
  packageWith(
    'b',
    number: '151',
    state: state,
    platform: 'trendyol_go',
    payment: {'method': 'card', 'amount': 285.5},
    address: {'text': textAddress.text},
  ),
  packageWith(
    'c',
    number: '152',
    state: state,
    name: 'Burak T.',
    itemCount: 4,
    payment: {'toCollect': false, 'method': 'online'},
    address: {'text': 'Kurgu Sokağı 7', 'street': 'Kurgu Sokağı', 'houseNumber': '7', 'area': 'Deneme Mahallesi'},
  ),
];

final twoPackages = [...threePackages('on_the_way').take(2)];

/// As the server sends it after the end: without the customer.
JsonMap endedPackage(String id, String number, {String state = 'delivered', String by = 'courier', JsonMap? payment}) =>
    ended(
      packageWith(id, number: number, state: state, payment: payment),
      state: state,
      by: by,
    );

JsonMap ended(JsonMap package, {String state = 'delivered', String by = 'courier'}) => {
  ...package,
  'state': state,
  'customer': null,
  'end': {'at': '2027-01-02T11:41:00Z', 'by': by, 'recipient': 'customer', 'reason': null},
};

/// The server has answered "I'm leaving", each package with its own result.
StillSession departed(Map<String, String> departures) => StillSession(
  packages: [
    for (final package in threePackages('given'))
      if (departures[package['id']] case final result?)
        {...package, 'state': result.startsWith('left') ? 'on_the_way' : 'given'},
  ],
  notes: allTaken,
  results: [
    StepResult(
      operationId: '1',
      kind: StepKind.leave,
      packageIds: [...departures.keys],
      outcome: 'accepted',
      departures: departures,
    ),
  ],
);

const allTaken = TripNotes(taken: {'a', 'b', 'c'});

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
  'offered': (
    const HomeScreen(),
    StillSession(
      packages: threePackages('given'),
      notes: const TripNotes(taken: {'a', 'b'}),
    ),
  ),
  'given': (const HomeScreen(), StillSession(packages: threePackages('given'), notes: allTaken)),
  'pick-up': (
    PickUpPage(
      StillSession(packages: threePackages('given'), notes: allTaken).trip,
      onBack: () {},
    ),
    StillSession(packages: threePackages('given'), notes: allTaken),
  ),
  'departing': (
    const HomeScreen(),
    StillSession(
      packages: threePackages('given'),
      notes: allTaken,
      presses: const [
        Press(operationId: '1', kind: StepKind.leave, packageIds: ['a', 'b']),
      ],
    ),
  ),
  'stop-order': (const StopOrderPage(['a', 'b', 'c']), StillSession(packages: threePackages('given'), notes: allTaken)),
  'packages': (const HomeScreen(), StillSession(packages: threePackages('on_the_way'))),
  'road-text': (const HomeScreen(), StillSession(packages: [...threePackages('on_the_way').skip(1)])),
  'next-stop': (
    const HomeScreen(),
    StillSession(packages: threePackages('on_the_way')).._report(StepKind.delivered, 'a', recipient: 'customer'),
  ),
  'next-stop-offline': (
    const HomeScreen(),
    StillSession(packages: threePackages('on_the_way'), failed: true, waiting: 1)
      .._report(StepKind.delivered, 'a', recipient: 'left_at_door'),
  ),
  'not-delivered': (
    const HomeScreen(),
    StillSession(packages: threePackages('on_the_way'))
      .._report(StepKind.undelivered, 'a', reason: 'address_not_found'),
  ),
  'new-at-restaurant': (
    const HomeScreen(),
    StillSession(
      packages: [
        ...twoPackages,
        packageWith('d', number: '153', state: 'given'),
      ],
    ),
  ),
  'cancelled': (
    const HomeScreen(),
    StillSession(
      packages: [
        endedPackage('a', '149', state: 'cancelled', by: 'platform'),
        ...threePackages('on_the_way').skip(1),
      ],
    ),
  ),
  'taken-back-late': (
    const HomeScreen(),
    StillSession(
      packages: [endedPackage('a', '149', state: 'withdrawn', by: 'restaurant')],
      results: const [
        StepResult(
          operationId: '1',
          kind: StepKind.delivered,
          packageIds: ['a'],
          outcome: 'state_changed',
          departures: {},
        ),
      ],
    ),
  ),
  'closed': (
    const HomeScreen(),
    StillSession(
      packages: [
        endedPackage('a', '149', by: 'restaurant'),
        ...threePackages('on_the_way').skip(1),
      ],
    ),
  ),
  'refused': (const HomeScreen(), departed({'a': 'left', 'b': 'platform_refused', 'c': 'left'})),
  'silent': (const HomeScreen(), departed({'a': 'left', 'b': 'left_platform_silent', 'c': 'left'})),
  'not-possible': (const HomeScreen(), departed({'b': 'busy'})),
  'changed': (
    const HomeScreen(),
    StillSession(
      notes: const TripNotes(gone: {'a': '149'}),
      results: const [
        StepResult(operationId: '1', kind: StepKind.leave, packageIds: ['a'], outcome: 'not_found', departures: {}),
      ],
    ),
  ),
  'not-taken-back': (
    const HomeScreen(),
    StillSession(
      packages: [endedPackage('a', '149'), ...threePackages('on_the_way').skip(1)],
      results: const [
        StepResult(operationId: '2', kind: StepKind.undo, packageIds: ['a'], outcome: 'too_late', departures: {}),
      ],
    ),
  ),
  'not-recorded': (
    const HomeScreen(),
    StillSession(
      packages: twoPackages,
      results: const [
        StepResult(operationId: '2', kind: StepKind.delivered, packageIds: ['a'], outcome: 'app_fault', departures: {}),
      ],
    ),
  ),
  'gone': (
    const HomeScreen(),
    StillSession(
      packages: [...threePackages('given').take(1)],
      notes: const TripNotes(taken: {'a'}, gone: {'b': '151'}),
    ),
  ),
  'all-stops': (
    const AllStopsPage(),
    StillSession(packages: [endedPackage('a', '149'), ...threePackages('on_the_way').skip(1)]),
  ),
  'trip-over': (
    const HomeScreen(),
    StillSession(packages: [for (final package in threePackages('on_the_way')) ended(package)])..freshReport = null,
  ),
  'trip-over-back': (
    const HomeScreen(),
    StillSession(
      packages: [
        for (final package in threePackages('on_the_way'))
          ended(package, state: package['number'] == '152' ? 'undelivered' : 'delivered'),
      ],
    ),
  ),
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
