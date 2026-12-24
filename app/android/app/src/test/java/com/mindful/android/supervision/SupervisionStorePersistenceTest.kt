package com.mindful.android.supervision

import android.content.SharedPreferences
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

/** Store-path tests use real org.json with an in-memory SharedPreferences implementation. */
class SupervisionStorePersistenceTest {
    private fun task(id: String = "task", title: String = "Task", end: Long = 1_000_000) =
        SupervisionRules.Rule(id, title, "task", "", 0, end, true, 10)

    private fun app(id: String = "app", end: Long = 1_000_000) =
        SupervisionRules.Rule(id, "App", "avoidApp", "org.example.app", 0, end, true, 10)

    private fun request(state: SupervisionStore.RuleState, action: String, minutes: Int? = null,
        operationId: String = UUID.randomUUID().toString()) = SupervisionStore.FeedbackRequest(
        operationId, state.ruleId, state.ruleVersion, action, minutes
    )

    @Test fun legacyVersionMigrationPreservesExistingTaskStateAndUnchangedSaveKeepsVersion() {
        val prefs = MemoryPreferences()
        val rule = task()
        prefs.seed("rules", JSONArray().put(rule.toJson()).toString())
        prefs.seed("state", JSONObject().put("rules", JSONObject().put(rule.id,
            JSONObject().put("fingerprint", rule.fingerprint()).put("lastAlert", 123L).put("taskSent", true)
        )).toString())
        val store = SupervisionStore(prefs)

        val migrated = store.ruleStates(200).single()
        assertTrue(UUID.fromString(migrated.ruleVersion).toString() == migrated.ruleVersion)
        assertTrue(store.taskWasSent(rule))
        assertEquals(123L, store.lastAlert(rule))
        store.saveRules(listOf(rule))
        assertEquals(migrated.ruleVersion, store.ruleStates(201).single().ruleVersion)
    }

    @Test fun changedRuleChangingBackAndDeleteRecreateAlwaysMintNewVersions() {
        val prefs = MemoryPreferences()
        val store = SupervisionStore(prefs)
        val original = task()
        store.saveRules(listOf(original))
        val first = store.ruleStates(1).single().ruleVersion

        val changed = original.copy(title = "Changed")
        store.saveRules(listOf(changed))
        val second = store.ruleStates(2).single().ruleVersion
        assertNotEquals(first, second)
        store.saveRules(listOf(original))
        val third = store.ruleStates(3).single().ruleVersion
        assertNotEquals(first, third)
        assertNotEquals(second, third)

        store.saveRules(emptyList())
        store.saveRules(listOf(original))
        val recreated = store.ruleStates(4).single().ruleVersion
        assertNotEquals(third, recreated)
    }

    @Test fun sameOperationRetryOnNewStoreReturnsWithoutApplyingAgain() {
        val prefs = MemoryPreferences()
        val firstStore = SupervisionStore(prefs)
        val rule = task()
        firstStore.saveRules(listOf(rule))
        val state = firstStore.ruleStates(100).single()
        val op = request(state, "snooze", minutes = 5)
        firstStore.applyFeedback(op, 100)
        val originalUntil = firstStore.ruleStates(101).single().suppressedUntilMs
        assertEquals(300_100L, originalUntil)

        // A fresh store instance over the same prefs represents a process-level caller retry.
        val reloadedStore = SupervisionStore(prefs)
        reloadedStore.applyFeedback(op, 10_000)
        assertEquals(originalUntil, reloadedStore.ruleStates(10_001).single().suppressedUntilMs)
        assertEquals(1, reloadedStore.feedback().size)
    }

    @Test fun sameOperationDifferentArgumentsConflictsAndOldRuleVersionIsRejected() {
        val prefs = MemoryPreferences()
        val store = SupervisionStore(prefs)
        val rule = task()
        store.saveRules(listOf(rule))
        val oldState = store.ruleStates(1).single()
        val operationId = UUID.randomUUID().toString()
        val original = request(oldState, "snooze", 5, operationId)
        store.applyFeedback(original, 10)
        assertEquals("operation_conflict", assertThrows(SupervisionStore.FeedbackException::class.java) {
            store.applyFeedback(original.copy(minutes = 6), 11)
        }.code)

        store.saveRules(listOf(rule.copy(title = "Changed")))
        assertEquals("stale_rule", assertThrows(SupervisionStore.FeedbackException::class.java) {
            store.applyFeedback(request(oldState, "resume"), 12)
        }.code)
    }

    @Test fun feedbackAndOperationHistoryRetainOnlyLatestHundred() {
        val prefs = MemoryPreferences()
        val store = SupervisionStore(prefs)
        store.saveRules(listOf(task()))
        val state = store.ruleStates(1).single()
        val operations = (0 until 105).map { request(state, "resume") }
        operations.forEachIndexed { index, op -> store.applyFeedback(op, 100L + index) }

        assertEquals(100, store.feedback().size)
        assertEquals(operations.last().operationId, store.feedback().first().operationId)
        assertEquals(operations[5].operationId, store.feedback().last().operationId)
        val persistedOperations = JSONArray(prefs.getString("feedbackOperations", "[]"))
        assertEquals(100, persistedOperations.length())
        assertEquals(operations.last().operationId, persistedOperations.getJSONObject(0).getString("operationId"))
    }

