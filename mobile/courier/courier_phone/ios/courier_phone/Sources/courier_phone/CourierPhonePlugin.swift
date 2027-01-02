import Flutter
import Foundation

/// Answers the app's page and its background work alike: each has an engine of its own, and each gets this plugin.
public class CourierPhonePlugin: NSObject, FlutterPlugin {
  public static func register(with registrar: FlutterPluginRegistrar) {
    let channel = FlutterMethodChannel(name: "tr.wasla.courier/phone", binaryMessenger: registrar.messenger())
    registrar.addMethodCallDelegate(CourierPhonePlugin(), channel: channel)
  }

  public func handle(_ call: FlutterMethodCall, result: @escaping FlutterResult) {
    switch call.method {
    case "clock":
      let reading: [String: Any] = [
        "elapsedMs": PhoneClock.elapsedMs(),
        "boot": PhoneClock.boot() as Any? ?? NSNull(),
        "wallMs": Int(Date().timeIntervalSince1970 * 1000),
      ]
      result(reading)
    case "privateFolder":
      do {
        result(try privateFolder().path)
      } catch {
        result(FlutterError(code: "private_folder", message: error.localizedDescription, details: nil))
      }
    default:
      result(FlutterMethodNotImplemented)
    }
  }

  /// Not in any backup, and readable from the first unlock after a start on: what waits is also sent while the phone is
  /// locked in a pocket.
  private func privateFolder() throws -> URL {
    let files = FileManager.default
    var folder = try files.url(for: .applicationSupportDirectory, in: .userDomainMask, appropriateFor: nil, create: true)
      .appendingPathComponent("courier", isDirectory: true)
    try files.createDirectory(
      at: folder, withIntermediateDirectories: true,
      attributes: [.protectionKey: FileProtectionType.completeUntilFirstUserAuthentication])
    var values = URLResourceValues()
    values.isExcludedFromBackup = true
    try folder.setResourceValues(values)
    return folder
  }
}

enum PhoneClock {
  /// Runs from the last start of the phone, also while it sleeps, and nobody can set it.
  static func elapsedMs() -> Int {
    Int(clock_gettime_nsec_np(CLOCK_MONOTONIC_RAW) / 1_000_000)
  }

  /// Which start that is. Without it the counter means nothing, so an unknown one is nil.
  static func boot() -> String? {
    var size = 0
    guard sysctlbyname("kern.bootsessionuuid", nil, &size, nil, 0) == 0, size > 0 else { return nil }
    var bytes = [CChar](repeating: 0, count: size)
    guard sysctlbyname("kern.bootsessionuuid", &bytes, &size, nil, 0) == 0 else { return nil }
    let name = String(cString: bytes)
    return name.isEmpty ? nil : name
  }
}
