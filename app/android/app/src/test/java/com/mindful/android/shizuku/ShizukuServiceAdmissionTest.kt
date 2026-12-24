package com.mindful.android.shizuku

import org.junit.Assert.*
import org.junit.Test

class ShizukuServiceAdmissionTest {
    private val id = "6c28f144-4f72-4fa3-a9c9-70d3b50ac439"
    private val next = "6c28f144-4f72-4fa3-a9c9-70d3b50ac438"

    @Test fun cancellationBeforeQueuedGrantBlocksLateExecution() {
        val gate = ShizukuServiceAdmission()
        gate.cancel(id)
        assertFalse(gate.admit(id, 100, 200))
        assertFalse(gate.admit(next, 100, 200))
    }

    @Test fun eachBindingAcceptsOnlyOneOperationEvenAfterCommandCompletion() {
        val gate = ShizukuServiceAdmission()
        assertTrue(gate.admit(id, 100, 200))
        assertFalse(gate.admit(id, 101, 200))
        assertFalse(gate.admit(next, 101, 200))
    }

    @Test fun alreadyExpiredOrUnboundedDeadlineNeverExecutes() {
        val gate = ShizukuServiceAdmission()
        assertFalse(gate.admit(id, 100, 100))
        assertFalse(gate.admit(id, 100, 99))
        assertFalse(gate.admit(id, 100, 100 + ShizukuPolicy.GRANT_TIMEOUT_MS + 1))
        assertTrue(gate.admit(id, 100, 100 + ShizukuPolicy.GRANT_TIMEOUT_MS))
    }

    @Test fun invalidOperationIdentifiersAreNotCommandRequests() {
        val gate = ShizukuServiceAdmission()
        listOf(null, "", "abc", "$id;id", id.uppercase()).forEach { bad ->
            assertFalse(gate.admit(bad, 100, 200))
        }
        assertTrue(gate.admit(id, 100, 200))
    }

    @Test fun cancelledRunnerCannotLaunchEvenAValidCommand() {
        // run/start are intentionally not called: this task writes tests without executing processes.
        val cancellation = ShizukuCommandRunner.Cancellation()
        cancellation.cancel()
        assertTrue(cancellation.cancelled())
        assertNull(cancellation.start(listOf("must-never-start")))
    }
}
