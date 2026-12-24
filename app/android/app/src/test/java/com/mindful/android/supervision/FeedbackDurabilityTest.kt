package com.mindful.android.supervision

import android.content.SharedPreferences
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

/** applyFeedback durability: commit(false) may already publish memory; a same-id retry must recommit. */
class FeedbackDurabilityTest {
    private fun rule(id: String, enabled: Boolean = true) = SupervisionRules.Rule(
        id, "Task $id", "task", "", 0L, 86_400_000L, enabled, 10)

    private fun request(ruleId: String, version: String, action: String = "complete",
        minutes: Int? = null, opId: String = UUID.randomUUID().toString()) =
        SupervisionStore.FeedbackRequest(opId, ruleId, version, action, minutes)

    private fun newStore(prefs: CountingPreferences, rules: List<SupervisionRules.Rule>) =
        SupervisionStore(prefs).also { it.saveRules(rules); it.setEnabled(true) }

    private fun versionOf(store: SupervisionStore, ruleId: String) =
        store.ruleStates(1).first { it.ruleId == ruleId }.ruleVersion

    private fun observation() = SupervisionObservation(
        UUID.randomUUID().toString(), "s1", 5L, 5L, "serviceStarted", null, "service_started")

    @Test fun failedCommitWithMemoryPublicationMustRecommitOnSameOperation() {
        val prefs = CountingPreferences()
        val store = newStore(prefs, listOf(rule("r1")))
        val op = request("r1", versionOf(store, "r1"))
        prefs.memory.failCommits = true
        prefs.memory.applyBeforeFailure = true
        // First attempt: disk commit fails but memory already recorded the operation + feedback.
        assertThrows(SupervisionStore.StorageException::class.java) { store.applyFeedback(op, 10) }
        // Same id/params while still failing must recommit current values and throw again, not
        // return early on the in-memory success ledger.
        val before = prefs.commitCalls
        assertThrows(SupervisionStore.StorageException::class.java) { SupervisionStore(prefs).applyFeedback(op, 20) }
        assertEquals(before + 1, prefs.commitCalls)
        // Recover: same id retry succeeds exactly once, feedback recorded once.
        prefs.memory.failCommits = false
        SupervisionStore(prefs).applyFeedback(op, 30)
        assertEquals(1, store.feedback().size)
        assertEquals(op.operationId, store.feedback().single().operationId)
        // Same id again is now a durable no-op (no extra commit).
        val committed = prefs.commitCalls
        store.applyFeedback(op, 40)
        assertEquals(committed, prefs.commitCalls)
        assertEquals(1, store.feedback().size)
        // Same id different action still conflicts.
        assertThrows(SupervisionStore.FeedbackException::class.java) {
            store.applyFeedback(SupervisionStore.FeedbackRequest(
                op.operationId, "r1", versionOf(store, "r1"), "resume", null), 50)
        }
    }

    @Test fun failedCommitPreservesInterveningStateAndDoesNotMoveDeadline() {
        val prefs = CountingPreferences()
        val store = newStore(prefs, listOf(rule("r1"), rule("r2")))
        val op = request("r1", versionOf(store, "r1"), "snooze", 1) // deadline = 1000 + 1*60000 = 61000
        prefs.memory.failCommits = true
        prefs.memory.applyBeforeFailure = true
        assertThrows(SupervisionStore.StorageException::class.java) { store.applyFeedback(op, 1_000) }
        // Intervening writes between the failed commit and retry must survive the recommit:
        // an observation on r1 and an independent successful feedback on r2.
        prefs.memory.failCommits = false
        assertTrue(store.appendObservation(observation()))
        val observationsBefore = store.observations().size
        val r2Op = request("r2", versionOf(store, "r2"), "complete")
        store.applyFeedback(r2Op, 2_000) // a different operation succeeds in between
        assertEquals(2, store.feedback().size)
        // Retry the original op at a later time: recorded snooze deadline must not shift.
        store.applyFeedback(op, 9_000)
        val feedback = store.feedback().first { it.operationId == op.operationId }
        assertEquals(1_000L, feedback.atMs)
        assertEquals(61_000L, feedback.untilMs)
        assertEquals(61_000L, store.ruleStates(10).first { it.ruleId == "r1" }.suppressedUntilMs)
        // The intervening observation AND the other rule's feedback survive the recommit.
        assertEquals(observationsBefore, store.observations().size)
        assertTrue(store.feedback().any { it.operationId == r2Op.operationId })
        assertTrue(store.ruleStates(10).first { it.ruleId == "r2" }.completed)
        assertEquals(2, store.feedback().size)
    }

    @Test fun failedCommitThenRuleVersionChangeKeepsIdempotentRetryWithoutStaleWrite() {
        val prefs = CountingPreferences()
        val store = newStore(prefs, listOf(rule("r1")))
        val oldVersion = versionOf(store, "r1")
        val op = request("r1", oldVersion, "complete")
        prefs.memory.failCommits = true
        prefs.memory.applyBeforeFailure = true
        assertThrows(SupervisionStore.StorageException::class.java) { store.applyFeedback(op, 10) }
        // Rule is edited (new version) after the failed commit; a same-id retry stays idempotent
        // against the recorded operation and must not resurrect the stale rule version.
        prefs.memory.failCommits = false
        store.saveRules(listOf(rule("r1").copy(title = "Renamed")))
        val newVersion = versionOf(store, "r1")
        assertNotEquals(oldVersion, newVersion)
        store.applyFeedback(op, 20) // recorded op is still idempotent even though rule changed
        assertEquals(1, store.feedback().size)
        assertEquals(newVersion, versionOf(store, "r1")) // current version preserved
        assertEquals("Renamed", store.rules().single().title)
    }

    /** Delegating SharedPreferences that counts commits; chained setters must return THIS editor. */
    private class CountingPreferences(
        val memory: SupervisionStorePersistenceTest.MemoryPreferences =
            SupervisionStorePersistenceTest.MemoryPreferences()
    ) : SharedPreferences by memory {
        var commitCalls = 0
        override fun edit(): SharedPreferences.Editor {
            val editor = memory.edit()
            return object : SharedPreferences.Editor {
                override fun putString(key: String, value: String?): SharedPreferences.Editor {
                    editor.putString(key, value); return this
                }
                override fun putStringSet(key: String, values: MutableSet<String>?): SharedPreferences.Editor {
                    editor.putStringSet(key, values); return this
                }
                override fun putInt(key: String, value: Int): SharedPreferences.Editor {
                    editor.putInt(key, value); return this
                }
                override fun putLong(key: String, value: Long): SharedPreferences.Editor {
                    editor.putLong(key, value); return this
                }
                override fun putFloat(key: String, value: Float): SharedPreferences.Editor {
                    editor.putFloat(key, value); return this
                }
                override fun putBoolean(key: String, value: Boolean): SharedPreferences.Editor {
                    editor.putBoolean(key, value); return this
                }
                override fun remove(key: String): SharedPreferences.Editor {
                    editor.remove(key); return this
                }
                override fun clear(): SharedPreferences.Editor {
                    editor.clear(); return this
                }
                override fun commit(): Boolean {
                    commitCalls++
                    return editor.commit()
                }
                override fun apply() { commit() }
            }
        }
    }
}
