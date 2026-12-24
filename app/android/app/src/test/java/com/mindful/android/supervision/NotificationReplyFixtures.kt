package com.mindful.android.supervision

import android.content.SharedPreferences
import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID

internal fun replySource(rule: String = UUID.randomUUID().toString()) = NotificationReplyPolicy.Source(
    UUID.randomUUID().toString(), rule, UUID.randomUUID().toString(), UUID.randomUUID().toString())
internal fun replyRaw(entries: List<NotificationReplyPolicy.Entry>): String =
    JSONArray().apply { entries.forEach { put(JSONObject(it.projection())) } }.toString()
@Suppress("UNCHECKED_CAST")
internal fun replyEntries(snapshot: Map<String, Any>): List<Map<String, Any>> = snapshot["entries"] as List<Map<String, Any>>
internal fun replyError(code: String, action: () -> Any?) {
    val error = org.junit.Assert.assertThrows(NotificationReplyPolicy.Failure::class.java) { action() }
    org.junit.Assert.assertEquals(code, error.code)
    org.junit.Assert.assertEquals(code, error.message)
}

/** Counts every fluent editor commit, including thrown/failed memory-only writes. Not a disk. */
internal class NotificationReplyPreferences(
    val memory: SupervisionStorePersistenceTest.MemoryPreferences = SupervisionStorePersistenceTest.MemoryPreferences()
) : SharedPreferences by memory {
    var commits = 0
    var throwBefore = false
    var throwAfter = false
    var durableRaw: String? = null
    fun seed(raw: String) { memory.seed("entries", raw); durableRaw = raw }
    override fun edit(): SharedPreferences.Editor {
        val editor = memory.edit()
        return object : SharedPreferences.Editor by editor {
            override fun putString(key: String, value: String?): SharedPreferences.Editor {
                editor.putString(key, value)
                return this
            }
            override fun commit(): Boolean {
                commits++
                if (throwBefore) throw IllegalStateException("PRIVATE_THROW_BEFORE")
                val result = editor.commit()
                if (throwAfter) throw IllegalStateException("PRIVATE_THROW_AFTER")
                if (result) durableRaw = memory.getString("entries", null)
                return result
            }
        }
    }
}
