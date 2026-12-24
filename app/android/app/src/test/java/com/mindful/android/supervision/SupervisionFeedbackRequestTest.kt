package com.mindful.android.supervision

import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class SupervisionFeedbackRequestTest {
    private fun args(action: String, operationId: String = UUID.randomUUID().toString()) =
        mutableMapOf<String, Any>("operationId" to operationId, "ruleId" to "r1",
            "ruleVersion" to UUID.randomUUID().toString(), "action" to action)

    @Test fun acceptsAllActionsWithOnlyAllowedOptionalMinutes() {
        for (action in listOf("complete", "resume")) {
            assertNull(SupervisionStore.parseFeedbackRequest(args(action)).minutes)
        }
        for (action in listOf("snooze", "allow")) {
            val input = args(action).apply { put("minutes", 1) }
            assertEquals(1, SupervisionStore.parseFeedbackRequest(input).minutes)
            input["minutes"] = 1440
            assertEquals(1440, SupervisionStore.parseFeedbackRequest(input).minutes)
        }
    }

    @Test fun operationIdMustBeUuidAndRequiredIdentityMustBeNonempty() {
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionStore.parseFeedbackRequest(args("resume", "not-a-uuid"))
        }
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionStore.parseFeedbackRequest(args("resume").apply { put("ruleId", " ") })
        }
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionStore.parseFeedbackRequest(args("resume").apply { put("ruleVersion", "") })
        }
    }

    @Test fun actionAndMinuteShapeAreStrictlyValidated() {
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionStore.parseFeedbackRequest(args("unknown"))
        }
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionStore.parseFeedbackRequest(args("resume").apply { put("minutes", 1) })
        }
        for (action in listOf("complete", "resume")) {
            val withExplicitNull = args(action).toMutableMap<String, Any?>().apply { put("minutes", null) }
            assertThrows("$action must reject even an explicit null minutes key", IllegalArgumentException::class.java) {
                SupervisionStore.parseFeedbackRequest(withExplicitNull)
            }
        }
        for (minutes in listOf(0, 1441, 1.5, "10")) {
            assertThrows(IllegalArgumentException::class.java) {
                SupervisionStore.parseFeedbackRequest(args("snooze").apply { put("minutes", minutes) })
            }
        }
    }

    @Test fun unknownFieldsAndNonMapArgumentsAreRejected() {
        assertThrows(IllegalArgumentException::class.java) { SupervisionStore.parseFeedbackRequest(null) }
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionStore.parseFeedbackRequest(args("resume").apply { put("extra", true) })
        }
    }
}
