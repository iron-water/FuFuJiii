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

/** Real JSON and atomic in-memory preferences; no claim about physical Android disk durability. */
class SupervisionDraftTest {
    private fun rule(id: String = UUID.randomUUID().toString(), title: String = "Task", enabled: Boolean = false) =
        SupervisionRules.Rule(id, title, "task", "", 0, 1_000_000, enabled, 10)

    private fun request(base: List<SupervisionRules.Rule> = emptyList(),
        added: List<SupervisionRules.Rule> = listOf(rule()), id: String = UUID.randomUUID().toString()) =
        SupervisionDraft.Request(id, base, added)

    private fun parse(value: Any?) = SupervisionDraft.parseRequest(value)
    private fun invalid(value: Any?) { assertThrows(IllegalArgumentException::class.java) { parse(value) } }
    private fun code(expected: String, action: () -> Unit) {
        assertEquals(expected, assertThrows(SupervisionStore.DraftException::class.java, action).code)
    }

    // Only Android's org.json API surface: object key order is irrelevant, array order is not.
    private fun jsonStructure(value: Any?): Any? = when (value) {
        is JSONObject -> value.keys().asSequence().associateWith { jsonStructure(value.get(it)) }
        is JSONArray -> (0 until value.length()).map { jsonStructure(value.get(it)) }
        else -> value
    }

    @Test fun acceptsCompleteNormalizedCodecArgumentsAndLegacyBaseIds() {
        val original = request(listOf(rule("legacy-id", enabled = true)))
        val map = SupervisionDraft.requestMap(original).toMutableMap()
        val added = SupervisionDraft.ruleMap(original.rules.single()).toMutableMap()
        added["title"] = "  Task  "
        added["startsAtMs"] = 0
        map["rules"] = listOf(added)
        assertEquals(original, parse(map))
    }

    @Test fun rejectsMissingUnknownAndWrongTopLevelArguments() {
        val valid = SupervisionDraft.requestMap(request())
        listOf(null, "json", emptyMap<String, Any>(), valid + ("extra" to true),
            valid + ("operationId" to 1), valid + ("operationId" to "1-1-1-1-1"),
            valid + ("operationId" to ""), valid + ("baseRules" to "[]"),
            valid + ("rules" to emptyList<Any>())).forEach(::invalid)
        valid.keys.forEach { invalid(valid - it) }
    }

    @Test fun rejectsIncompleteUnknownWrongTypesAndInvalidRuleValuesInEitherList() {
        val r = rule()
        val valid = SupervisionDraft.requestMap(request(added = listOf(r)))
        val raw = SupervisionDraft.ruleMap(r)
        val bad = raw.keys.map { raw - it } + listOf(raw + ("extra" to 1),
            raw + ("enabled" to "false"), raw + ("startsAtMs" to 0.0),
            raw + ("endsAtMs" to 0L), raw + ("startsAtMs" to -1L),
            raw + ("cooldownMinutes" to 1441), raw + ("cooldownMinutes" to null),
            raw + ("cooldownMinutes" to 1.0), raw + ("title" to " "),
            raw + ("title" to "a".repeat(121)), raw + ("kind" to "repeat"),
            raw + ("packageName" to "org.example"),
            raw + ("kind" to "avoidApp") + ("packageName" to "bad"))
        bad.forEach { invalid(valid + ("rules" to listOf(it))); invalid(valid + ("baseRules" to listOf(it))) }
        invalid(valid + ("rules" to listOf(raw + ("enabled" to true))))
        invalid(valid + ("rules" to listOf(raw + ("id" to "legacy"))))
        invalid(valid + ("rules" to listOf(raw + ("id" to "1-1-1-1-1"))))
        invalid(valid + ("baseRules" to listOf(raw + ("id" to ""))))
    }

    @Test fun rejectsDuplicatesAndBoundsButAcceptsTenDisabledRules() {
        val r = rule()
        invalid(SupervisionDraft.requestMap(request(added = listOf(r, r))))
        invalid(SupervisionDraft.requestMap(request(base = listOf(r, r))))
        invalid(SupervisionDraft.requestMap(request(added = (0..10).map { rule() })))
        invalid(SupervisionDraft.requestMap(request(base = (0..50).map { rule() })))
        assertEquals(10, parse(SupervisionDraft.requestMap(request(added = (0..9).map { rule() }))).rules.size)
    }

