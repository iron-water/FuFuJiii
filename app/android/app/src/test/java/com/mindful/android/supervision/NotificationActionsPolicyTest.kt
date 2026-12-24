package com.mindful.android.supervision

import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class NotificationActionsPolicyTest {
    private val owner = "com.mindful.android"
    private fun uuid() = UUID.randomUUID().toString()

    @Test fun fixedActionsAreBoundAtPublicationAndNeverAcceptArbitraryMinutes() {
        val version = uuid()
        val publication = uuid()
        val task = N9NotificationPolicy.actions("task", "task", version, publication)
        assertEquals(listOf("complete", "snooze"), task.map { it.action })
        assertEquals(listOf(null, 10), task.map { it.minutes })
        assertEquals(listOf("已完成", "延后10分钟"), task.map { it.label })
        assertEquals(2, task.map { it.operationId }.toSet().size)
        task.forEach {
            val identity = N9NotificationPolicy.identity(owner, it)
            val decoded = N9NotificationPolicy.parse(owner, identity)!!
            assertEquals(it.request(), decoded.request())
            assertEquals(identity, N9NotificationPolicy.identity(owner, decoded))
        }
        val allow = N9NotificationPolicy.actions("app", "avoidApp", version, publication).single()
        assertEquals("allow", allow.action)
        assertEquals(5, allow.minutes)
        assertEquals("放行5分钟", allow.label)
        assertEquals(allow.operationId, allow.request().operationId)
    }

    @Test fun identityIncludesRuleVersionPublicationActionAndOperationEvenForHashCollisions() {
        assertEquals("Aa".hashCode(), "BB".hashCode())
        val original = N9NotificationPolicy.actions("Aa", "task", uuid(), uuid()).first()
        val variants = listOf(original, original.copy(ruleId = "BB"),
            original.copy(ruleVersion = uuid()), original.copy(publicationId = uuid()),
            original.copy(action = "snooze"), original.copy(operationId = uuid()))
        assertEquals(variants.size, variants.map { N9NotificationPolicy.identity(owner, it) }.toSet().size)
        assertNotEquals(N9NotificationPolicy.identity(owner, original),
            N9NotificationPolicy.identity("com.mindful.android.debug", original))
    }

    @Test fun opaqueRuleIdentitySurvivesUnicodeDelimitersAndDoesNotBecomeUriStructure() {
        val action = N9NotificationPolicy.actions("任务 / ? # % + :", "task", uuid(), uuid()).first()
        val identity = N9NotificationPolicy.identity(owner, action)
        assertFalse(identity.contains("?"))
        assertFalse(identity.contains("#"))
        assertEquals(action, N9NotificationPolicy.parse(owner, identity))
        assertEquals(action.ruleId, N9NotificationPolicy.parse(owner, identity)!!.request().ruleId)
    }

    @Test fun malformedExternalAndExtraArgumentUrisAreRejected() {
        val action = N9NotificationPolicy.actions("rule", "task", uuid(), uuid()).first()
        val raw = N9NotificationPolicy.identity(owner, action)
        listOf(null, "", "not-uri", raw + "?minutes=1440", raw + "#fragment", raw + "/extra",
            raw.replace("/feedback/", "/other/"), raw.replace("/complete/", "/resume/"),
            raw.replace("/rule/", "//"), raw.replace(action.operationId, "1-1-1-1-1"),
            raw.replace(action.ruleVersion, "unknown"), raw.replace(action.publicationId, "not-uuid"),
            raw.replace("$owner/", "attacker.example/"), raw.replace("$owner/", "user@$owner/"),
            raw.replace("$owner/", "$owner:123/"), raw.replace("fufujiii-notification", "https"),
            raw.replace("/rule/", "/%72ule/"), raw.replace("/rule/", "/${"x".repeat(81)}/"),
            "x".repeat(1025)).forEach { assertNull(it, N9NotificationPolicy.parse(owner, it)) }
    }

    @Test fun invalidPublicationConstructionAndReusedOperationIdsAreRejected() {
        val version = uuid()
        val publication = uuid()
        assertThrows(IllegalArgumentException::class.java) {
            N9NotificationPolicy.actions("", "task", version, publication)
        }
        assertThrows(IllegalArgumentException::class.java) {
            N9NotificationPolicy.actions("id", "other", version, publication)
        }
        assertThrows(IllegalArgumentException::class.java) {
            N9NotificationPolicy.actions("id", "task", "old-version", publication)
        }
        val operation = uuid()
        assertThrows(IllegalArgumentException::class.java) {
            N9NotificationPolicy.actions("id", "task", version, publication) { operation }
        }
    }

    @Test fun onlyApi31AndAboveCanUseBroadcastMutation() {
        for (api in 24..30) assertFalse(N9NotificationPolicy.mutatesDirectly(api))
        for (api in 31..36) assertTrue(N9NotificationPolicy.mutatesDirectly(api))
    }
}
