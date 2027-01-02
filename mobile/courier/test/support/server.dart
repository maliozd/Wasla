import 'dart:convert';
import 'dart:io';

import 'package:courier/round/courier_package.dart';

/// What a request to the server should meet.
enum Mishap {
  /// The request arrives, the answer does not.
  answerLost,

  /// The connection ends before the server has understood anything.
  requestLost,
}

/// Wasla.Api as docs/orders/courier-app-api.md describes it, as far as the phone's side needs it: real HTTP on this
/// computer, and a number counts once.
class TestServer {
  TestServer._(this._http);

  static Future<TestServer> start({int port = 0}) async {
    final server = TestServer._(await HttpServer.bind(InternetAddress.loopbackIPv4, port));
    server._http.listen(server._answer);
    return server;
  }

  final HttpServer _http;

  /// True: a step changes the packages, as on the real server and by the real clock. Otherwise it is only counted.
  var plays = false;

  /// What the platform says to a departure, by the package's id. Nothing: it agrees.
  final departures = <String, String>{};

  Uri get address => Uri.parse('http://127.0.0.1:${_http.port}');

  var token = 'token-1';
  var time = DateTime.utc(2027, 1, 2, 19);
  List<JsonMap> packages = [testPackage('a'), testPackage('b')];

  /// Every step that counted, in the order it did, by its number.
  final counted = <String, JsonMap>{};
  final requests = <String>[];
  final bodies = <JsonMap?>[];
  final codes = <String, String>{};

  /// One for each coming request, in their order.
  final mishaps = <Mishap?>[];

  /// Answers every address that starts with the key, until it is taken out.
  final forced = <String, (int, String)>{};
  final headers = <String, String>{};
  Future<void> Function(String request)? beforeAnswer;

  Future<void> stop() => _http.close(force: true);

  Future<void> _answer(HttpRequest request) async {
    final path = request.uri.path.replaceFirst('/courier/v1', '');
    final text = await utf8.decodeStream(request);
    final body = text.isEmpty ? null : jsonDecode(text) as JsonMap;
    requests.add('${request.method} $path');
    bodies.add(body);

    final mishap = mishaps.isEmpty ? null : mishaps.removeAt(0);
    if (mishap == Mishap.requestLost) return _hangUp(request);
    final (status, answer) = _handle(request, path, body);
    if (mishap == Mishap.answerLost) return _hangUp(request);
    await beforeAnswer?.call(requests.last);

    headers.forEach(request.response.headers.set);
    request.response
      ..statusCode = status
      ..write(answer);
    await request.response.close();
  }

  (int, String) _handle(HttpRequest request, String path, JsonMap? body) {
    for (final MapEntry(:key, :value) in forced.entries) {
      if ('${request.method} $path'.startsWith(key)) return value;
    }
    if (path.startsWith('/connection') && request.method == 'POST') return _connect(path, body!);
    if (request.headers.value('Authorization') != 'Bearer $token') return (401, '{"error":"not_connected"}');
    if (path == '/connection') {
      if (request.method == 'DELETE') token = 'ended';
      return request.method == 'DELETE' ? (204, '') : (200, jsonEncode(whose));
    }
    if (path == '/packages') {
      if (plays) _endReports();
      return (200, jsonEncode({'serverTime': time.toIso8601String(), 'trip': null, 'packages': packages}));
    }

    final number = body!['operationId']! as String;
    counted.putIfAbsent(number, () => {...body, 'path': path});
    if (plays) return _answers.putIfAbsent(number, () => _play(path, body));
    return (200, jsonEncode({'serverTime': time.toIso8601String(), 'undoUntil': null}));
  }

  final _answers = <String, (int, String)>{};

  void _endReports() {
    time = DateTime.now().toUtc();
    for (final package in packages) {
      final report = package['report'] as JsonMap?;
      if (report == null || DateTime.parse(report['undoUntil']! as String).isAfter(time)) continue;
      end(
        package['id']! as String,
        report['kind']! as String,
        by: 'courier',
        at: report['reportedAt'] as String?,
        recipient: report['recipient'] as String?,
      );
    }
  }

  /// Ends a package the way the server shows it: without the customer.
  void end(String id, String state, {required String by, String? at, String? recipient}) =>
      packages.firstWhere((package) => package['id'] == id)
        ..['state'] = state
        ..['report'] = null
        ..['customer'] = null
        ..['end'] = {'at': at ?? time.toIso8601String(), 'by': by, 'recipient': recipient, 'reason': null};

