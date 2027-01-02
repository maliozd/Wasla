import 'dart:convert';
import 'dart:io';

import 'package:courier_phone/courier_phone.dart';
import 'package:uuid/uuid.dart';

import '../round/courier_package.dart';
import '../store/courier_database.dart';

/// Only one sends at a time: the open page or the background work, which know nothing of each other.
///
/// It keeps the steps in their order. That a step counts once does not rest on it: the operation number does that.
class Lease {
  Lease(this._db, {required this.length, int? processId}) : _process = processId ?? pid;

  final CourierDatabase _db;

  /// Longer than the longest single call. It is taken anew before each one.
  final Duration length;
  final int _process;
  final String _owner = const Uuid().v4();

  Future<bool> take(ClockReading now) => _db.write((txn) async {
    final text = await txn.fact('lease');
    if (text != null) {
      final lease = jsonDecode(text) as JsonMap;
      final others = lease['owner'] != _owner;
      // The app is one process, so a lease of another one, or of another start of the phone, belongs to nobody any more.
      final alive = lease['process'] == _process && lease['boot'] == now.boot;
      if (others && alive && (lease['until']! as int) > now.elapsedMs) return false;
    }
    await txn.setFact(
      'lease',
      jsonEncode({
        'owner': _owner,
        'process': _process,
        'boot': now.boot,
        'until': now.elapsedMs + length.inMilliseconds,
      }),
    );
    return true;
  });

  Future<void> giveBack() => _db.write((txn) async {
    final text = await txn.fact('lease');
    if (text != null && (jsonDecode(text) as JsonMap)['owner'] == _owner) await txn.setFact('lease', null);
  });
}
