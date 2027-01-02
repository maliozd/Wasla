import 'dart:convert';

import '../round/courier_package.dart';
import '../store/courier_database.dart';

/// Whose phone this is.
class Connection {
  const Connection({
    required this.courierName,
    required this.restaurantName,
    required this.restaurantPhone,
    required this.restaurantAddress,
  });

  final String courierName;
  final String restaurantName;
  final String? restaurantPhone;
  final String? restaurantAddress;

  static Connection fromJson(JsonMap json) {
    final restaurant = json['restaurant']! as JsonMap;
    return Connection(
      courierName: (json['courier']! as JsonMap)['name']! as String,
      restaurantName: restaurant['name']! as String,
      restaurantPhone: restaurant['phone'] as String?,
      restaurantAddress: restaurant['address'] as String?,
    );
  }

  JsonMap toJson() => {
    'courier': {'name': courierName},
    'restaurant': {'name': restaurantName, 'phone': restaurantPhone, 'address': restaurantAddress},
  };
}

/// What stands between the phone and its restaurant, if anything.
enum Obstacle {
  /// The server does not know this phone at the moment (401). It may be over in a minute.
  notConnected,

  /// The server wants a newer app (403).
  appTooOld,
}

class ConnectionStore {
  const ConnectionStore(this._db);

  final CourierDatabase _db;

  Future<Connection?> read() async {
    final text = await _db.read((db) => db.fact('connection'));
    return text == null ? null : Connection.fromJson(jsonDecode(text) as JsonMap);
  }

  Future<void> save(Connection connection) => _db.write((txn) async {
    await txn.setFact('connection', jsonEncode(connection.toJson()));
    await txn.setFact('obstacle', null);
    await txn.setFact(_tries, null);
  });

  static const _tries = 'tries_while_not_connected';

  Future<Obstacle?> obstacle() async => switch (await _db.read((db) => db.fact('obstacle'))) {
    final text? => Obstacle.values.byName(text),
    null => null,
  };

  Future<void> setObstacle(Obstacle? obstacle) => _db.write((txn) async {
    if (await txn.fact('obstacle') == obstacle?.name) return;
    await txn.setFact('obstacle', obstacle?.name);
    await txn.setFact(_tries, null);
  });

  /// How many times the background work has tried since the phone was last connected, this one included.
  Future<int> countTryWhileNotConnected() => _db.write((txn) async {
    final tries = int.parse(await txn.fact(_tries) ?? '0') + 1;
    await txn.setFact(_tries, '$tries');
    return tries;
  });

  /// "Sign out": everything of this phone at once, the steps that still wait included.
  Future<void> forgetEverything() => _db.write((txn) async {
    for (final table in const ['step', 'step_result', 'package']) {
      await txn.delete(table);
    }
    // How the phone is set belongs to whoever holds it, not to the restaurant.
    await txn.delete('fact', where: "name NOT IN ('appearance', 'language')");
    await txn.setFact(_installed, 'yes');
  });

  static const _installed = 'installed';
  static const _signingOut = 'signing_out';

  /// True once in the life of this file. An iPhone keeps the Keychain when the app is deleted, so a token that is older
  /// than the file is of an app that was removed.
  Future<bool> firstStart() => _db.write((txn) async {
    if (await txn.fact(_installed) != null) return false;
    await txn.setFact(_installed, 'yes');
    return true;
  });

  /// Signing out is two places to empty, the file and the protected storage. Said first, so that an app that is stopped
  /// in between finishes it at its next start.
  Future<void> startSigningOut() => _db.write((txn) => txn.setFact(_signingOut, 'yes'));

  Future<bool> isSigningOut() async => await _db.read((db) => db.fact(_signingOut)) != null;
}
