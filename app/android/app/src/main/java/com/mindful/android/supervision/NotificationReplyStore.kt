package com.mindful.android.supervision

import android.content.Context
import android.content.SharedPreferences
import org.json.JSONArray
import org.json.JSONObject
import java.util.WeakHashMap

/** Separate inbox; supervision preferences and rules are never read or written. */
internal class NotificationReplyStore internal constructor(private val prefs: SharedPreferences) {
    constructor(context: Context) : this(context.applicationContext.getSharedPreferences(
        "fufujiii_notification_replies_v1", Context.MODE_PRIVATE))

    fun getSnapshot(): Map<String, Any> = synchronized(LOCK) {
        repairDirtyLocked()
        NotificationReplyPolicy.snapshot(readLocked())
    }

    fun append(source: NotificationReplyPolicy.Source, rawText: String, nowMs: Long): NotificationReplyPolicy.Entry {
        NotificationReplyPolicy.validateSource(source)
        val text = NotificationReplyPolicy.text(rawText)
        if (nowMs !in 0..NotificationReplyPolicy.MAX_TIME) throw NotificationReplyPolicy.Failure("invalid_argument")
        return synchronized(LOCK) {
            repairDirtyLocked()
            val entries = readLocked()
            entries.firstOrNull { it.id == source.id }?.let { previous ->
                if (previous.source != source || previous.text != text) throw NotificationReplyPolicy.Failure("operation_conflict")
                return@synchronized previous
            }
            if (entries.any { it.publicationId == source.publicationId }) {
                throw NotificationReplyPolicy.Failure("operation_conflict")
            }
            val next = entries.toMutableList()
            if (next.size == NotificationReplyPolicy.LIMIT) {
                val oldestReviewed = next.indexOfLast { it.reviewed }
                if (oldestReviewed < 0) throw NotificationReplyPolicy.Failure("inbox_full")
                next.removeAt(oldestReviewed)
            }
            val entry = NotificationReplyPolicy.Entry(source.id, source.ruleId, source.ruleVersion,
                source.publicationId, nowMs, text, false)
            next.add(0, entry)
            commitLocked(encode(next))
            entry
        }
    }

    fun markReviewed(id: String): Map<String, Any> {
        if (!NotificationReplyPolicy.uuid(id)) throw NotificationReplyPolicy.Failure("invalid_argument")
        return synchronized(LOCK) {
            repairDirtyLocked()
            val entries = readLocked()
            val index = entries.indexOfFirst { it.id == id }
            if (index < 0) throw NotificationReplyPolicy.Failure("not_found")
            if (!entries[index].reviewed) {
                val next = entries.toMutableList()
                next[index] = next[index].copy(reviewed = true)
                commitLocked(encode(next))
                NotificationReplyPolicy.snapshot(next)
            } else NotificationReplyPolicy.snapshot(entries)
        }
    }

    private fun repairDirtyLocked() {
        if (dirty[prefs] != true) return
        val raw = currentRaw()
        NotificationReplyPolicy.decode(raw) // Never repair corrupt current data as an empty inbox.
        commitLocked(raw)
    }

    private fun currentRaw(): String = try {
        if (!prefs.contains(KEY)) "[]" else prefs.getString(KEY, null)
            ?: throw NotificationReplyPolicy.Failure("storage_error")
    } catch (_: Exception) { throw NotificationReplyPolicy.Failure("storage_error") }

    private fun readLocked(): List<NotificationReplyPolicy.Entry> = NotificationReplyPolicy.decode(currentRaw())

    private fun commitLocked(raw: String) {
        dirty[prefs] = true // Set before edit/commit, including throwing implementations.
        try {
            if (!prefs.edit().putString(KEY, raw).commit()) throw NotificationReplyPolicy.Failure("storage_error")
        } catch (_: Exception) { throw NotificationReplyPolicy.Failure("storage_error") }
        dirty.remove(prefs)
    }

    private fun encode(entries: List<NotificationReplyPolicy.Entry>): String =
        JSONArray().apply { entries.forEach { put(JSONObject(it.projection())) } }.toString()

    companion object {
        private const val KEY = "entries"
        private val LOCK = Any()
        private val dirty = WeakHashMap<SharedPreferences, Boolean>()
    }
}
