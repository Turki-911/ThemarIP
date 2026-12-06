package com.themar.themarip

import android.content.Context
import android.net.Uri
import org.json.JSONObject

/**
 * Optional, user-initiated history sync: reads the device SMS inbox for the last N days, keeps only
 * messages from supported bank senders and uploads them oldest-first through the normal ingest API.
 *
 * Duplicate protection (defence in depth):
 *  1. Device: every successfully delivered message is remembered (sender + timestamp + body hash)
 *     so re-running the sync never re-sends it.
 *  2. Server: exact message-hash guard, bank-reference guard and an amount/direction/time/balance guard
 *     (also catches messages already captured by the live listener or imported from a statement).
 */
object SmsInboxSync {
    private const val PREFS = "themarip_sms_sync"
    private const val KEY_SENT = "sent_keys"
    private const val MAX_KEYS = 3000
    private const val MAX_MESSAGES = 500

    private val lock = Any()

    private fun key(sender: String, date: Long, body: String): String =
        "${sender.trim().lowercase()}|$date|${body.hashCode()}"

    fun run(ctx: Context, days: Int): JSONObject {
        val result = JSONObject()
        var scanned = 0
        var matched = 0
        var saved = 0
        var duplicates = 0
        var skippedKnown = 0
        var unparsed = 0
        var failed = 0

        val cutoff = System.currentTimeMillis() - days.toLong() * 24L * 60L * 60L * 1000L
        val prefs = ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
        val sent: MutableSet<String> = synchronized(lock) {
            HashSet(prefs.getStringSet(KEY_SENT, emptySet()) ?: emptySet())
        }

        val rows = ArrayList<Triple<String, String, Long>>()
        ctx.contentResolver.query(
            Uri.parse("content://sms/inbox"),
            arrayOf("address", "body", "date"),
            "date >= ?",
            arrayOf(cutoff.toString()),
            "date ASC"
        )?.use { c ->
            val iAddr = c.getColumnIndexOrThrow("address")
            val iBody = c.getColumnIndexOrThrow("body")
            val iDate = c.getColumnIndexOrThrow("date")
            while (c.moveToNext()) {
                scanned++
                val sender = c.getString(iAddr) ?: continue
                val body = c.getString(iBody) ?: continue
                if (!SmsUploader.isSupportedSender(ctx, sender, ignorePaused = true)) continue
                rows.add(Triple(sender, body, c.getLong(iDate)))
            }
        }

        matched = rows.size
        val toSend = if (rows.size > MAX_MESSAGES) rows.subList(rows.size - MAX_MESSAGES, rows.size) else rows

        for ((sender, body, date) in toSend) {
            val k = key(sender, date, body)
            if (sent.contains(k)) { skippedKnown++; continue }

            val r = SmsUploader.ingestForSync(ctx, sender, body, date)
            if (!r.delivered) { failed++; continue } // network/auth problem: leave unmarked so a re-run retries it

            when (r.status) {
                "Saved" -> saved++
                "Duplicate" -> duplicates++
                else -> unparsed++ // NoRule / NoMatch / ValidationFailed (e.g. OTPs, promos)
            }
            sent.add(k)
        }

        synchronized(lock) {
            val trimmed = if (sent.size > MAX_KEYS) sent.toList().takeLast(MAX_KEYS).toSet() else sent
            prefs.edit().putStringSet(KEY_SENT, trimmed).apply()
        }

        return result
            .put("days", days)
            .put("scanned", scanned)
            .put("matched", matched)
            .put("saved", saved)
            .put("duplicates", duplicates + skippedKnown)
            .put("ignored", unparsed)
            .put("failed", failed)
    }
}
