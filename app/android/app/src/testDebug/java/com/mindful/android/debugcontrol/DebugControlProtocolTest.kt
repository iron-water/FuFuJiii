package com.mindful.android.supervision

import org.junit.Assert.*
import org.junit.Test

/** Debug-only tests: release variants do not contain DebugControlProtocol. */
class DebugControlProtocolTest {
    private fun request(arguments: String = "{}", command: String = "snapshot") =
        """{"requestId":"关联😀","command":"$command","arguments":$arguments}""".toByteArray(Charsets.UTF_8)

    private fun rejected(bytes: ByteArray) {
        try {
            DebugControlProtocol.parse(bytes)
            fail("request accepted")
        } catch (e: DebugControlProtocol.Failure) {
            assertTrue(e.code in setOf("invalid_request", "invalid_argument", "request_too_large"))
            assertFalse(e.message.orEmpty().contains("SECRET"))
        }
    }

    @Test fun utf8AndNullArePreservedWithoutNumberCoercion() {
        val parsed = DebugControlProtocol.parse(request("""{"time":9007199254740993,"decimal":1.0,"no":null,"enabled":false}"""))
        assertEquals("关联😀", parsed.requestId)
        assertEquals(9007199254740993L, parsed.arguments["time"])
        assertTrue(parsed.arguments["decimal"] is Double)
        assertTrue(parsed.arguments.containsKey("no"))
        assertNull(parsed.arguments["no"])
        assertEquals(false, parsed.arguments["enabled"])
    }

    @Test fun rejectsLenientJsonAndAmbiguousKeys() {
        listOf(
            "{'requestId':'SECRET','command':'snapshot','arguments':{}}",
            "{requestId:\"SECRET\",\"command\":\"snapshot\",\"arguments\":{}}",
            """{"requestId":"SECRET","requestId":"x","command":"snapshot","arguments":{}}""",
            """{"requestId":"SECRET","command":"snapshot","arguments":{"x":null,"x":1}}""",
            """{"requestId":"SECRET","command":"snapshot","arguments":{},}""",
            """{"requestId":"SECRET","command":"snapshot","arguments":{"x":01}}""",
            """{"requestId":"SECRET","command":"snapshot","arguments":{"x":NaN}}""",
            """{"requestId":"SECRET","command":"snapshot","arguments":{"x":1e999}}""",
            """{"requestId":"SECRET","command":"snapshot","arguments":{}} true""",
            """{"requestId":"SECRET","command":"snapshot","arguments":{},"apiKey":"SECRET"}""",
            """{"requestId":"SECRET","command":"snapshot","arguments":[]}""",
            """{"requestId":7,"command":"snapshot","arguments":{}}""",
            """{"requestId":"","command":"snapshot","arguments":{}}""",
            """{"requestId":"   ","command":"snapshot","arguments":{}}""",
            """{"requestId":"${"x".repeat(81)}","command":"snapshot","arguments":{}}""",
            """{"requestId":"SECRET\u0000","command":"snapshot","arguments":{}}""",
            """{"requestId":"SECRET\u007f","command":"snapshot","arguments":{}}""",
            """{"requestId":"SECRET","command":"${"x".repeat(81)}","arguments":{}}""",
            """{"requestId":"SECRET","command":"snapshot\n","arguments":{}}""",
            """{"requestId":"SECRET","command":"snapshot","arguments":{"x":"\uD800"}}""",
        ).forEach { rejected(it.toByteArray(Charsets.UTF_8)) }
    }

    @Test fun enforcesUtf8DepthAndDecodedByteLimit() {
        rejected(byteArrayOf(0xc3.toByte(), 0x28))
        rejected(request("""{"x":${"[".repeat(40)}0${"]".repeat(40)}}"""))
        rejected(ByteArray(DebugControlProtocol.MAX_REQUEST_BYTES + 1) { 32 })
        val normal = request()
        val exactLimit = normal + ByteArray(DebugControlProtocol.MAX_REQUEST_BYTES - normal.size) { 32 }
        assertEquals("snapshot", DebugControlProtocol.parse(exactLimit).command)
    }

