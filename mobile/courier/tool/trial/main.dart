// The app alone on a phone, with a server inside it that knows an invented trip and the code 418 207. Never given to a
// courier. The blue bar makes the server do what a restaurant, a platform or a missing connection would do.
//
//   flutter build apk -t tool/trial/main.dart --dart-define=COURIER_API=http://127.0.0.1:59459
//
// The address is always given: the background work reads it as well, and without one it is the real Wasla.
import 'package:courier/app.dart';
import 'package:courier/round/courier_package.dart';
import 'package:courier/screens/home_screen.dart';
import 'package:courier/start.dart';
import 'package:flutter/material.dart';

import '../../test/support/server.dart';

const _insideThePhone = 'http://127.0.0.1:59459';

late final TestServer _server;

Future<void> main() async {
  if (const String.fromEnvironment('COURIER_API') != _insideThePhone) {
    throw StateError('The trial app needs COURIER_API=$_insideThePhone.');
  }
  _server = await TestServer.start(port: Uri.parse(_insideThePhone).port);
  _server
    ..token = 'trial'
    ..codes['418207'] = 'trial'
    ..plays = true;
  _newTrip();
  await startCourier(home: const _Trial());
}

void _newTrip() {
  _server.packages = [
    _package('149', street: 'Çınar Sokağı', door: '14', payment: {'method': 'cash', 'amount': 340.0}),
    {
      ..._package('151', payment: {'method': 'card', 'amount': 285.5, 'cash': null}),
      'platform': 'trendyol_go',
      'customer': {
        'name': 'Selin K.',
        'phone': '0850 000 00 00',
        'address': {'text': 'Deneme Cad. No:52 K:1 D:2'},
      },
    },
    _package('152', street: 'Kurgu Sokağı', door: '7', payment: {'toCollect': false, 'method': 'online', 'cash': null}),
  ];
}

JsonMap _package(String number, {required JsonMap payment, String street = '', String door = ''}) {
  final package = testPackage('$number-${DateTime.now().millisecondsSinceEpoch}');
  final customer = package['customer']! as JsonMap;
  return {
    ...package,
    'number': number,
    'orderedAt': DateTime.now().toUtc().subtract(const Duration(minutes: 14)).toIso8601String(),
    'assignedAt': DateTime.now().toUtc().toIso8601String(),
    'payment': {...package['payment']! as JsonMap, ...payment},
    'customer': {
      ...customer,
      'address': {
        ...customer['address']! as JsonMap,
        'text': '$street $door, Kurgu Mahallesi',
        'street': street,
        'houseNumber': door,
      },
    },
  };
}

class _Trial extends StatelessWidget {
  const _Trial();

  @override
  Widget build(BuildContext context) => Column(
    children: [
      Material(
        color: const Color(0xFF1F55A8),
        child: SafeArea(
          bottom: false,
          child: SizedBox(
            height: 40,
            width: double.infinity,
            child: InkWell(
              onTap: () => showModalBottomSheet<void>(
                context: context,
                isScrollControlled: true,
                useSafeArea: true,
                builder: (_) => const _Happens(),
              ),
              child: const Center(
                child: Text(
                  'DENEME',
                  style: TextStyle(color: Colors.white, fontWeight: FontWeight.w700),
                ),
              ),
            ),
          ),
        ),
      ),
      Expanded(
        child: MediaQuery.removePadding(context: context, removeTop: true, child: const HomeScreen()),
      ),
    ],
  );
}

class _Happens extends StatelessWidget {
  const _Happens();

  @override
  Widget build(BuildContext context) {
    final session = AppScope.of(context).session;
    Widget press(String label, void Function() action) => ListTile(
      title: Text(label),
      onTap: () {
        action();
        Navigator.of(context).pop();
        session.refresh().ignore();
      },
    );
    void end(String state, String by) {
      final held = _server.packages.where((package) => package['state'] == 'on_the_way').firstOrNull;
      if (held != null) _server.end(held['id']! as String, state, by: by);
    }

    return SingleChildScrollView(
      child: Column(
        children: [
          press('İnternet gitsin', () => _server.forced[''] = (502, '')),
          press('İnternet gelsin', () => _server.forced.clear()),
          press('Yeni paket gelsin', () {
            _server.packages = [
              ..._server.packages,
              _package('153', street: 'Örnek Sokağı', door: '21', payment: {'method': 'cash', 'amount': 190.0}),
            ];
          }),
          press('Gidilen paket iptal olsun', () => end('cancelled', 'platform')),
          press('Gidilen paketi restoran kapatsın', () => end('delivered', 'restaurant')),
          press('Restorandaki ilk paketi restoran geri alsın', () {
            final given = _server.packages.where((package) => package['state'] == 'given').firstOrNull;
            _server.packages = [..._server.packages.where((package) => package != given)];
          }),
          press('Platform 151 için hayır desin', () => _answer('platform_refused')),
          press('Platform 151 için susup cevap vermesin', () => _answer('left_platform_silent')),
          press('Platform kabul etsin', _server.departures.clear),
          press('Restoran bağlantıyı kaldırsın', () => _server.forced[''] = (401, '{"error":"not_connected"}')),
          press('Yeni sefer', _newTrip),
        ],
      ),
    );
  }

  void _answer(String result) {
    for (final package in _server.packages) {
      if (package['number'] == '151') _server.departures[package['id']! as String] = result;
    }
  }
}
