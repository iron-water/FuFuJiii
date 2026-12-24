package com.mindful.android.supervision

import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class NotificationReplyBridgeTest {
    private class Result : MethodChannel.Result {
        var value: Any? = null
        var code: String? = null
        var message: String? = null
        var unsupported = false
        override fun success(result: Any?) { value = result }
        override fun error(errorCode: String, errorMessage: String?, errorDetails: Any?) { code = errorCode; message = errorMessage }
        override fun notImplemented() { unsupported = true }
    }
    private fun call(bridge: NotificationReplyBridge, method: String, args: Any? = null): Result = Result().also {
        bridge.onMethodCall(MethodCall(method, args), it)
    }

    @Test fun exactChannelMethodsAndArgumentsReturnSnapshotOnlyAfterStoreSuccess() {
        val store = NotificationReplyStore(NotificationReplyPreferences())
        val bridge = NotificationReplyBridge(store)
        assertNotNull(call(bridge, "getSnapshot").value)
        assertNotNull(call(bridge, "getSnapshot", emptyMap<String, Any>()).value)
        val source = replySource()
        store.append(source, "private", 1)
        val result = call(bridge, "markReviewed", mapOf("id" to source.id))
        @Suppress("UNCHECKED_CAST") val snapshot = result.value as Map<String, Any>
        assertEquals(true, replyEntries(snapshot).single()["reviewed"])
        assertNull(result.code)
        assertTrue(call(bridge, "writeRules", mapOf("id" to source.id)).unsupported)
    }

    @Test fun malformedArgumentsAndMissingEntryProduceFixedErrorsWithoutInputEcho() {
        val bridge = NotificationReplyBridge(NotificationReplyStore(NotificationReplyPreferences()))
        for (argument in listOf("PRIVATE_INPUT", listOf(1), mapOf("extra" to "PRIVATE_INPUT"))) {
            assertEquals("invalid_argument", call(bridge, "getSnapshot", argument).code)
        }
        for (argument in listOf(null, emptyMap<String, Any>(), mapOf("id" to ""), mapOf("id" to 1),
            mapOf("id" to "PRIVATE_INPUT"), mapOf("id" to UUID.randomUUID().toString(), "extra" to 1))) {
            val result = call(bridge, "markReviewed", argument)
            assertEquals("invalid_argument", result.code)
            assertEquals(result.code, result.message)
            assertNull(result.value)
        }
        assertEquals("not_found", call(bridge, "markReviewed", mapOf("id" to UUID.randomUUID().toString())).code)
    }

    @Test fun dirtyOrCorruptInboxNeverBecomesAnEmptySuccessfulSnapshot() {
        val prefs = NotificationReplyPreferences()
        val store = NotificationReplyStore(prefs)
        val bridge = NotificationReplyBridge(store)
        prefs.memory.failCommits = true
        prefs.memory.applyBeforeFailure = true
        val source = replySource()
        replyError("storage_error") { store.append(source, "PRIVATE_TEXT", 1) }
        val failed = call(bridge, "getSnapshot")
        assertEquals("storage_error", failed.code)
        assertEquals("storage_error", failed.message)
        assertNull(failed.value)
        prefs.memory.failCommits = false
        prefs.memory.seed("entries", "broken PRIVATE_TEXT")
        val corrupt = call(bridge, "getSnapshot")
        assertEquals("storage_error", corrupt.code)
        assertNull(corrupt.value)
    }
}
