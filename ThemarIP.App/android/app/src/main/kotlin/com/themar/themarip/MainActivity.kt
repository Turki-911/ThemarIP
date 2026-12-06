package com.themar.themarip

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import io.flutter.embedding.android.FlutterActivity
import io.flutter.embedding.engine.FlutterEngine
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel

class MainActivity : FlutterActivity() {
    private val channelName = "themarip/sms"
    private val notifChannelName = "themarip/notifications"
    private val requestCode = 7421
    private val readRequestCode = 7422
    private val notifRequestCode = 7423
    private var pendingPermissionResult: MethodChannel.Result? = null
    private var pendingReadResult: MethodChannel.Result? = null
    private var pendingNotifPermissionResult: MethodChannel.Result? = null
    private var notifChannel: MethodChannel? = null
    private var pendingTapTransactionId: String? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        TransactionNotificationHelper.ensureChannel(applicationContext)
        captureTransactionId(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        val txId = captureTransactionId(intent)
        if (!txId.isNullOrBlank()) {
            notifChannel?.invokeMethod("onNotificationTap", txId)
            pendingTapTransactionId = null
        }
    }

    private fun captureTransactionId(intent: Intent?): String? {
        if (intent == null) return null
        val txId = intent.getStringExtra(TransactionNotificationHelper.EXTRA_TRANSACTION_ID)
            ?: intent.getStringExtra("transactionId")
        if (!txId.isNullOrBlank()) {
            pendingTapTransactionId = txId
        }
        return txId
    }

    override fun configureFlutterEngine(flutterEngine: FlutterEngine) {
        super.configureFlutterEngine(flutterEngine)
        MethodChannel(flutterEngine.dartExecutor.binaryMessenger, channelName).setMethodCallHandler { call, result ->
            handle(call, result)
        }
        notifChannel = MethodChannel(flutterEngine.dartExecutor.binaryMessenger, notifChannelName).also { ch ->
            ch.setMethodCallHandler { call, result -> handleNotificationCall(call, result) }
        }
    }

    private fun handleNotificationCall(call: MethodCall, result: MethodChannel.Result) {
        when (call.method) {
            "hasPermission" -> result.success(TransactionNotificationHelper.hasSystemPermission(this))
            "requestPermission" -> {
                if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) {
                    result.success(true)
                    return
                }
                if (TransactionNotificationHelper.hasSystemPermission(this)) {
                    result.success(true)
                    return
                }
                if (pendingNotifPermissionResult != null) {
                    result.error("busy", "Notification permission request in progress", null)
                    return
                }
                pendingNotifPermissionResult = result
                ActivityCompat.requestPermissions(
                    this,
                    arrayOf(Manifest.permission.POST_NOTIFICATIONS),
                    notifRequestCode
                )
            }
            "isEnabled" -> result.success(TransactionNotificationHelper.isEnabled(applicationContext))
            "setEnabled" -> {
                val enabled = call.argument<Boolean>("enabled") ?: true
                TransactionNotificationHelper.setEnabled(applicationContext, enabled)
                result.success(null)
            }
            "showLocalNotification" -> {
                val txId = call.argument<String>("transactionId") ?: ""
                val title = call.argument<String>("title") ?: "New Transaction Detected"
                val body = call.argument<String>("body") ?: ""
                result.success(TransactionNotificationHelper.show(applicationContext, txId, title, body))
            }
            "getInitialTransactionId" -> {
                val txId = pendingTapTransactionId
                pendingTapTransactionId = null
                result.success(txId)
            }
            else -> result.notImplemented()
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
        } else if (code == notifRequestCode) {
            pendingNotifPermissionResult?.success(grantResults.isNotEmpty() && grantResults[0] == PackageManager.PERMISSION_GRANTED)
            pendingNotifPermissionResult = null
        }
    }
}