  (int, String) _play(String path, JsonMap body) {
    _endReports();
    String ok(JsonMap more) => jsonEncode({'serverTime': time.toIso8601String(), ...more});
    if (path == '/trips') {
      return (
        200,
        ok({
          'packages': [
            for (final id in body['packageIds']! as List<Object?>) {'id': id, 'result': _leave(id! as String)},
          ],
        }),
      );
    }
    final [_, _, id, step] = path.split('/');
    final package = packages.where((package) => package['id'] == id).firstOrNull;
    if (package == null) return (404, '{"error":"not_found"}');
    final report = package['report'] as JsonMap?;
    final refused = (409, '{"error":"${step == 'undo' ? 'too_late' : 'state_changed'}"}');
    switch (step) {
      case 'refuse' when package['state'] == 'given':
        packages = [...packages.where((other) => other != package)];
        return (200, ok({'undoUntil': null}));
      case 'delivered' || 'undelivered' when package['state'] == 'on_the_way' && report == null:
        final until = time.add(const Duration(seconds: 10)).toIso8601String();
        final ago = Duration(milliseconds: ((body['pressedSecondsAgo'] as num? ?? 0) * 1000).round());
        package['report'] = {
          'operationId': body['operationId'],
          'kind': step,
          'recipient': body['recipient'],
          'reason': body['reason'],
          'reportedAt': time.subtract(ago).toIso8601String(),
          'undoUntil': until,
        };
        return (200, ok({'undoUntil': until}));
      case 'undo' when report != null && report['operationId'] == body['undoOperationId']:
        package['report'] = null;
        return (200, ok({'undoUntil': null}));
      default:
        return refused;
    }
  }

  String _leave(String id) {
    final package = packages.where((package) => package['id'] == id).firstOrNull;
    if (package == null) return 'not_found';
    if (package['state'] != 'given') return package['state'] == 'on_the_way' ? 'left' : 'state_changed';
    final result = departures[id] ?? 'left';
    if (result.startsWith('left')) {
      package
        ..['state'] = 'on_the_way'
        ..['leftAt'] = time.toIso8601String();
    }
    package['departureRefused'] = result == 'platform_refused';
    return result;
  }

  (int, String) _connect(String path, JsonMap body) {
    final code = body['code'];
    if (!codes.containsKey(code)) return (409, '{"error":"invalid_code"}');
    if (path.endsWith('/preview')) {
      return (
        200,
        jsonEncode({
          'courier': {'name': 'Okan Örnek'},
          'restaurant': {'name': 'Kurgu Ocakbaşı'},
        }),
      );
    }
    token = codes.remove(code)!;
    return (200, jsonEncode({'token': token, ...whose}));
  }

  static const whose = {
    'courier': {'name': 'Okan Örnek'},
    'restaurant': {'name': 'Kurgu Ocakbaşı', 'phone': '0324 000 00 00', 'address': null},
  };

  static Future<void> _hangUp(HttpRequest request) async {
    (await request.response.detachSocket(writeHeaders: false)).destroy();
  }
}

/// Invented data.
JsonMap testPackage(String id, {String state = 'given', String address = 'Deneme Sokağı 12, Kurgu Mahallesi'}) => {
  'id': id,
  'state': state,
  'number': '149',
  'platformCodes': ['s9kt-2231-abcd'],
  'platform': 'yemeksepeti',
  'itemCount': 6,
  'orderedAt': '2027-01-02T16:31:00Z',
  'expectedAt': '2027-01-02T17:25:00Z',
  'assignedAt': '2027-01-02T16:58:40Z',
  'leftAt': null,
  'departureRefused': false,
  'payment': {
    'toCollect': true,
    'method': 'cash',
    'amount': 340.00,
    'mealCard': null,
    'mealCardForm': null,
    'cash': {'given': 400, 'change': 60},
  },
  'report': null,
  'end': null,
  'customer': {
    'name': 'Deniz Ö.',
    'phone': '0850 000 00 00',
    'callCode': '418',
    'note': 'Zili çalmayın',
    'address': {
      'text': address,
      'street': 'Deneme Sokağı',
      'houseNumber': '12',
      'floor': '3',
      'flat': '7',
      'area': 'Kurgu Mahallesi',
      'directions': 'Yeşil kapı',
      'location': {'latitude': 36.8, 'longitude': 34.6},
    },
  },
};
