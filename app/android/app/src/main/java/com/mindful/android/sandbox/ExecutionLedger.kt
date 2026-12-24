package com.mindful.android.sandbox

import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.nio.file.Files
import java.nio.file.StandardCopyOption

internal val TERMINAL_STATES = setOf("exited", "timedOut", "cancelled", "failed", "interrupted", "unknown")

internal data class LedgerEntry(
    val key: ExecutionKey,
    val identity: String,
    val state: String,
    val exitCode: Int?,
    val output: OutputSnapshot,
    val startedAtMs: Long?,
    val finishedAtMs: Long?,
    val cleanup: String,
    val error: String?,
) {
    fun receipt(): Map<String, Any?> = linkedMapOf(
        "schemaVersion" to 1, "executionId" to key.executionId, "state" to state,
        "exitCode" to exitCode, "output" to output.text, "totalOutputBytes" to output.totalBytes,
        "truncated" to output.truncated, "startedAtMs" to startedAtMs,
        "finishedAtMs" to finishedAtMs, "cleanup" to cleanup, "error" to error,
    )
}

/** Finite, atomic ledger; requests are never replayed. No argv, environment or credentials are stored. */
internal class ExecutionLedger(private val file: File, private val limit: Int = 32) {
    fun load(): List<LedgerEntry> {
        if (!file.exists()) return emptyList()
        if (file.length() > MAX_LEDGER_BYTES) throw SandboxException("ledger_corrupt")
        try {
            val root = JSONObject(file.readText(Charsets.UTF_8))
            check(root.getInt("schemaVersion") == 1)
            val items = root.getJSONArray("records")
            check(items.length() <= limit)
            return (0 until items.length()).map { i ->
                val item = items.getJSONObject(i)
                val key = ExecutionKey(SandboxRequests.uuid(item.getString("sessionId")), SandboxRequests.uuid(item.getString("executionId")))
                val identity = item.getString("identity")
                check(identity.isEmpty() || Regex("[a-f0-9]{64}").matches(identity))
                val state = item.getString("state")
                check(state in TERMINAL_STATES || state in setOf("queued", "starting", "running", "cancelling"))
                val text = item.getString("output")
                check(text.toByteArray(Charsets.UTF_8).size <= 65536)
                val total = item.getLong("totalOutputBytes")
                check(total >= 0)
                val started = item.nullLong("startedAtMs")
                val interrupted = state !in TERMINAL_STATES
                LedgerEntry(
                    key, identity, if (interrupted) "interrupted" else state,
                    if (interrupted || item.isNull("exitCode")) null else item.getInt("exitCode"),
                    OutputSnapshot(text, total, item.getBoolean("truncated")), started,
                    if (interrupted) null else item.nullLong("finishedAtMs"),
                    if (interrupted) "unknown" else item.getString("cleanup"),
                    if (interrupted) "process_restarted" else if (item.isNull("error")) null else item.getString("error"),
                )
            }
        } catch (_: Exception) { throw SandboxException("ledger_corrupt") }
    }

    fun save(entries: List<LedgerEntry>) {
        check(entries.size <= limit)
        if (!file.parentFile!!.mkdirs() && !file.parentFile!!.isDirectory) throw SandboxException("storage_error")
        val array = JSONArray()
        entries.forEach { entry ->
            val json = JSONObject()
            entry.receipt().forEach { (key, value) -> json.put(key, value ?: JSONObject.NULL) }
            json.put("sessionId", entry.key.sessionId)
            json.put("identity", entry.identity)
            array.put(json)
        }
        val bytes = JSONObject().put("schemaVersion", 1).put("records", array).toString().toByteArray(Charsets.UTF_8)
        if (bytes.size > MAX_LEDGER_BYTES) throw SandboxException("ledger_too_large")
        val staging = File(file.parentFile, "${file.name}.new")
        try {
            FileOutputStream(staging).use { output -> output.write(bytes); output.fd.sync() }
            Files.move(staging.toPath(), file.toPath(), StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
        } catch (_: Exception) { throw SandboxException("storage_error") }
        finally { staging.delete() }
    }

    private fun JSONObject.nullLong(key: String): Long? = if (isNull(key)) null else getLong(key)
    companion object { const val MAX_LEDGER_BYTES = 16L * 1024 * 1024 }
}
