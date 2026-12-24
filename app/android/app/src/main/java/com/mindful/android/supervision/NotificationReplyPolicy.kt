package com.mindful.android.supervision

import java.net.URI
import java.net.URLDecoder
import java.net.URLEncoder
import java.util.Collections
import java.util.UUID

internal object NotificationReplyPolicy {
    const val ACTION = "com.mindful.android.supervision.NOTIFICATION_REPLY"
    const val RESULT_KEY = "fufujiii_reply_text"
    const val MAX_TIME = 253402300799999L
    const val LIMIT = 50

    class Failure(val code: String) : RuntimeException(code)

    data class Source(val id: String, val ruleId: String, val ruleVersion: String, val publicationId: String)
    data class Entry(val id: String, val ruleId: String, val ruleVersion: String,
                     val publicationId: String, val receivedAtMs: Long, val text: String, val reviewed: Boolean) {
        val source: Source get() = Source(id, ruleId, ruleVersion, publicationId)
        fun projection(): Map<String, Any> = Collections.unmodifiableMap(linkedMapOf(
            "id" to id, "ruleId" to ruleId, "ruleVersion" to ruleVersion, "publicationId" to publicationId,
            "receivedAtMs" to receivedAtMs, "text" to text, "reviewed" to reviewed))
    }

    fun validateSource(source: Source) {
        if (!uuid(source.id) || !uuid(source.ruleVersion) || !uuid(source.publicationId) ||
            trim(source.ruleId).isEmpty() || source.ruleId.length > 80 || !wellFormed(source.ruleId)) throw Failure("invalid_argument")
    }

    fun text(value: String): String = trim(value).also {
        if (it.isEmpty() || it.length > 1000 || !wellFormed(it)) throw Failure("invalid_argument")
    }

    // Frozen with Dart; never rely on language/runtime-specific whitespace tables.
    private fun whitespace(char: Char): Boolean = char in '\u0009'..'\u000d' || char == '\u0020' ||
        char == '\u0085' || char == '\u00a0' || char == '\u1680' || char in '\u2000'..'\u200a' ||
        char == '\u2028' || char == '\u2029' || char == '\u202f' || char == '\u205f' ||
        char == '\u3000' || char == '\ufeff'
    private fun trim(value: String): String {
        var first = 0
        var last = value.length
        while (first < last && whitespace(value[first])) first++
        while (last > first && whitespace(value[last - 1])) last--
        return value.substring(first, last)
    }
    private fun wellFormed(value: String): Boolean {
        var index = 0
        while (index < value.length) {
            val char = value[index++]
            if (char in '\ud800'..'\udbff') {
                if (index == value.length || value[index++] !in '\udc00'..'\udfff') return false
            } else if (char in '\udc00'..'\udfff') return false
        }
        return true
    }

    fun validateEntry(entry: Entry) {
        validateSource(entry.source)
        if (entry.receivedAtMs !in 0..MAX_TIME || text(entry.text) != entry.text) throw Failure("invalid_argument")
    }

    fun uuid(value: String): Boolean = runCatching { UUID.fromString(value).toString() == value }.getOrDefault(false)
    fun identity(owner: String, source: Source): String {
        validateSource(source)
        if (!Regex("[A-Za-z_][A-Za-z0-9_]*(\\.[A-Za-z_][A-Za-z0-9_]*)+").matches(owner)) throw Failure("invalid_argument")
        return "fufujiii-notification://$owner/reply/" + listOf(source.ruleId, source.ruleVersion,
            source.publicationId, source.id).joinToString("/") {
                URLEncoder.encode(it, "UTF-8").replace("+", "%20")
            }
    }

    fun parse(owner: String, raw: String?): Source? = runCatching {
        require(raw != null && raw.length <= 1024)
        val uri = URI(raw)
        require(uri.scheme == "fufujiii-notification" && uri.rawAuthority == owner && uri.port == -1 &&
            uri.rawQuery == null && uri.rawFragment == null && uri.rawUserInfo == null)
        val parts = uri.rawPath.split('/')
        require(parts.size == 6 && parts[0].isEmpty() && parts[1] == "reply")
        val values = parts.drop(2).map { URLDecoder.decode(it, "UTF-8") }
        val source = Source(values[3], values[0], values[1], values[2])
        require(identity(owner, source) == raw)
        source
    }.getOrNull()

