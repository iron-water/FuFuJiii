package com.mindful.android.momentum

import android.content.SharedPreferences
import org.json.JSONArray
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.UUID

class MomentumStoreTest {
    private val commitmentId = "00000000-0000-4000-8000-000000000001"
    private val operationId = "00000000-0000-4000-8000-000000000010"
    private val pendingId = "00000000-0000-4000-8000-000000000020"
    private val verdictId = "00000000-0000-4000-8000-000000000030"
    private val precedentId = "00000000-0000-4000-8000-000000000040"

    private fun createRequest(id: String = operationId, title: String = "Read") =
        MomentumRequests.create(
            mapOf(
                "operationId" to id,
                "title" to title,
                "ruleText" to "Read for twenty minutes",
                "verification" to "observable",
                "linkedRuleIds" to listOf(commitmentId),
            ),
        )

    private fun raiseRequest(id: String = operationId, target: String = commitmentId) =
        MomentumRequests.raise(
            mapOf(
                "operationId" to id,
                "commitmentId" to target,
                "source" to "observation",
                "evidenceIds" to listOf("usage-1"),
            ),
        )

    private fun decideRequest(
        operation: String,
        outcome: String,
        precedent: String? = null,
        description: String? = null,
    ) = MomentumRequests.decide(
        mapOf(
            "operationId" to operation,
            "verdictId" to verdictId,
            "pendingVerdictId" to pendingId,
            "outcome" to outcome,
            "precedentId" to precedent,
            "precedentDescription" to description,
        ),
    )

    @Test
    fun requestsRejectUnknownFieldsAndInvalidStrictValues() {
        val valid = mapOf(
            "operationId" to operationId,
            "title" to "Title",
            "ruleText" to "Rule",
            "verification" to "observable",
            "linkedRuleIds" to listOf(commitmentId),
        )
        assertThrows<IllegalArgumentException> {
            MomentumRequests.create(valid + ("extra" to true))
        }
        assertThrows<IllegalArgumentException> {
            MomentumRequests.create(valid + ("title" to " "))
        }
        assertThrows<IllegalArgumentException> {
            MomentumRequests.create(valid + ("linkedRuleIds" to listOf("bad-id")))
        }
        assertThrows<IllegalArgumentException> {
            MomentumRequests.create(valid + ("verification" to "automatic"))
        }
    }

    @Test
    fun pendingVerdictBlocksNewCommitmentsAndDuplicatePending() {
        val store = MomentumStore(MemoryPreferences()) { 100L }
        val created = store.createCommitment(createRequest())
        val id = created.commitments.single().id
        store.raisePendingVerdict(
            raiseRequest("00000000-0000-4000-8000-000000000009", target = id),
        )

        assertEquals(
            "pending_verdict",
            assertThrows<MomentumStore.MomentumException> {
                store.createCommitment(createRequest("00000000-0000-4000-8000-000000000011"))
            }.code,
        )
        assertEquals(
            "pending_verdict",
            assertThrows<MomentumStore.MomentumException> {
                store.raisePendingVerdict(
                    raiseRequest("00000000-0000-4000-8000-000000000012", id),
                )
            }.code,
        )
    }

    @Test
    fun violationArchivesCommitmentAndPrecedentKeepsItActive() {
        val violationStore = MomentumStore(MemoryPreferences()) { 200L }
        val created = violationStore.createCommitment(createRequest())
        val id = created.commitments.single().id
        val raised = violationStore.raisePendingVerdict(
            raiseRequest("00000000-0000-4000-8000-000000000009", target = id),
        )
        val violation = violationStore.decideVerdict(
            decideRequest(
                "00000000-0000-4000-8000-000000000013",
                "violation",
            ).copy(pendingVerdictId = raised.pendingVerdicts.single().id),
        )
        assertEquals("archived", violation.commitments.single().status)
        assertEquals("violation", violation.pendingVerdicts.single().status)
        assertTrue(violation.precedents.isEmpty())

        val precedentStore = MomentumStore(MemoryPreferences()) { 300L }
        val precedentCreated = precedentStore.createCommitment(createRequest())
        val precedentCommitmentId = precedentCreated.commitments.single().id
        val precedentRaised = precedentStore.raisePendingVerdict(
            raiseRequest(
                "00000000-0000-4000-8000-000000000014",
                precedentCommitmentId,
            ),
        )
        val precedent = precedentStore.decideVerdict(
            decideRequest(
                "00000000-0000-4000-8000-000000000015",
                "precedent",
                precedentId,
                "Travel day is a permanent exception",
            ).copy(pendingVerdictId = precedentRaised.pendingVerdicts.single().id),
        )
        assertEquals("active", precedent.commitments.single().status)
        assertEquals(1, precedent.precedents.size)
        assertEquals("precedent", precedent.pendingVerdicts.single().status)
        assertEquals(
            "precedent_applies",
            assertThrows<MomentumStore.MomentumException> {
                precedentStore.raisePendingVerdict(
                    raiseRequest(
                        "00000000-0000-4000-8000-000000000016",
                        precedentCommitmentId,
                    ),
                )
            }.code,
        )
    }