    @Test fun writesRulesStatesAndIndependentLogOncePreservingEveryExistingState() {
        val prefs = DraftPreferences()
        val store = SupervisionStore(prefs)
        val existing = listOf(rule("completed", enabled = true), rule("paused", enabled = true),
            rule("app", enabled = true).copy(kind = "avoidApp", packageName = "org.example.app"))
        store.saveRules(existing)
        store.setEnabled(true)
        val states = store.ruleStates(1).associateBy { it.ruleId }
        store.recordAlert(existing.last(), SupervisionStore.newEvent(existing.last(), 10, "org.example.app"))
        store.markTaskSent(existing.first())
        fun feedback(id: String, action: String, minutes: Int? = null) = SupervisionStore.FeedbackRequest(
            UUID.randomUUID().toString(), id, states.getValue(id).ruleVersion, action, minutes)
        store.applyFeedback(feedback("completed", "complete"), 20)
        store.applyFeedback(feedback("paused", "snooze", 10), 30)
        prefs.memory.seed("observations", "[]")
        val before = prefs.all
        val beforeStates = JSONObject(before["state"] as String).getJSONObject("rules")
        val calls = prefs.commitCalls
        val op = request(existing, listOf(rule(), rule().copy(kind = "avoidApp", packageName = "org.example.app")))
        store.commitDraft(op)
        assertEquals(calls + 1, prefs.commitCalls)
        assertEquals(setOf("rules", "state", "draftOperations"), prefs.lastKeys)
        assertEquals(existing + op.rules, store.rules())
        val afterStates = JSONObject(prefs.getString("state", "{}")).getJSONObject("rules")
        existing.forEach { assertEquals(beforeStates.getJSONObject(it.id).toString(), afterStates.getJSONObject(it.id).toString()) }
        listOf("enabled", "feedback", "feedbackOperations", "events", "observations").forEach {
            assertEquals(before[it], prefs.all[it])
        }
        op.rules.forEach { added ->
            val s = afterStates.getJSONObject(added.id)
            assertNotNull(UUID.fromString(s.getString("ruleVersion")))
            assertFalse(s.getBoolean("completed")); assertFalse(s.getBoolean("taskSent"))
        }
        assertTrue(store.enabled())
    }

    @Test fun legacyVersionMigrationIsInsideTheSameDraftTransaction() {
        val prefs = DraftPreferences()
        val legacy = rule("legacy", enabled = true)
        prefs.memory.seed("rules", JSONArray().put(JSONObject(SupervisionDraft.ruleMap(legacy))).toString())
        prefs.memory.seed("state", JSONObject().put("rules", JSONObject().put(legacy.id,
            JSONObject().put("fingerprint", legacy.fingerprint()).put("taskSent", true).put("lastAlert", 7L))).toString())
        SupervisionStore(prefs).commitDraft(request(listOf(legacy)))
        assertEquals(1, prefs.commitCalls)
        val store = SupervisionStore(prefs)
        assertTrue(store.taskWasSent(legacy)); assertEquals(7L, store.lastAlert(legacy))
        assertNotNull(UUID.fromString(store.ruleStates(1).first().ruleVersion))
        assertEquals(1, prefs.commitCalls)
    }

    @Test fun casRejectsEveryChangedFieldDeletionAdditionAndOrderWithoutWriting() {
        val a = rule(enabled = true)
        val b = rule()
        val bases = listOf(listOf(a.copy(id = UUID.randomUUID().toString()), b),
            listOf(a.copy(title = "Other"), b), listOf(a.copy(kind = "avoidApp", packageName = "org.example.app"), b),
            listOf(a.copy(startsAtMs = 1), b), listOf(a.copy(endsAtMs = 2_000_000), b),
            listOf(a.copy(enabled = false), b), listOf(a.copy(cooldownMinutes = 11), b),
            listOf(a), listOf(a, b, rule()), listOf(b, a))
        bases.forEach { base ->
            val prefs = DraftPreferences()
            val store = SupervisionStore(prefs)
            store.saveRules(listOf(a, b))
            val before = prefs.all; val calls = prefs.commitCalls
            code("stale_draft") { store.commitDraft(request(base)) }
            assertEquals(before, prefs.all); assertEquals(calls, prefs.commitCalls)
        }
        val app = a.copy(kind = "avoidApp", packageName = "org.example.one")
        val prefs = DraftPreferences(); val store = SupervisionStore(prefs)
        store.saveRules(listOf(app))
        code("stale_draft") { store.commitDraft(request(listOf(app.copy(packageName = "org.example.two")))) }
    }

