// The app with a small bar on top that presses the courier's steps, before their screens exist. Never given to a courier.
//
// Against a server on the developer's computer (the emulator reaches it as 10.0.2.2, and flight mode cuts it off):
//   flutter build apk -t tool/trial/main.dart --dart-define=COURIER_API=http://10.0.2.2:59451
//
// Alone, with a server inside the phone that knows invented data and the code 418 207:
//   flutter build apk -t tool/trial/main.dart --dart-define=COURIER_API=http://127.0.0.1:59459
//
// The address is always given: the background work reads it as well, and without one it is the real Wasla.
import 'package:courier/app.dart';
import 'package:courier/screens/home_screen.dart';
import 'package:courier/start.dart';
import 'package:flutter/material.dart';

import '../../test/support/server.dart';

const _address = String.fromEnvironment('COURIER_API');
const _insideThePhone = 'http://127.0.0.1:59459';

TestServer? _inside;

Future<void> main() async {
  if (_address.isEmpty) throw StateError('A trial build needs COURIER_API.');
  if (_address != _insideThePhone) return startCourier(home: const _Trial());
  final server = await TestServer.start(port: Uri.parse(_address).port);
  server
    ..token = 'trial'
    ..codes['418207'] = 'trial'
    ..packages = [
      testPackage('a')..['number'] = '149',
      {
        ...testPackage('b'),
        'number': '151',
        'platform': 'trendyol_go',
        'customer': {
          'name': 'Selin K.',
          'address': {'text': 'Deneme Cad. No:52 K:1 D:2'},
        },
      },
    ];
  _inside = server;
  await startCourier(home: const _Trial());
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
            height: 44,
            width: double.infinity,
            child: InkWell(
              onTap: () => showModalBottomSheet<void>(
                context: context,
                isScrollControlled: true,
                useSafeArea: true,
                builder: (_) => const _Steps(),
              ),
              child: Center(
                child: Text(
                  'DENEME ${AppScope.of(context).session.waiting}',
                  style: const TextStyle(color: Colors.white, fontWeight: FontWeight.w700),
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

class _Steps extends StatefulWidget {
  const _Steps();

  @override
  State<_Steps> createState() => _StepsState();
}

class _StepsState extends State<_Steps> {
  @override
  Widget build(BuildContext context) {
    final session = AppScope.of(context).session;
    final server = _inside;
    Widget press(String label, Future<void> Function() action) => TextButton(
      onPressed: () async {
        await action();
        if (mounted) setState(() {});
      },
      child: Text(label),
    );

    return SingleChildScrollView(
      padding: const EdgeInsets.all(16),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          for (final package in session.round.packages) ...[
            Text('${package.number}: ${package.state}${package.report == null ? '' : ', ${package.report!.kind}'}'),
            Wrap(
              children: [
                press('Yola çık ${package.number}', () => session.leave([package.id])),
                press('Teslim ${package.number}', () => session.delivered(package.id, recipient: 'customer')),
                press(
                  'Edilemedi ${package.number}',
                  () => session.undelivered(package.id, reason: 'customer_unreachable'),
                ),
                press('Almıyorum ${package.number}', () => session.refuse(package.id, reason: 'vehicle_problem')),
                press('Geri al ${package.number}', () async {
                  final report = await session.lastReport(package.id);
                  if (report != null) await session.takeBack(package.id, operationId: report);
                }),
              ],
            ),
          ],
          Text('Telefonda bekleyen: ${session.waiting}'),
          if (server != null) ...[
            const Divider(),
            const Text('Telefonun içindeki deneme sunucusu'),
            Wrap(
              children: [
                press('İnternet yok', () async => server.forced[''] = (502, '')),
                press('Bağlantı kesildi', () async => server.forced[''] = (401, '{"error":"not_connected"}')),
                press('Sürüm eski', () async => server.forced[''] = (403, '{"error":"app_too_old"}')),
                press('Paket yok', () async => server.packages = []),
                press('Hepsi düzeldi', () async => server.forced.clear()),
                press('Şimdi dene', session.refresh),
              ],
            ),
            Text('Sunucunun saydığı basışlar: ${server.counted.length}'),
            for (final step in server.counted.values) Text('${step['path']}'),
          ],
        ],
      ),
    );
  }
}
