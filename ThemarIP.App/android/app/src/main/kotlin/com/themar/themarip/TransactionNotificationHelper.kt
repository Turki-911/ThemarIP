package com.themar.themarip

import android.Manifest
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import androidx.core.content.ContextCompat

/**
 * Lightweight native Android notification helper for SMS transaction alerts.
 * Works when the app is active, backgrounded, or closed, respects user preferences and
 * Android 13+ POST_NOTIFICATIONS permission, deduplicates by transactionId, and attaches
 * a tap PendingIntent to open the matching transaction details in Flutter.
 */
object TransactionNotificationHelper {
    const val CHANNEL_ID = "themarip_transactions"
    const val EXTRA_TRANSACTION_ID = "extra_transaction_id"

    private const val PREFS = "themarip_tx_notifications"
    private const val KEY_ENABLED = "enabled"
    private const val KEY_NOTIFIED_IDS = "notified_tx_ids"
    private const val MAX_NOTIFIED_IDS = 500
    private val lock = Any()

    fun isEnabled(ctx: Context): Boolean =
        ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE).getBoolean(KEY_ENABLED, true)

    fun setEnabled(ctx: Context, enabled: Boolean) {
        ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit()
            .putBoolean(KEY_ENABLED, enabled)
            .apply()
    }

    fun hasSystemPermission(ctx: Context): Boolean {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) return true
        return ContextCompat.checkSelfPermission(
            ctx,
            Manifest.permission.POST_NOTIFICATIONS
        ) == PackageManager.PERMISSION_GRANTED
    }

    fun ensureChannel(ctx: Context) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return
        val manager = ctx.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
        if (manager.getNotificationChannel(CHANNEL_ID) != null) return
        val channel = NotificationChannel(
            CHANNEL_ID,
            "Transaction Alerts",
            NotificationManager.IMPORTANCE_HIGH
        ).apply {
            description = "Alerts when a new bank SMS transaction is saved."
        }
        manager.createNotificationChannel(channel)
    }

    /**
     * Shows a deduplicated OS notification for [transactionId].
     * Returns true if posted, false if suppressed (disabled, no permission, or already shown).
     */
    fun show(ctx: Context, transactionId: String, title: String, body: String): Boolean {
        if (transactionId.isBlank() || title.isBlank() || body.isBlank()) return false
        if (!isEnabled(ctx) || !hasSystemPermission(ctx)) return false

        synchronized(lock) {
            val prefs = ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
            val seen = HashSet(prefs.getStringSet(KEY_NOTIFIED_IDS, emptySet()) ?: emptySet())
            if (seen.contains(transactionId)) return false
            seen.add(transactionId)
            val trimmed = if (seen.size > MAX_NOTIFIED_IDS) seen.toList().takeLast(MAX_NOTIFIED_IDS).toSet() else seen
            prefs.edit().putStringSet(KEY_NOTIFIED_IDS, trimmed).apply()
        }

        ensureChannel(ctx)

        val intent = Intent(ctx, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_NEW_TASK
            putExtra(EXTRA_TRANSACTION_ID, transactionId)
        }
        val requestCode = transactionId.hashCode()
        val pendingFlags = PendingIntent.FLAG_UPDATE_CURRENT or
            (if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) PendingIntent.FLAG_IMMUTABLE else 0)
        val pendingIntent = PendingIntent.getActivity(ctx, requestCode, intent, pendingFlags)

        val notification = NotificationCompat.Builder(ctx, CHANNEL_ID)
            .setSmallIcon(R.mipmap.ic_launcher)
            .setContentTitle(title)
            .setContentText(body)
            .setStyle(NotificationCompat.BigTextStyle().bigText(body))
            .setPriority(NotificationCompat.PRIORITY_HIGH)
            .setAutoCancel(true)
            .setContentIntent(pendingIntent)
            .build()

        return try {
            NotificationManagerCompat.from(ctx).notify(requestCode, notification)
            true
        } catch (_: SecurityException) {
            false
        }
    }
}
