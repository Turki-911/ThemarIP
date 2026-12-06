package com.themar.themarip

import android.Manifest
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import io.flutter.embedding.android.FlutterActivity
import io.flutter.embedding.engine.FlutterEngine
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel

class MainActivity : FlutterActivity() {
    private val channelName = "themarip/sms"
    private val requestCode = 7421
    private val readRequestCode = 7422
    private var pendingPermissionResult: MethodChannel.Result? = null
    private var pendingReadResult: MethodChannel.Result? = null

    override fun configureFlutterEngine(flutterEngine: FlutterEngine) {
        super.configureFlutterEngine(flutterEngine)
        MethodChannel(flutterEngine.dartExecutor.binaryMessenger, channelName).setMethodCallHandler { call, result ->
            handle(call, result)
        }
    }

    private fun isPermissionDeclared(permission: String): Boolean {
        return try {
            val info = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                packageManager.getPackageInfo(
                    packageName,
                    PackageManager.PackageInfoFlags.of(PackageManager.GET_PERMISSIONS.toLong())
                )
            } else {
                @Suppress("DEPRECATION")
                packageManager.getPackageInfo(packageName, PackageManager.GET_PERMISSIONS)
            }
            info.requestedPermissions?.contains(permission) == true
        } catch (_: Exception) {
            false
        }
    }

    private fun isSmsPermissionDeclared() = isPermissionDeclared(Manifest.permission.RECEIVE_SMS)

    private fun isInboxSyncDeclared() = isPermissionDeclared(Manifest.permission.READ_SMS)

    private fun hasReadPermission() =
        isInboxSyncDeclared() &&
        ContextCompat.checkSelfPermission(this, Manifest.permission.READ_SMS) == PackageManager.PERMISSION_GRANTED

    private fun hasPermission() =
        isSmsPermissionDeclared() &&
        ContextCompat.checkSelfPermission(this, Manifest.permission.RECEIVE_SMS) == PackageManager.PERMISSION_GRANTED

    private fun handle(call: MethodCall, result: MethodChannel.Result) {
        when (call.method) {
            "isDeclared" -> result.success(isSmsPermissionDeclared())
            "isInboxSyncAvailable" -> result.success(isInboxSyncDeclared())
            "hasReadPermission" -> result.success(hasReadPermission())
            "requestReadPermission" -> {
                if (!isInboxSyncDeclared()) { result.success(false); return }
                if (hasReadPermission()) { result.success(true); return }
                if (pendingReadResult != null) { result.error("busy", "Request in progress", null); return }
                pendingReadResult = result
                ActivityCompat.requestPermissions(this, arrayOf(Manifest.permission.READ_SMS), readRequestCode)
            }
            "syncInbox" -> {
                if (!hasReadPermission()) { result.error("no_permission", "READ_SMS not granted", null); return }
                val days = (call.argument<Int>("days") ?: 15).coerceIn(1, 30)
                Thread {
                    try {
                        val json = SmsInboxSync.run(applicationContext, days).toString()
                        runOnUiThread { result.success(json) }
                    } catch (e: Exception) {
                        runOnUiThread { result.error("sync_failed", e.message, null) }
                    }
                }.start()
            }
            "hasPermission" -> result.success(hasPermission())
            "requestPermission" -> {
                if (!isSmsPermissionDeclared()) { result.success(false); return }
                if (hasPermission()) { result.success(true); return }
                if (pendingPermissionResult != null) { result.error("busy", "Request in progress", null); return }
                pendingPermissionResult = result
                ActivityCompat.requestPermissions(this, arrayOf(Manifest.permission.RECEIVE_SMS), requestCode)
            }
            "configure" -> {
                val base = call.argument<String>("baseUrl")
                val senders = call.argument<List<String>>("senders") ?: emptyList()
                val token = call.argument<String>("token")
                val paused = call.argument<Boolean>("paused")
                if (base.isNullOrBlank()) { result.error("bad_args", "baseUrl required", null); return }
                SmsUploader.configure(applicationContext, base, senders, token, paused)
                // Drain anything queued while offline / signed out.
                Thread { SmsUploader.flush(applicationContext) }.start()
                result.success(null)
            }
            "setPaused" -> {
                val paused = call.argument<Boolean>("paused") ?: false
                SmsUploader.setPaused(applicationContext, paused)
                if (!paused) {
                    Thread { SmsUploader.flush(applicationContext) }.start()
                }
                result.success(null)
            }
            "isPaused" -> result.success(SmsUploader.isPaused(applicationContext))
            "clear" -> { SmsUploader.clear(applicationContext); result.success(null) }
            else -> result.notImplemented()
        }
    }

    override fun onRequestPermissionsResult(code: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(code, permissions, grantResults)
        if (code == requestCode) {
            pendingPermissionResult?.success(grantResults.isNotEmpty() && grantResults[0] == PackageManager.PERMISSION_GRANTED)
            pendingPermissionResult = null
        } else if (code == readRequestCode) {
            pendingReadResult?.success(grantResults.isNotEmpty() && grantResults[0] == PackageManager.PERMISSION_GRANTED)
            pendingReadResult = null
        }
    }
}
