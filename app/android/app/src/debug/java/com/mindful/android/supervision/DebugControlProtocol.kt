package com.mindful.android.supervision

import java.nio.ByteBuffer
import java.nio.charset.CodingErrorAction

/** A bounded, strict JSON reader: Android's JSONTokener accepts non-JSON syntax/coercions. */
internal object DebugControlProtocol {
    const val MAX_REQUEST_BYTES = 64 * 1024
    const val MAX_RESPONSE_BYTES = 256 * 1024
    const val MAX_BASE64_CHARS = ((MAX_REQUEST_BYTES + 2) / 3) * 4

    data class Request(val requestId: String, val command: String, val arguments: Map<String, Any?>)
    class Failure(val code: String) : RuntimeException(code)

    fun parse(bytes: ByteArray): Request {
        if (bytes.size > MAX_REQUEST_BYTES) throw Failure("request_too_large")
        val value = parseObject(bytes)
        exactKeys(value, setOf("requestId", "command", "arguments"))
        val requestId = value["requestId"] as? String ?: throw Failure("invalid_request")
        val command = value["command"] as? String ?: throw Failure("invalid_request")
        if (requestId.isBlank() || requestId.length !in 1..80 || requestId.any { Character.isISOControl(it) } ||
            command.isBlank() || command.length !in 1..80 || command.any { Character.isISOControl(it) }) {
            throw Failure("invalid_request")
        }
        @Suppress("UNCHECKED_CAST")
        val arguments = value["arguments"] as? Map<String, Any?> ?: throw Failure("invalid_request")
        return Request(requestId, command, arguments)
    }

    fun parseObject(bytes: ByteArray): Map<String, Any?> {
        if (bytes.size > MAX_REQUEST_BYTES) throw Failure("request_too_large")
        try {
            val decoder = Charsets.UTF_8.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT)
            @Suppress("UNCHECKED_CAST")
            return Reader(decoder.decode(ByteBuffer.wrap(bytes)).toString()).read() as? Map<String, Any?>
                ?: throw Failure("invalid_request")
        } catch (e: Failure) {
            throw e
        } catch (_: Exception) {
            throw Failure("invalid_request")
        }
    }

    fun exactKeys(value: Map<*, *>, keys: Set<String>) {
        if (value.keys != keys) throw Failure("invalid_argument")
    }

    private class Reader(private val source: String) {
        private var at = 0
        fun read(): Any? {
            val value = value(0)
            whitespace()
            check(at == source.length)
            return value
        }

        private fun value(depth: Int): Any? {
            check(depth <= 32)
            whitespace()
            check(at < source.length)
            return when (source[at]) {
                '{' -> objectValue(depth + 1)
                '[' -> arrayValue(depth + 1)
                '"' -> string()
                't' -> literal("true", true)
                'f' -> literal("false", false)
                'n' -> literal("null", null)
                '-', in '0'..'9' -> number()
                else -> throw Failure("invalid_request")
            }
        }

        private fun objectValue(depth: Int): Map<String, Any?> {
            at++
            val result = linkedMapOf<String, Any?>()
            whitespace()
            if (consume('}')) return result
            while (true) {
                whitespace()
                check(at < source.length && source[at] == '"')
                val key = string()
                check(!result.containsKey(key))
                whitespace()
                check(consume(':'))
                result[key] = value(depth)
                whitespace()
                if (consume('}')) return result
                check(consume(','))
            }
        }

        private fun arrayValue(depth: Int): List<Any?> {
            at++
            val result = mutableListOf<Any?>()
            whitespace()
            if (consume(']')) return result
            while (true) {
                result.add(value(depth))
                whitespace()
                if (consume(']')) return result
                check(consume(','))
            }
        }

        private fun string(): String {
            check(consume('"'))
            val result = StringBuilder()
            while (at < source.length) {
                val ch = source[at++]
                if (ch == '"') {
                    val text = result.toString()
                    var index = 0
                    while (index < text.length) {
                        val c = text[index++]
                        if (Character.isHighSurrogate(c)) {
                            check(index < text.length && Character.isLowSurrogate(text[index++]))
                        } else check(!Character.isLowSurrogate(c))
                    }
                    return text
                }
                check(ch >= ' ')
                if (ch != '\\') result.append(ch)
                else {
                    check(at < source.length)
                    result.append(when (source[at++]) {
                        '"' -> '"'
                        '\\' -> '\\'
                        '/' -> '/'
                        'b' -> '\b'
                        'f' -> '\u000c'
                        'n' -> '\n'
                        'r' -> '\r'
                        't' -> '\t'
                        'u' -> {
                            check(at + 4 <= source.length)
                            val hex = source.substring(at, at + 4)
                            check(hex.all { it in '0'..'9' || it in 'a'..'f' || it in 'A'..'F' })
                            at += 4
                            hex.toInt(16).toChar()
                        }
                        else -> throw Failure("invalid_request")
                    })
                }
            }
            throw Failure("invalid_request")
        }

        private fun number(): Number {
            val start = at
            consume('-')
            if (!consume('0')) {
                check(at < source.length && source[at] in '1'..'9')
                while (at < source.length && source[at] in '0'..'9') at++
            }
            var integral = true
            if (consume('.')) {
                integral = false
                digits()
            }
            if (consume('e') || consume('E')) {
                integral = false
                if (!consume('+')) consume('-')
                digits()
            }
            val raw = source.substring(start, at)
            if (integral) return raw.toLongOrNull() ?: throw Failure("invalid_request")
            val number = raw.toDoubleOrNull() ?: throw Failure("invalid_request")
            check(number.isFinite())
            return number // Deliberately retain floating type; native parsers reject integer coercion.
        }

        private fun digits() {
            val start = at
            while (at < source.length && source[at] in '0'..'9') at++
            check(at > start)
        }

        private fun literal(token: String, result: Any?): Any? {
            check(source.startsWith(token, at))
            at += token.length
            return result
        }

        private fun whitespace() {
            while (at < source.length && source[at] in " \t\r\n") at++
        }

        private fun consume(ch: Char): Boolean = if (at < source.length && source[at] == ch) {
            at++
            true
        } else false

        private fun check(condition: Boolean) {
            if (!condition) throw Failure("invalid_request")
        }
    }
}
