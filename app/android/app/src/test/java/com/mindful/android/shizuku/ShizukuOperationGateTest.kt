package com.mindful.android.shizuku

import org.junit.Assert.*
import org.junit.Test

class ShizukuOperationGateTest {
    @Test fun secondOperationIsBusyUntilFirstCompletes() {
        val gate = ShizukuOperationGate()
        val first = gate.begin(100, 20)
        try { gate.begin(101, 20); fail("busy") }
        catch (error: ShizukuPolicy.Failure) { assertEquals("busy", error.code) }
        assertEquals(ShizukuOperationGate.Completion.CURRENT, gate.complete(first, 110))
        assertTrue(gate.current(gate.begin(111, 20), 112))
    }

    @Test fun duplicateCallbackCannotCompleteTwice() {
        val gate = ShizukuOperationGate()
        val token = gate.begin(0, 100)
        assertEquals(ShizukuOperationGate.Completion.CURRENT, gate.complete(token, 1))
        assertEquals(ShizukuOperationGate.Completion.STALE, gate.complete(token, 2))
    }

    @Test fun exactDeadlineRejectsLateSuccessAndReleasesBusySlot() {
        val gate = ShizukuOperationGate()
        val token = gate.begin(100, 20)
        assertTrue(gate.current(token, 119))
        assertFalse(gate.current(token, 120))
        assertEquals(ShizukuOperationGate.Completion.EXPIRED, gate.complete(token, 120))
        assertTrue(gate.current(gate.begin(121, 20), 122))
    }

    @Test fun binderDeathAndReconnectInvalidateOldGeneration() {
        val gate = ShizukuOperationGate()
        val old = gate.begin(0, 1000)
        assertEquals(old, gate.invalidate())
        val fresh = gate.begin(1, 1000)
        assertFalse(gate.current(old, 2))
        assertEquals(ShizukuOperationGate.Completion.STALE, gate.complete(old, 3))
        assertTrue(gate.current(fresh, 3))
    }

    @Test fun oldPermissionDialogReplyCannotFinishNewRequest() {
        val gate = ShizukuOperationGate()
        val dialog = gate.begin(0, 5)
        assertEquals(ShizukuOperationGate.Completion.EXPIRED, gate.complete(dialog, 5))
        val next = gate.begin(6, 5)
        assertEquals(ShizukuOperationGate.Completion.STALE, gate.complete(dialog, 7))
        assertEquals(ShizukuOperationGate.Completion.CURRENT, gate.complete(next, 7))
    }

    @Test fun closeInvalidatesPendingAndForbidsNewOperations() {
        val gate = ShizukuOperationGate()
        val token = gate.begin(0, 10)
        assertEquals(token, gate.close())
        assertFalse(gate.current(token, 1))
        assertEquals(ShizukuOperationGate.Completion.STALE, gate.complete(token, 2))
        try { gate.begin(2, 10); fail("closed") }
        catch (error: ShizukuPolicy.Failure) { assertEquals("unavailable", error.code) }
    }
}