    @Test fun successRetryBeforeCasReturnsCurrentStateEvenAfterRuleChangeAndDeletion() {
        val prefs = DraftPreferences(); val store = SupervisionStore(prefs)
        val op = request()
        store.commitDraft(op)
        val originalVersion = store.ruleStates(1).single().ruleVersion
        SupervisionStore(prefs).commitDraft(op)
        assertEquals(1, prefs.commitCalls)
        assertEquals(originalVersion, store.ruleStates(1).single().ruleVersion)
        store.saveRules(listOf(rule("new-current", enabled = true)))
        val before = prefs.all; val calls = prefs.commitCalls
        SupervisionStore(prefs).commitDraft(op)
        assertEquals(before, prefs.all); assertEquals(calls, prefs.commitCalls)
        assertEquals("new-current", store.rules().single().id)
    }

    @Test fun sameOperationDifferentFullParametersConflictsBeforeCas() {
        val prefs = DraftPreferences(); val store = SupervisionStore(prefs)
        val op = request(added = listOf(rule(), rule()))
        store.commitDraft(op)
        listOf(op.copy(baseRules = listOf(rule())),
            op.copy(rules = op.rules.reversed()),
            op.copy(rules = listOf(op.rules.first().copy(title = "Changed"), op.rules.last()))).forEach {
            code("operation_conflict") { store.commitDraft(it) }
        }
        assertEquals(1, prefs.commitCalls)
    }

    @Test fun rejectsExistingIdCollisionAndTotalOverFiftyWithoutChangingState() {
        val prefs = DraftPreferences(); val store = SupervisionStore(prefs)
        val existing = (0..48).map { rule() }
        store.saveRules(existing)
        val before = prefs.all
        assertThrows(IllegalArgumentException::class.java) { store.commitDraft(request(existing, listOf(existing.first()))) }
        assertThrows(IllegalArgumentException::class.java) { store.commitDraft(request(existing, listOf(rule(), rule()))) }
        assertEquals(before, prefs.all)
        store.commitDraft(request(existing))
        assertEquals(50, store.rules().size)
    }

    @Test fun logRetainsLatestHundredCompleteRequestsSeparatelyFromFeedback() {
        val prefs = DraftPreferences(); val store = SupervisionStore(prefs)
        val operations = (0..104).map { request() }
        operations.forEach { op -> store.saveRules(emptyList()); store.commitDraft(op) }
        val log = JSONArray(prefs.getString("draftOperations", "[]"))
        assertEquals(100, log.length())
        assertEquals(operations.last().operationId, log.getJSONObject(0).getString("operationId"))
        assertEquals(operations[5].operationId, log.getJSONObject(99).getString("operationId"))
        val serializedExpected = JSONObject(JSONObject(SupervisionDraft.requestMap(operations.last())).toString())
        assertEquals(jsonStructure(serializedExpected), jsonStructure(log.getJSONObject(0)))
        assertFalse(prefs.contains("feedbackOperations")); assertTrue(store.feedback().isEmpty())
        store.commitDraft(operations[5]) // retained success ignores a different current baseline
        code("stale_draft") { store.commitDraft(operations[0]) } // evicted operation has no guarantee
    }

    @Test fun failedCommitWithoutMemoryPublicationThrowsAndCanRetryExactlyOnce() {
        val prefs = DraftPreferences(); val store = SupervisionStore(prefs)
        val op = request()
        prefs.memory.failCommits = true
        assertThrows(SupervisionStore.StorageException::class.java) { store.commitDraft(op) }
        assertFalse(prefs.contains("draftOperations")); assertFalse(prefs.contains("rules"))
        prefs.memory.failCommits = false
        SupervisionStore(prefs).commitDraft(op)
        assertEquals(op.rules, store.rules()); assertEquals(1, JSONArray(prefs.getString("draftOperations", "[]")).length())
    }