    fun snapshot(entries: List<Entry>): Map<String, Any> = Collections.unmodifiableMap(linkedMapOf(
        "schemaVersion" to 1,
        "entries" to Collections.unmodifiableList(entries.map { it.projection() })))

    /** org.json accepts non-JSON aliases; this persisted format accepts strict JSON only. */
    fun decode(raw: String): List<Entry> = try {
        Reader(raw).read()
    } catch (_: Exception) { throw Failure("storage_error") }

    private class Reader(private val raw: String) {
        private var offset = 0
        private fun whitespace() { while (offset < raw.length && raw[offset] in " \t\r\n") offset++ }
        private fun eat(char: Char): Boolean {
            whitespace()
            return (offset < raw.length && raw[offset] == char).also { if (it) offset++ }
        }
        private fun expect(char: Char) { require(eat(char)) }
        private fun string(): String {
            expect('"')
            val value = StringBuilder()
            while (offset < raw.length) {
                val char = raw[offset++]
                if (char == '"') return value.toString()
                require(char >= ' ')
                if (char != '\\') value.append(char) else {
                    require(offset < raw.length)
                    when (val escaped = raw[offset++]) {
                        '"', '\\', '/' -> value.append(escaped)
                        'b' -> value.append('\b')
                        'f' -> value.append('\u000c')
                        'n' -> value.append('\n')
                        'r' -> value.append('\r')
                        't' -> value.append('\t')
                        'u' -> {
                            require(offset + 4 <= raw.length)
                            val hex = raw.substring(offset, offset + 4)
                            // toInt(radix) alone also accepts signs; JSON permits ASCII hex only.
                            require(hex.all { it in "0123456789abcdefABCDEF" })
                            value.append(hex.toInt(16).toChar())
                            offset += 4
                        }
                        else -> throw IllegalArgumentException()
                    }
                }
            }
            throw IllegalArgumentException()
        }
        private fun timestamp(): Long {
            whitespace()
            val start = offset
            if (offset < raw.length && raw[offset] == '-') offset++
            require(offset < raw.length && raw[offset] in '0'..'9')
            if (raw[offset] == '0') offset++ else while (offset < raw.length && raw[offset] in '0'..'9') offset++
            return raw.substring(start, offset).toLong()
        }
        private fun boolean(): Boolean {
            whitespace()
            if (raw.startsWith("true", offset)) { offset += 4; return true }
            require(raw.startsWith("false", offset))
            offset += 5
            return false
        }
        fun read(): List<Entry> {
            expect('[')
            val entries = mutableListOf<Entry>()
            if (!eat(']')) {
                do {
                    require(entries.size < LIMIT)
                    expect('{')
                    val strings = mutableMapOf<String, String>()
                    val keys = mutableSetOf<String>()
                    var at: Long? = null
                    var reviewed: Boolean? = null
                    do {
                        val key = string()
                        require(keys.add(key))
                        expect(':')
                        when (key) {
                            "id", "ruleId", "ruleVersion", "publicationId", "text" -> strings[key] = string()
                            "receivedAtMs" -> at = timestamp()
                            "reviewed" -> reviewed = boolean()
                            else -> throw IllegalArgumentException()
                        }
                    } while (eat(','))
                    expect('}')
                    require(keys == setOf("id", "ruleId", "ruleVersion", "publicationId", "receivedAtMs", "text", "reviewed"))
                    entries.add(Entry(strings.getValue("id"), strings.getValue("ruleId"), strings.getValue("ruleVersion"),
                        strings.getValue("publicationId"), requireNotNull(at), strings.getValue("text"), requireNotNull(reviewed))
                        .also { validateEntry(it) })
                } while (eat(','))
                expect(']')
            }
            whitespace()
            require(offset == raw.length && entries.map { it.id }.toSet().size == entries.size &&
                entries.map { it.publicationId }.toSet().size == entries.size)
            return Collections.unmodifiableList(entries)
        }
    }
}
