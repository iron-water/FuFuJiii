package com.mindful.android.sandbox

import java.nio.charset.StandardCharsets
import java.security.MessageDigest
import java.util.UUID

internal class SandboxException(val code: String) : Exception(code)

internal data class ExecutionKey(val sessionId: String, val executionId: String)

internal data class ExecutionRequest(
    val key: ExecutionKey,
    val argv: List<String>,
    val cwd: String,
    val timeoutMs: Long,
) {
    // Length-prefixed encoding: ["a", "bc"] must not alias ["ab", "c"].
    fun identity(runtimeVersion: String): String {
        val digest = MessageDigest.getInstance("SHA-256")
        (listOf(key.sessionId, key.executionId, runtimeVersion, cwd, timeoutMs.toString()) + argv).forEach {
            val bytes = it.toByteArray(StandardCharsets.UTF_8)
            digest.update(java.nio.ByteBuffer.allocate(4).putInt(bytes.size).array())
            digest.update(bytes)
        }
        return digest.digest().joinToString("") { "%02x".format(it.toInt() and 255) }
    }
}

internal object SandboxRequests {
    fun fields(value: Any?, required: Set<String>, optional: Set<String> = emptySet()): Map<*, *> {
        val map = value as? Map<*, *> ?: throw IllegalArgumentException("Expected map")
        require(map.keys.all { it is String && it in required + optional } && map.keys.containsAll(required)) {
            "Unexpected or missing fields"
        }
        return map
    }

    fun uuid(value: Any?): String {
        val text = value as? String ?: throw IllegalArgumentException("Expected UUID")
        require(Regex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}").matches(text)) {
            "Expected UUID"
        }
        return UUID.fromString(text).toString()
    }

    fun key(value: Any?): ExecutionKey {
        val map = fields(value, setOf("sessionId", "executionId"))
        return ExecutionKey(uuid(map["sessionId"]), uuid(map["executionId"]))
    }

    fun session(value: Any?): String = uuid(fields(value, setOf("sessionId"))["sessionId"])

    fun start(value: Any?): ExecutionRequest {
        val map = fields(value, setOf("sessionId", "executionId", "argv", "timeoutMs"), setOf("cwd"))
        val argv = map["argv"] as? List<*> ?: throw IllegalArgumentException("argv must be a list")
        require(argv.size in 1..128) { "argv must have 1..128 entries" }
        var size = 0
        val args = argv.map { item ->
            val text = item as? String ?: throw IllegalArgumentException("argv entries must be strings")
            require(text.indexOf('\u0000') < 0 && validUnicode(text)) { "Invalid argv string" }
            size += text.toByteArray(StandardCharsets.UTF_8).size
            require(size <= 8192) { "argv exceeds 8192 UTF-8 bytes" }
            text
        }
        require(args.first().isNotEmpty() && !args.first().startsWith("-")) { "Invalid executable" }
        val cwd = if (map.containsKey("cwd")) map["cwd"] as? String
            ?: throw IllegalArgumentException("cwd must be a string") else "."
        require(cwd.isNotEmpty() && cwd.toByteArray(StandardCharsets.UTF_8).size <= 512 && validUnicode(cwd)) {
            "Invalid cwd"
        }
        require(!cwd.startsWith('/') && cwd.none { it == '\\' || it == ':' || it == '\u0000' } &&
            cwd.split('/').none { it == ".." }) { "cwd must stay within workspace" }
        val canonicalCwd = cwd.split('/').filter { it.isNotEmpty() && it != "." }.joinToString("/").ifEmpty { "." }
        val timeout = integer(map["timeoutMs"])
        require(timeout in 1000L..300000L) { "timeoutMs outside 1000..300000" }
        return ExecutionRequest(ExecutionKey(uuid(map["sessionId"]), uuid(map["executionId"])), args.toList(), canonicalCwd, timeout)
    }

    fun integer(value: Any?): Long = when (value) {
        is Int -> value.toLong()
        is Long -> value
        else -> throw IllegalArgumentException("Expected integer")
    }

    private fun validUnicode(text: String): Boolean {
        var i = 0
        while (i < text.length) {
            val c = text[i++]
            if (Character.isHighSurrogate(c)) {
                if (i == text.length || !Character.isLowSurrogate(text[i++])) return false
            } else if (Character.isLowSurrogate(c)) return false
        }
        return true
    }
}

internal data class OutputSnapshot(val text: String, val totalBytes: Long, val truncated: Boolean)

/** A byte-bounded head/tail ring. Decodes only complete UTF-8 boundary sequences. */
internal class BoundedOutput(private val capacity: Int = 65536) {
    init { require(capacity >= 8) }
    private val head = ByteArray(capacity / 2)
    private val tail = ByteArray(capacity - head.size)
    private var headSize = 0
    private var tailSize = 0
    private var tailStart = 0
    private var total = 0L

    @Synchronized fun append(bytes: ByteArray, count: Int) {
        require(count in 0..bytes.size)
        total = if (Long.MAX_VALUE - total < count) Long.MAX_VALUE else total + count
        var offset = 0
        val headCount = minOf(count, head.size - headSize)
        bytes.copyInto(head, headSize, 0, headCount)
        headSize += headCount
        offset += headCount
        while (offset < count) {
            if (tailSize < tail.size) {
                tail[(tailStart + tailSize) % tail.size] = bytes[offset++]
                tailSize++
            } else {
                tail[tailStart] = bytes[offset++]
                tailStart = (tailStart + 1) % tail.size
            }
        }
    }

    @Synchronized fun snapshot(): OutputSnapshot {
        val last = ByteArray(tailSize) { tail[(tailStart + it) % tail.size] }
        val truncated = total > capacity
        val text = if (!truncated) {
            decodeComplete(head.copyOf(headSize) + last, false)
        } else {
            // No inserted marker: even with replacement decoding, the output stays byte bounded.
            decodeComplete(head.copyOf(headSize), false) + decodeComplete(last, true)
        }
        return OutputSnapshot(limitUtf8(text, capacity), total, truncated)
    }

    private fun decodeComplete(bytes: ByteArray, trimStart: Boolean): String {
        var start = 0
        if (trimStart) while (start < bytes.size && bytes[start].toInt() and 0xc0 == 0x80) start++
        var end = bytes.size
        if (end > start) {
            var lead = end - 1
            while (lead > start && bytes[lead].toInt() and 0xc0 == 0x80) lead--
            val first = bytes[lead].toInt() and 255
            val expected = when {
                first and 0x80 == 0 -> 1
                first and 0xe0 == 0xc0 -> 2
                first and 0xf0 == 0xe0 -> 3
                first and 0xf8 == 0xf0 -> 4
                else -> 1
            }
            if (end - lead < expected) end = lead
        }
        return String(bytes, start, end - start, StandardCharsets.UTF_8)
    }

    private fun limitUtf8(text: String, max: Int): String {
        var bytes = 0
        var i = 0
        while (i < text.length) {
            val cp = text.codePointAt(i)
            val n = when { cp < 0x80 -> 1; cp < 0x800 -> 2; cp < 0x10000 -> 3; else -> 4 }
            if (bytes + n > max) break
            bytes += n
            i += Character.charCount(cp)
        }
        return text.substring(0, i)
    }
}