    @Test fun memoryPublicationOnFailedCommitMustRecommitAndPreserveInterveningWrites() {
        val prefs = DraftPreferences(); val store = SupervisionStore(prefs)
        val old = rule("old", enabled = true)
        store.saveRules(listOf(old))
        val oldVersion = store.ruleStates(1).single().ruleVersion
        val op = request(listOf(old))
        prefs.memory.failCommits = true; prefs.memory.applyBeforeFailure = true
        assertThrows(SupervisionStore.StorageException::class.java) { store.commitDraft(op) }
        code("operation_conflict") { store.commitDraft(op.copy(rules = listOf(rule()))) }
        val count = prefs.commitCalls
        assertThrows(SupervisionStore.StorageException::class.java) { SupervisionStore(prefs).commitDraft(op) }
        assertEquals(count + 1, prefs.commitCalls) // memory log cannot short-circuit a second failure
        prefs.memory.failCommits = false
        store.applyFeedback(SupervisionStore.FeedbackRequest(UUID.randomUUID().toString(), old.id,
            oldVersion, "complete", null), 10)
        store.setEnabled(true)
        val before = prefs.all
        SupervisionStore(prefs).commitDraft(op)
        assertEquals(before, prefs.all)
        assertTrue(store.ruleStates(11).first().completed)
        assertEquals(listOf(old) + op.rules, store.rules())
        val committed = prefs.commitCalls
        store.commitDraft(op)
        assertEquals(committed, prefs.commitCalls)
    }

    @Test fun thrownCommitAfterMemoryPublicationAlsoCannotBecomeFalseSuccess() {
        val prefs = DraftPreferences(); val store = SupervisionStore(prefs)
        val op = request()
        prefs.throwAfterCommit = true
        assertThrows(SupervisionStore.StorageException::class.java) { store.commitDraft(op) }
        assertThrows(SupervisionStore.StorageException::class.java) { store.commitDraft(op) }
        prefs.throwAfterCommit = false
        store.commitDraft(op)
        assertEquals(3, prefs.commitCalls); assertEquals(op.rules, store.rules())
    }

    @Test fun corruptPersistedRulesOrDraftLogFailClosedWithoutOverwriting() {
        listOf("rules", "state", "draftOperations").forEach { key ->
            val prefs = DraftPreferences(); prefs.memory.seed(key, "broken json")
            val before = prefs.all
            assertThrows(SupervisionStore.StorageException::class.java) { SupervisionStore(prefs).commitDraft(request()) }
            assertEquals(before, prefs.all); assertEquals(0, prefs.commitCalls)
        }
    }

    @Test fun concurrentDifferentOperationsOnOneBaselineHaveExactlyOneWinner() {
        val prefs = DraftPreferences(); val start = CountDownLatch(1)
        val pool = Executors.newFixedThreadPool(2)
        try {
            val writes = (0..1).map { pool.submit<String> {
                start.await()
                try { SupervisionStore(prefs).commitDraft(request()); "success" }
                catch (e: SupervisionStore.DraftException) { e.code }
            } }
            start.countDown()
            assertEquals(listOf("stale_draft", "success"), writes.map { it.get(10, TimeUnit.SECONDS) }.sorted())
            assertEquals(1, SupervisionStore(prefs).rules().size); assertEquals(1, prefs.commitCalls)
        } finally { pool.shutdownNow() }
    }

    @Test fun concurrentSameRequestHasOneTransactionAndNoDuplicate() {
        val prefs = DraftPreferences(); val op = request(); val start = CountDownLatch(1)
        val pool = Executors.newFixedThreadPool(4)
        try {
            val writes = (0..15).map { pool.submit {
                start.await(); SupervisionStore(prefs).commitDraft(op)
            } }
            start.countDown(); writes.forEach { it.get(10, TimeUnit.SECONDS) }
            assertEquals(op.rules, SupervisionStore(prefs).rules()); assertEquals(1, prefs.commitCalls)
        } finally { pool.shutdownNow() }
    }

    private class DraftPreferences(
        val memory: SupervisionStorePersistenceTest.MemoryPreferences = SupervisionStorePersistenceTest.MemoryPreferences()
    ) : SharedPreferences by memory {
        var commitCalls = 0
        var lastKeys: Set<String> = emptySet()
        var throwAfterCommit = false
        override fun edit(): SharedPreferences.Editor {
            val editor = memory.edit()
            val keys = mutableSetOf<String>()
            return object : SharedPreferences.Editor by editor {
                override fun putString(key: String, value: String?): SharedPreferences.Editor {
                    keys.add(key); editor.putString(key, value); return this
                }
                override fun putBoolean(key: String, value: Boolean): SharedPreferences.Editor {
                    keys.add(key); editor.putBoolean(key, value); return this
                }
                override fun commit(): Boolean {
                    commitCalls++; lastKeys = keys.toSet()
                    val result = editor.commit()
                    if (throwAfterCommit) throw IllegalStateException("simulated commit exception")
                    return result
                }
            }
        }
    }
}
