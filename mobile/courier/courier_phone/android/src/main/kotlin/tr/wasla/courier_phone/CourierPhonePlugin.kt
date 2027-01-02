package tr.wasla.courier_phone

import android.content.Context
import android.os.SystemClock
import android.provider.Settings
import io.flutter.embedding.engine.plugins.FlutterPlugin
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel

/** Answers the app's page and its background work alike: each has an engine of its own, and each gets this plugin. */
class CourierPhonePlugin : FlutterPlugin, MethodChannel.MethodCallHandler {
    private lateinit var channel: MethodChannel
    private lateinit var context: Context

    override fun onAttachedToEngine(binding: FlutterPlugin.FlutterPluginBinding) {
        context = binding.applicationContext
        channel = MethodChannel(binding.binaryMessenger, "tr.wasla.courier/phone")
        channel.setMethodCallHandler(this)
    }

    override fun onDetachedFromEngine(binding: FlutterPlugin.FlutterPluginBinding) {
        channel.setMethodCallHandler(null)
    }

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        when (call.method) {
            "clock" -> result.success(
                mapOf(
                    // Runs from the last start of the phone, also while it sleeps, and nobody can set it.
                    "elapsedMs" to SystemClock.elapsedRealtime(),
                    // Which start that is. Without it the counter means nothing, so an unknown one is null.
                    "boot" to Settings.Global.getInt(context.contentResolver, Settings.Global.BOOT_COUNT, -1)
                        .takeIf { it >= 0 }?.toString(),
                    "wallMs" to System.currentTimeMillis(),
                ),
            )
            // Never part of a backup, whatever the phone's maker copies.
            "privateFolder" -> result.success(context.noBackupFilesDir.absolutePath)
            else -> result.notImplemented()
        }
    }
}
