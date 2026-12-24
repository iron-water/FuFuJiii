package com.mindful.android.supervision

import org.junit.Assert.*
import org.junit.Test

class SupervisionFeedbackTest {
    private val task = SupervisionRules.Rule("t", "task", "task", "", 0, 20_000, true, 10)
    private val app = SupervisionRules.Rule("a", "app", "avoidApp", "org.example.app", 0, 20_000, true, 10)

    @Test fun completeAndResumeTaskAreMutuallyExclusiveAndRearmReminder() {
        val completed = SupervisionFeedback.transition(task, "complete", null, 100, SupervisionFeedback.State())
        assertTrue(completed.completed)
        assertNull(completed.suppressedUntilMs)
        assertTrue(completed.taskSent)
        assertTrue(SupervisionFeedback.isSuppressed(completed, 100))

        val resumed = SupervisionFeedback.transition(task, "resume", null, 200, completed)
        assertFalse(resumed.completed)
        assertNull(resumed.suppressedUntilMs)
        assertFalse(resumed.taskSent)
        assertFalse(SupervisionFeedback.isSuppressed(resumed, 200))
    }

    @Test fun snoozeClearsTaskSentAndExpiresAtRuleEnd() {
        val snoozed = SupervisionFeedback.transition(task, "snooze", 1, 1_000,
            SupervisionFeedback.State(taskSent = true))
        assertEquals(20_000L, snoozed.suppressedUntilMs)
        assertFalse(snoozed.completed)
        assertFalse(snoozed.taskSent)
        assertTrue(SupervisionFeedback.isSuppressed(snoozed, 19_999))
        assertFalse(SupervisionFeedback.isSuppressed(snoozed, 20_000))
        assertNull(SupervisionFeedback.clearExpired(snoozed, 20_000).suppressedUntilMs)
    }

    @Test fun allowSuppressesOnlyForBoundedWindowAndResumeClearsIt() {
        val allowed = SupervisionFeedback.transition(app, "allow", 1, 1_000, SupervisionFeedback.State())
        assertEquals(20_000L, allowed.suppressedUntilMs)
        assertTrue(SupervisionFeedback.isSuppressed(allowed, 19_999))
        assertFalse(SupervisionFeedback.isSuppressed(allowed, 20_000))
        assertNull(SupervisionFeedback.transition(app, "resume", null, 20_000, allowed).suppressedUntilMs)
    }

    @Test fun wrongRuleKindsAndInvalidMinutesAreRejected() {
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionFeedback.transition(task, "allow", 1, 100, SupervisionFeedback.State())
        }
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionFeedback.transition(app, "complete", null, 100, SupervisionFeedback.State())
        }
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionFeedback.transition(task, "snooze", 0, 100, SupervisionFeedback.State())
        }
    }
}