    @Test
    fun successfulOperationIsIdempotentAndChangedArgumentsConflict() {
        val prefs = MemoryPreferences()
        val store = MomentumStore(prefs) { 400L }
        val first = store.createCommitment(createRequest())
        val second = store.createCommitment(createRequest())
        assertEquals(first.toMapForTest(), second.toMapForTest())
        assertEquals(1, prefs.commitCalls)
        assertEquals(
            "operation_conflict",
            assertThrows<MomentumStore.MomentumException> {
                store.createCommitment(createRequest(title = "Changed"))
            }.code,
        )
        assertEquals(1, prefs.commitCalls)
    }

    @Test
    fun failedCommitDoesNotBecomeSuccessAndRetryRepairsMemoryPublication() {
        val prefs = MemoryPreferences()
        val store = MomentumStore(prefs) { 500L }
        prefs.failCommits = true
        assertThrows<MomentumStore.StorageException> {
            store.createCommitment(createRequest())
        }
        assertFalse(prefs.contains("operations"))
        prefs.failCommits = false
        store.createCommitment(createRequest())
        assertEquals(1, JSONArray(prefs.getString("operations", "[]")).length())

        val publishedPrefs = MemoryPreferences()
        val publishedStore = MomentumStore(publishedPrefs) { 600L }
        publishedPrefs.failCommits = true
        publishedPrefs.applyBeforeFailure = true
        assertThrows<MomentumStore.StorageException> {
            publishedStore.createCommitment(createRequest())
        }
        assertNotNull(publishedPrefs.getString("operations", null))
        assertThrows<MomentumStore.StorageException> {
            publishedStore.createCommitment(createRequest())
        }
        publishedPrefs.failCommits = false
        publishedStore.createCommitment(createRequest())
        assertEquals(1, JSONArray(publishedPrefs.getString("operations", "[]")).length())
    }

    @Test
    fun corruptJsonFailsClosedInsteadOfReturningEmptySnapshot() {
        val prefs = MemoryPreferences()
        prefs.seed("commitments", "broken json")
        assertThrows<MomentumStore.StorageException> {
            MomentumStore(prefs).snapshot()
        }
    }

    private fun MomentumSnapshot.toMapForTest() = listOf(
        commitments,
        pendingVerdicts,
        precedents,
        verdicts,
    )

    private inline fun <reified T : Throwable> assertThrows(
        noinline action: () -> Unit,
    ): T =
        org.junit.Assert.assertThrows(T::class.java, action)

    private class MemoryPreferences : SharedPreferences {
        private val values = mutableMapOf<String, Any?>()
        var failCommits = false
        var applyBeforeFailure = false
        var commitCalls = 0

        fun seed(key: String, value: Any) {
            values[key] = value
        }

        override fun getAll(): MutableMap<String, *> = values.toMutableMap()
        override fun getString(key: String, defValue: String?): String? =
            values[key] as? String ?: defValue
        override fun getStringSet(key: String, defValues: MutableSet<String>?): MutableSet<String>? =
            (values[key] as? Set<String>)?.toMutableSet() ?: defValues
        override fun getInt(key: String, defValue: Int): Int = values[key] as? Int ?: defValue
        override fun getLong(key: String, defValue: Long): Long = values[key] as? Long ?: defValue
        override fun getFloat(key: String, defValue: Float): Float = values[key] as? Float ?: defValue
        override fun getBoolean(key: String, defValue: Boolean): Boolean =
            values[key] as? Boolean ?: defValue
        override fun contains(key: String): Boolean = values.containsKey(key)
        override fun edit(): SharedPreferences.Editor = Editor()
        override fun registerOnSharedPreferenceChangeListener(
            listener: SharedPreferences.OnSharedPreferenceChangeListener?,
        ) = Unit
        override fun unregisterOnSharedPreferenceChangeListener(
            listener: SharedPreferences.OnSharedPreferenceChangeListener?,
        ) = Unit

        private inner class Editor : SharedPreferences.Editor {
            private val updates = mutableMapOf<String, Any?>()
            private val removals = mutableSetOf<String>()

            override fun putString(key: String, value: String?) = apply {
                updates[key] = value
                removals.remove(key)
            }

            override fun putStringSet(key: String, values: MutableSet<String>?) = apply {
                updates[key] = values?.toSet()
                removals.remove(key)
            }

            override fun putInt(key: String, value: Int) = apply { updates[key] = value }
            override fun putLong(key: String, value: Long) = apply { updates[key] = value }
            override fun putFloat(key: String, value: Float) = apply { updates[key] = value }
            override fun putBoolean(key: String, value: Boolean) = apply { updates[key] = value }
            override fun remove(key: String) = apply { updates.remove(key); removals.add(key) }
            override fun clear() = apply {
                updates.clear()
                removals.clear()
            }

            override fun commit(): Boolean {
                commitCalls++
                if (failCommits && !applyBeforeFailure) return false
                removals.forEach(values::remove)
                values.putAll(updates)
                return !failCommits
            }

            override fun apply() {
                commit()
            }
        }
    }
}
