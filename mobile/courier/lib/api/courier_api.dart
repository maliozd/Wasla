import 'dart:async';
import 'dart:convert';
import 'dart:io';

import '../round/courier_package.dart';

/// This app's version, as every request says it. The same as in pubspec.yaml; a test compares the two.
const appVersion = '1.0.0';

/// Nothing came back: no internet, a closed connection, or too long a wait. Whether the request arrived is unknown, unless
/// [CourierApi.send]'s `beforeFirstByte` was never called.
class NoAnswer implements Exception {
  const NoAnswer(this.cause);

  /// The kind of the failure. Never an address or a body, so that it may stand in a log.
  final String cause;

  @override
  String toString() => 'NoAnswer($cause)';
}

class Answer {
  const Answer(this.status, this.body, {this.retryAfter});

  /// Decides what the answer means. Nginx answers in its own words, without a code.
  final int status;

  /// Null when it is not a JSON object.
  final JsonMap? body;
  final Duration? retryAfter;

  bool get ok => status >= 200 && status < 300;

  String? get error => body?['error'] is String ? body!['error']! as String : null;

  bool get appTooOld => status == HttpStatus.forbidden && error == 'app_too_old';

  DateTime? get serverTime => DateTime.tryParse(body?['serverTime'] is String ? body!['serverTime']! as String : '');
}

/// The calls of docs/orders/courier-app-api.md, as they go over the wire. What an answer means is decided elsewhere.
class CourierApi {
  CourierApi({Uri? base, this._patience = const Patience()}) : _base = base ?? Uri.parse(_builtIn);

  /// Only a build for a developer's own computer names another address.
  static const _builtIn = String.fromEnvironment('COURIER_API', defaultValue: 'https://api.wasla.tr');

  final Uri _base;
  final Patience _patience;
  HttpClientRequest? _report;
  final _clients = <HttpClient>{};

  /// [beforeFirstByte] runs when there is a connection and nothing has been written to it yet. When it answers false, the
  /// request is not sent and the result is null.
  Future<Answer?> send(
    String method,
    String path, {
    String? token,
    JsonMap? body,
    bool slow = false,
    bool report = false,
    Future<bool> Function()? beforeFirstByte,
  }) async {
    final client = HttpClient()
      ..connectionTimeout = _patience.connecting
      ..userAgent = 'WaslaCourier/$appVersion';
    _clients.add(client);
    try {
      final request = await client.openUrl(method, _base.resolve('/courier/v1$path'));
      if (beforeFirstByte != null && !await beforeFirstByte()) {
        request.abort();
        return null;
      }
      if (report) _report = request;
      request
        ..followRedirects = false
        ..headers.set('X-Courier-App-Version', appVersion);
      if (token != null) request.headers.set(HttpHeaders.authorizationHeader, 'Bearer $token');
      if (body != null) {
        final bytes = utf8.encode(jsonEncode(body));
        request.headers.contentType = ContentType.json;
        request.contentLength = bytes.length;
        request.add(bytes);
      }
      final response = await request.close().timeout(slow ? _patience.slowAnswer : _patience.answer);
      final text = await utf8.decodeStream(response).timeout(_patience.reading);
      return Answer(response.statusCode, _object(text), retryAfter: _retryAfter(response));
    } on IOException catch (failure) {
      throw NoAnswer('${failure.runtimeType}');
    } on TimeoutException {
      throw const NoAnswer('TimeoutException');
    } on FormatException {
      // The bytes of the body are no text.
      throw const NoAnswer('FormatException');
    } finally {
      if (report) _report = null;
      _clients.remove(client);
      client.close(force: true);
    }
  }

  /// Gives up waiting for the report that is on its way, so that its undo does not wait behind it. Whether the report
  /// arrived stays unknown, as with any lost answer.
  void stopWaitingForReport() => _report?.abort();

  /// Gives up every call. The phone gets another owner.
  void stop() {
    for (final client in _clients.toList()) {
      client.close(force: true);
    }
  }

  static JsonMap? _object(String text) {
    try {
      final json = jsonDecode(text);
      return json is JsonMap ? json : null;
    } on FormatException {
      return null;
    }
  }

  static Duration? _retryAfter(HttpClientResponse response) {
    final seconds = int.tryParse(response.headers.value(HttpHeaders.retryAfterHeader) ?? '');
    return seconds == null || seconds < 0 ? null : Duration(seconds: seconds);
  }
}

class Patience {
  const Patience({
    this.connecting = const Duration(seconds: 15),
    this.answer = const Duration(seconds: 30),
    this.slowAnswer = const Duration(seconds: 70),
    this.reading = const Duration(seconds: 20),
  });

  final Duration connecting;
  final Duration answer;

  /// Leaving: a platform is asked for each package, and Nginx gives up after 60 seconds.
  final Duration slowAnswer;
  final Duration reading;

  /// The longest one call can take.
  Duration get longest => connecting + slowAnswer + reading;
}