    @Test fun twoStoreInstancesShareLockAndConcurrentUpdatesAreNotLost() {
        val prefs = MemoryPreferences()
        val firstStore = SupervisionStore(prefs)
        val secondStore = SupervisionStore(prefs)
        val ruleSet = (0 until 4).map { task("task$it") }
        firstStore.saveRules(ruleSet)
        val states = firstStore.ruleStates(1).associateBy { it.ruleId }
        val start = CountDownLatch(1)
        val pool = Executors.newFixedThreadPool(8)
        try {
            val writes = (0 until 64).map { index -> pool.submit {
                start.await()
                val store = if (index % 2 == 0) firstStore else secondStore
                val state = states.getValue("task${index % 4}")
                store.applyFeedback(request(state, "resume"), index.toLong() + 10)
            } }
            start.countDown()
            writes.forEach { it.get(10, TimeUnit.SECONDS) }
        } finally {
            pool.shutdownNow()
        }
        assertEquals(64, firstStore.feedback().size)
        assertEquals(64, JSONArray(prefs.getString("feedbackOperations", "[]")).length())
    }

    @Test fun failedCommitThrowsStorageErrorAndDoesNotReportSuccessfulFeedback() {
        val prefs = MemoryPreferences()
        val store = SupervisionStore(prefs)
        val rule = task()
        store.saveRules(listOf(rule))
        val state = store.ruleStates(1).single()
        val originalState = JSONObject(prefs.getString("state", "{}"))
        prefs.failCommits = true

        val error = assertThrows(SupervisionStore.StorageException::class.java) {
            store.applyFeedback(request(state, "snooze", 1), 100)
        }
        assertEquals("storage_error", error.message)
        assertTrue(store.feedback().isEmpty())
        assertEquals(originalState.toString(), JSONObject(prefs.getString("state", "{}")).toString())
        assertEquals(0, JSONArray(prefs.getString("feedbackOperations", "[]")).length())
    }

    @Test fun feedbackIsPersistedAsJsonAndSurvivesStoreRecreation() {
        val prefs = MemoryPreferences()
        val store = SupervisionStore(prefs)
        store.saveRules(listOf(app()))
        val state = store.ruleStates(1).single()
        val operation = request(state, "allow", 7)
        store.applyFeedback(operation, 5_000)

        val persistedFeedback = JSONArray(prefs.getString("feedback", "[]"))
        val entry = persistedFeedback.getJSONObject(0)
        assertEquals(operation.operationId, entry.getString("operationId"))
        assertEquals(state.ruleVersion, entry.getString("ruleVersion"))
        assertEquals(425_000L, entry.getLong("untilMs"))

        val recreatedStore = SupervisionStore(prefs)
        assertEquals(entry.getString("operationId"), recreatedStore.feedback().single().operationId)
        assertEquals(425_000L, recreatedStore.ruleStates(6_000).single().suppressedUntilMs)
    }

    private fun SupervisionRules.Rule.toJson() = JSONObject().put("id", id).put("title", title)
        .put("kind", kind).put("packageName", packageName).put("startsAtMs", startsAtMs)
        .put("endsAtMs", endsAtMs).put("enabled", enabled).put("cooldownMinutes", cooldownMinutes)

    /** Thread-safe test double; commit atomically applies one editor, but is not disk/process durability. */
    internal class MemoryPreferences : SharedPreferences {
        private val values = mutableMapOf<String, Any?>()
        @Volatile var failCommits = false
        @Volatile var applyBeforeFailure = false

        fun seed(key: String, value: Any) = synchronized(this) { values[key] = value }

        @Synchronized override fun getAll(): MutableMap<String, *> = values.toMutableMap()
        @Synchronized override fun getString(key: String, defValue: String?): String? = values[key] as? String ?: defValue
        @Suppress("UNCHECKED_CAST")
        @Synchronized override fun getStringSet(key: String, defValues: MutableSet<String>?): MutableSet<String>? =
            (values[key] as? Set<String>)?.toMutableSet() ?: defValues
        @Synchronized override fun getInt(key: String, defValue: Int): Int = values[key] as? Int ?: defValue
        @Synchronized override fun getLong(key: String, defValue: Long): Long = values[key] as? Long ?: defValue
        @Synchronized override fun getFloat(key: String, defValue: Float): Float = values[key] as? Float ?: defValue
        @Synchronized override fun getBoolean(key: String, defValue: Boolean): Boolean = values[key] as? Boolean ?: defValue
        @Synchronized override fun contains(key: String): Boolean = values.containsKey(key)
        override fun edit(): SharedPreferences.Editor = Editor()
        override fun registerOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener?) = Unit
        override fun unregisterOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener?) = Unit

        private inner class Editor : SharedPreferences.Editor {
            private val updates = mutableMapOf<String, Any?>()
            private val removals = mutableSetOf<String>()
            private var clearValues = false

            override fun putString(key: String, value: String?) = apply { updates[key] = value; removals.remove(key) }
            override fun putStringSet(key: String, values: MutableSet<String>?) = apply { updates[key] = values?.toSet(); removals.remove(key) }
            override fun putInt(key: String, value: Int) = apply { updates[key] = value; removals.remove(key) }
            override fun putLong(key: String, value: Long) = apply { updates[key] = value; removals.remove(key) }
            override fun putFloat(key: String, value: Float) = apply { updates[key] = value; removals.remove(key) }
            override fun putBoolean(key: String, value: Boolean) = apply { updates[key] = value; removals.remove(key) }
            override fun remove(key: String) = apply { updates.remove(key); removals.add(key) }
            override fun clear() = apply { clearValues = true }

            override fun commit(): Boolean = synchronized(this@MemoryPreferences) {
                if (failCommits && !applyBeforeFailure) return@synchronized false
                if (clearValues) values.clear()
                removals.forEach(values::remove)
                updates.forEach { (key, value) -> values[key] = value }
                !failCommits
            }

            override fun apply() { commit() }
        }
    }
}
