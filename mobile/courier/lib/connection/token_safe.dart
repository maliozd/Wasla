import 'package:flutter_secure_storage/flutter_secure_storage.dart';

/// The phone's secret, in the phone's protected storage: a key in the Android Keystore encrypts it, on an iPhone it is in
/// the Keychain. It is nowhere else, and never in a log.
abstract interface class TokenSafe {
  Future<String?> read();

  Future<void> save(String token);

  /// Takes the token out of use. Wasla is still told that it ended, as soon as there is internet.
  Future<void> retire();

  /// A token out of use that Wasla may not have been told about yet.
  Future<String?> retired();

  Future<void> forgetRetired();
}

class PhoneTokenSafe implements TokenSafe {
  const PhoneTokenSafe();

  static const _storage = FlutterSecureStorage(
    // Readable while the phone is locked, after its first unlock: waiting steps are also sent from a pocket. It never
    // moves to another phone.
    iOptions: IOSOptions(accessibility: KeychainAccessibility.first_unlock_this_device),
  );
  static const _token = 'token';
  static const _retired = 'retired_token';

  @override
  Future<String?> read() => _storage.read(key: _token);

  @override
  Future<void> save(String token) => _storage.write(key: _token, value: token);

  @override
  Future<void> retire() async {
    final token = await read();
    if (token == null) return;
    await _storage.write(key: _retired, value: token);
    await _storage.delete(key: _token);
  }

  @override
  Future<String?> retired() => _storage.read(key: _retired);

  @override
  Future<void> forgetRetired() => _storage.delete(key: _retired);
}
