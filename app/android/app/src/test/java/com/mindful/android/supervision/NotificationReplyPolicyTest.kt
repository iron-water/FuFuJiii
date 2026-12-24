package com.mindful.android.supervision

import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class NotificationReplyPolicyTest {
    private val owner = "com.mindful.android"
    private fun entry(source: NotificationReplyPolicy.Source = replySource()) = NotificationReplyPolicy.Entry(
        source.id, source.ruleId, source.ruleVersion, source.publicationId, 123, "原文\n\"quoted\" \\ 文本", false)

    @Test fun identityBindsOpaqueSourceAndEveryPublicationRatherThanExtrasOrHashCode() {
        val source = replySource("任务 / ? # % +")
        val raw = NotificationReplyPolicy.identity(owner, source)
        assertEquals(source, NotificationReplyPolicy.parse(owner, raw))
        val variants = listOf(source, source.copy(id = UUID.randomUUID().toString()), source.copy(ruleId = "other"),
            source.copy(ruleVersion = UUID.randomUUID().toString()), source.copy(publicationId = UUID.randomUUID().toString()))
        assertEquals(variants.size, variants.map { NotificationReplyPolicy.identity(owner, it) }.toSet().size)
    }

    @Test fun malformedOrExternalIdentityAndUnboundParametersFailClosed() {
        val source = replySource("rule")
        val raw = NotificationReplyPolicy.identity(owner, source)
        for (invalid in listOf(null, "", raw + "/extra", raw + "?text=evil", raw + "#fragment",
            raw.replace(owner, "evil.example"), raw.replace(owner, "user@$owner"),
            raw.replace("/rule/", "/%72ule/"), raw.replace("/reply/", "/feedback/"),
            raw.replace(source.id, "1-1-1-1-1"), raw.replace(source.ruleVersion, "version"),
            raw.replace(source.publicationId, "publication"), "x".repeat(1025))) {
            assertNull(invalid, NotificationReplyPolicy.parse(owner, invalid))
        }
    }

    @Test fun strictJsonAllowsValidWhitespaceEscapesAndInclusiveBoundsWithoutTextNormalization() {
        val source = replySource("r".repeat(80))
        val value = entry(source).copy(receivedAtMs = NotificationReplyPolicy.MAX_TIME, text = "😀".repeat(500))
        val decoded = NotificationReplyPolicy.decode(" \n${replyRaw(listOf(value))}\t ")
        assertEquals(value, decoded.single())
        val escaped = entry()
        assertEquals(escaped, NotificationReplyPolicy.decode(replyRaw(listOf(escaped))).single())
    }

    @Test fun strictJsonRejectsAliasesDuplicateKeysUnknownFieldsTypesAndOutOfRangeValues() {
        val value = entry(replySource().copy(id = "abcdefab-1234-4234-8234-abcdefabcdef"))
        val raw = replyRaw(listOf(value))
        val invalid = listOf("[{}]", "[null]", "{}", "[]x", "[,]", "[1]", "[$raw]",
            raw.replace("\"reviewed\":false", "\"reviewed\":\"false\""),
            raw.replace("\"reviewed\":false", "\"reviewed\":false,\"unknown\":1"),
            raw.replace("\"reviewed\":false", "\"reviewed\":false,\"reviewed\":true"),
            raw.replace("\"receivedAtMs\":123", "\"receivedAtMs\":123.0"),
            raw.replace("\"receivedAtMs\":123", "\"receivedAtMs\":1e2"),
            raw.replace("\"receivedAtMs\":123", "\"receivedAtMs\":0123"),
            raw.replace("\"receivedAtMs\":123", "\"receivedAtMs\":-1"),
            raw.replace("\"receivedAtMs\":123", "\"receivedAtMs\":253402300800000"),
            raw.replace("\"id\":", "id:"), raw.replace('"', '\''), raw.dropLast(1) + ",]",
            raw.replace(value.id, value.id.uppercase()), replyRaw(listOf(value.copy(text = " padded "))),
            replyRaw(listOf(value.copy(text = "x".repeat(1001)))), replyRaw(listOf(value, value)))
        for (input in invalid) replyError("storage_error") { NotificationReplyPolicy.decode(input) }
        replyError("storage_error") {
            NotificationReplyPolicy.decode(replyRaw((0 until 51).map { entry() }))
        }
    }

    @Test fun ruleAndTextBoundsCountUtf16AndResultProjectionCannotBeMutated() {
        assertEquals(1000, NotificationReplyPolicy.text("😀".repeat(500)).length)
        replyError("invalid_argument") { NotificationReplyPolicy.text("😀".repeat(501)) }
        replyError("invalid_argument") { NotificationReplyPolicy.validateSource(replySource(" ")) }
        replyError("invalid_argument") { NotificationReplyPolicy.validateSource(replySource("r".repeat(81))) }
        val values = mutableListOf(entry())
        val snapshot = NotificationReplyPolicy.snapshot(values)
        values.clear()
        assertEquals(1, replyEntries(snapshot).size)
        assertThrows(UnsupportedOperationException::class.java) { (replyEntries(snapshot) as MutableList).clear() }
        assertThrows(UnsupportedOperationException::class.java) { (replyEntries(snapshot).first() as MutableMap)["text"] = "evil" }
    }

    @Test fun frozenWhitespaceIncludesBomNelAndAllContractEdgesWithoutChangingOpaqueRuleId() {
        val whitespace = (('\u0009'..'\u000d').toList() + listOf('\u0020', '\u0085', '\u00a0', '\u1680') +
            ('\u2000'..'\u200a').toList() + listOf('\u2028', '\u2029', '\u202f', '\u205f', '\u3000', '\ufeff'))
        for (char in whitespace) {
            assertEquals("inside${char}value", NotificationReplyPolicy.text("${char}inside${char}value${char}"))
            replyError("invalid_argument") { NotificationReplyPolicy.text("$char$char") }
            replyError("invalid_argument") { NotificationReplyPolicy.validateSource(replySource("$char$char")) }
            val source = replySource("${char}opaque${char}")
            assertEquals(source, NotificationReplyPolicy.parse(owner, NotificationReplyPolicy.identity(owner, source)))
        }
        assertEquals("\u001cvalue\u001c", NotificationReplyPolicy.text("\u001cvalue\u001c")) // not in frozen trim set
        assertEquals("\u200bvalue\u200b", NotificationReplyPolicy.text("\u200bvalue\u200b"))
    }

    @Test fun loneSurrogatesFailButCompleteEmojiPairsAndEscapedPairsArePreserved() {
        for (invalid in listOf("\ud800", "\udc00", "a\ud800b", "\udc00\ud800", "\ud800\ud800")) {
            replyError("invalid_argument") { NotificationReplyPolicy.text(invalid) }
            replyError("invalid_argument") { NotificationReplyPolicy.validateSource(replySource(invalid)) }
            replyError("storage_error") { NotificationReplyPolicy.decode(replyRaw(listOf(entry().copy(text = invalid)))) }
        }
        val emoji = entry(replySource("😀规则")).copy(text = "😀".repeat(500))
        assertEquals(emoji, NotificationReplyPolicy.decode(replyRaw(listOf(emoji))).single())
        val simple = entry().copy(text = "😀")
        val escaped = replyRaw(listOf(simple)).replace("😀", "\\uD83D\\uDE00")
        assertEquals(simple, NotificationReplyPolicy.decode(escaped).single())
    }

    @Test fun unicodeEscapeRejectsSignsNonHexAndShortTokensBeforeIntegerConversion() {
        val value = entry().copy(text = "ESCAPE_MARKER")
        val raw = replyRaw(listOf(value))
        for (escape in listOf("\\u+041", "\\u-001", "\\u12x4", "\\uZZZZ", "\\u12", "\\uD800", "\\uDC00")) {
            replyError("storage_error") { NotificationReplyPolicy.decode(raw.replace("ESCAPE_MARKER", escape)) }
        }
        assertEquals(value.copy(text = "A"), NotificationReplyPolicy.decode(raw.replace("ESCAPE_MARKER", "\\u0041")).single())
        assertEquals(value.copy(text = "😀"), NotificationReplyPolicy.decode(raw.replace("ESCAPE_MARKER", "\\uD83D\\uDE00")).single())
    }
}