    @Test fun nativeRuleParserRejectsDecimalBooleanAndUnknownFields() {
        val rule = """{"id":"r","title":"任务","kind":"task","packageName":"","startsAtMs":0,"endsAtMs":2,"enabled":false,"cooldownMinutes":10}"""
        val valid = DebugControlProtocol.parse(request("""{"rules":[$rule]}""", "saveRules"))
        assertEquals(1, SupervisionRules.parseRules(valid.arguments["rules"]).size)
        listOf(rule.replace("\"startsAtMs\":0", "\"startsAtMs\":0.0"),
            rule.replace("\"enabled\":false", "\"enabled\":0"),
            rule.replace("\"title\":\"任务\"", "\"title\":\"任务\",\"apiKey\":\"SECRET\"")
        ).forEach { bad ->
            val args = DebugControlProtocol.parse(request("""{"rules":[$bad]}""", "saveRules")).arguments
            try {
                SupervisionRules.parseRules(args["rules"])
                fail("invalid rules accepted")
            } catch (_: IllegalArgumentException) { }
        }
    }

    @Test fun nativeFeedbackAndDraftParsersKeepStrictOperations() {
        val operation = "11111111-1111-4111-8111-111111111111"
        val feedback = """{"operationId":"$operation","ruleId":"r","ruleVersion":"v","action":"resume"}"""
        assertEquals("resume", SupervisionStore.parseFeedbackRequest(
            DebugControlProtocol.parse(request(feedback, "feedback")).arguments).action)
        val badFeedback = feedback.dropLast(1) + ",\"minutes\":null}"
        try {
            SupervisionStore.parseFeedbackRequest(DebugControlProtocol.parse(request(badFeedback)).arguments)
            fail("explicit null minutes accepted")
        } catch (_: IllegalArgumentException) { }
        val added = """{"id":"22222222-2222-4222-8222-222222222222","title":"任务","kind":"task","packageName":"","startsAtMs":0,"endsAtMs":2,"enabled":false,"cooldownMinutes":10}"""
        val draft = """{"operationId":"$operation","baseRules":[],"rules":[$added]}"""
        assertEquals(1, SupervisionDraft.parseRequest(DebugControlProtocol.parse(request(draft)).arguments).rules.size)
        try {
            SupervisionDraft.parseRequest(DebugControlProtocol.parse(request(draft.replace("false", "true"))).arguments)
            fail("enabled draft accepted")
        } catch (_: IllegalArgumentException) { }
    }

    @Test fun endpointValidationRejectsSecretsUnknownFieldsAndInvalidTransport() {
        val valid = mapOf<String, Any?>("fullEndpointUrl" to "https://example.invalid/v1/chat/completions", "model" to "m")
        assertEquals("m", DebugControlAiConfig.validate(valid)["model"])
        val invalid = listOf(
            valid + ("apiKey" to "SECRET"), valid + ("model" to false), valid + ("model" to "  "),
            valid + ("fullEndpointUrl" to "http://example.invalid"),
            valid + ("fullEndpointUrl" to "https://user:SECRET@example.invalid"),
            valid + ("fullEndpointUrl" to "https://example.invalid/#SECRET"),
            valid + ("fullEndpointUrl" to "https:///missing-host"),
            valid + ("fullEndpointUrl" to "https://example.invalid/%"),
        )
        invalid.forEach {
            try {
                DebugControlAiConfig.validate(it)
                fail("invalid config accepted")
            } catch (e: DebugControlProtocol.Failure) {
                assertTrue(e.code in setOf("invalid_argument", "invalid_config"))
                assertFalse(e.message.orEmpty().contains("SECRET"))
            }
        }
    }
}
