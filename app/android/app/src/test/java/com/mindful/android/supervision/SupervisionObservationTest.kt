package com.mindful.android.supervision

import org.json.JSONArray
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

class SupervisionObservationTest {
    private fun state(pkg: String? = "org.example.app") = ForegroundReducer.State(pkg, 1)
    private fun prefs() = SupervisionStorePersistenceTest.MemoryPreferences()
    private fun session(store: SupervisionStore): ObservationSession {
        store.setEnabled(true)
        return ObservationSession(store).also { it.start(1_000, 10) }
    }
    private fun sample(s: ObservationSession, at: Long = 1_001, elapsed: Long = 11,
        interactive: Boolean = true, locked: Boolean = false, available: Boolean = true,
        pkg: String? = "org.example.app") = s.sample(at, elapsed, interactive, locked, available, state(pkg))

    @Test fun duplicatePollsAndBroadcastScreenOffShareOneStateAndUnknownRecoveryIsRetained() {
        val store = SupervisionStore(prefs())
        val s = session(store)
        repeat(3) { sample(s) }
        sample(s, interactive = false)
        sample(s, interactive = false) // receiver + poll
        sample(s, pkg = null)
        sample(s, pkg = null)
        sample(s)
        assertEquals(listOf("foreground", "unknown", "screenOff", "foreground", "serviceStarted"),
            store.observations().map { it.kind })
        assertEquals(null, store.observations()[2].packageName)
        assertEquals(5, store.observations().map { it.id }.toSet().size)
    }

    @Test fun startupUnknownNullQueryAndLockedAreDistinctAndHaveNoPackage() {
        val store = SupervisionStore(prefs())
        val s = session(store)
        sample(s, pkg = null)
        sample(s, available = false)
        sample(s, locked = true)
        sample(s, locked = true, available = false)
        assertEquals(listOf("keyguard_locked", "query_unavailable", "foreground_unknown", "service_started"),
            store.observations().map { it.reason })
        assertTrue(store.observations().all { it.packageName == null })
    }

    @Test fun disabledReadsAndDelayedSamplesDoNotAppendButOneStopIsRecorded() {
        val store = SupervisionStore(prefs())
        val s = session(store)
        sample(s)
        store.setEnabled(false)
        repeat(3) { sample(s, pkg = "org.other.app"); store.observations(); store.ruleStates(100) }
        assertEquals(2, store.observations().size)
        s.stop(2_000, 1_010, "service_disabled")
        s.stop(2_001, 1_011, "service_destroyed")
        sample(s)
        assertEquals(3, store.observations().size)
        assertEquals("service_disabled", store.observations().first().reason)
        val disabledSession = ObservationSession(store)
        disabledSession.start(3_000, 2_010)
        sample(disabledSession)
        disabledSession.stop(3_001, 2_011, "service_disabled")
        assertEquals(3, store.observations().size)
    }

    @Test fun permissionStopAndNewServiceCreateNewSessionAndAllowSameFirstState() {
        val p = prefs()
        val store = SupervisionStore(p)
        val first = session(store)
        sample(first)
        first.stop(1_002, 12, "permission_revoked")
        val second = session(SupervisionStore(p))
        sample(second)
        assertNotEquals(first.sessionId, second.sessionId)
        assertEquals(5, store.observations().size)
        assertEquals("permission_revoked", store.observations()[2].reason)
    }

    @Test fun sessionIdsAndStateSurviveStoreRecreationWithoutInventingStopAfterKill() {
        val p = prefs()
        val store = SupervisionStore(p)
        val first = session(store)
        sample(first)
        val reloaded = SupervisionStore(p)
        assertEquals(store.observations(), reloaded.observations())
        val second = session(reloaded)
        sample(second)
        val all = reloaded.observations()
        assertEquals(4, all.size)
        assertNotEquals(first.sessionId, second.sessionId)
        assertTrue(all.none { it.kind == "serviceStopped" })
        assertTrue(all.all { UUID.fromString(it.sessionId).toString() == it.sessionId })
    }

    @Test fun newestTwoHundredRetainAppendOrderWhenWallTimeRollsBackAndElapsedRestarts() {
        val store = SupervisionStore(prefs())
        val s = session(store)
        repeat(205) { index -> sample(s, 10_000L - index, 10L + index, pkg = "org.example.app$index") }
        val all = store.observations()
        assertEquals(200, all.size)
        assertEquals("org.example.app204", all.first().packageName)
        assertEquals("org.example.app5", all.last().packageName)
        assertTrue(all.first().atMs < all.last().atMs)
        assertTrue(all.first().elapsedMs > all.last().elapsedMs)
        assertEquals(all.first().elapsedMs, all.first().toMap()["elapsedMs"])
    }

    @Test fun failedCommitIsNotAcceptedAndRetryStillCommitsAcrossStoreInstances() {
        val p = prefs()
        val store = SupervisionStore(p)
        val s = session(store)
        p.failCommits = true
        assertThrows(SupervisionStore.StorageException::class.java) { sample(s) }
        assertEquals(1, store.observations().size)
        p.applyBeforeFailure = true // model Android memory update before disk failure
        assertThrows(SupervisionStore.StorageException::class.java) { sample(s) }
        val entry = store.observations().first()
        assertEquals("foreground", entry.kind)
        val anotherStore = SupervisionStore(p)
        assertThrows(SupervisionStore.StorageException::class.java) { anotherStore.appendObservation(entry) }
        p.failCommits = false
        assertTrue(anotherStore.appendObservation(entry))
        assertEquals(2, anotherStore.observations().size)
        s.stop(2_000, 20, "service_destroyed")
        assertEquals("service_destroyed", store.observations().first().reason)
    }

    @Test fun legacyDataGetsNoInventedObservationsAndHistoryIsIndependent() {
        val p = prefs()
        val store = SupervisionStore(p)
        val rule = SupervisionRules.Rule("task", "Task", "task", "", 0, 1_000_000, true, 10)
        store.saveRules(listOf(rule))
        store.recordAlert(rule, SupervisionStore.newEvent(rule, 100, null))
        val version = store.ruleStates(100).single().ruleVersion
        store.applyFeedback(SupervisionStore.FeedbackRequest(UUID.randomUUID().toString(),
            rule.id, version, "resume", null), 101)
        val before = p.getAll()
        assertTrue(store.observations().isEmpty())
        assertEquals(before, p.getAll())
        val s = session(store)
        sample(s)
        assertEquals(before["events"], p.getAll()["events"])
        assertEquals(before["feedback"], p.getAll()["feedback"])
        assertEquals(before["state"], p.getAll()["state"])
    }

    @Test fun concurrentStoresKeepObservationsFeedbackAndRulesUnderSameLock() {
        val p = prefs()
        val first = SupervisionStore(p)
        val second = SupervisionStore(p)
        val rule = SupervisionRules.Rule("task", "Task", "task", "", 0, 1_000_000, true, 10)
        first.saveRules(listOf(rule))
        first.setEnabled(true)
        val version = first.ruleStates(1).single().ruleVersion
        val sessionId = UUID.randomUUID().toString()
        val latch = CountDownLatch(1)
        val pool = Executors.newFixedThreadPool(6)
        try {
            val jobs = (0 until 60).map { i -> pool.submit {
                latch.await()
                when (i % 3) {
                    0 -> first.appendObservation(SupervisionObservation(UUID.randomUUID().toString(),
                        sessionId, i.toLong(), i.toLong(), "foreground", "org.example.app$i", "usage_event"))
                    1 -> second.applyFeedback(SupervisionStore.FeedbackRequest(UUID.randomUUID().toString(),
                        rule.id, version, "resume", null), i.toLong())
                    else -> second.saveRules(listOf(rule))
                }
                Unit
            } }
            latch.countDown()
            jobs.forEach { it.get(10, TimeUnit.SECONDS) }
        } finally { pool.shutdownNow() }
        assertEquals(20, first.observations().size)
        assertEquals(20, first.feedback().size)
        assertEquals(20, JSONArray(p.getString("feedbackOperations", "[]")).length())
        assertEquals(version, first.ruleStates(100).single().ruleVersion)
    }

    @Test fun clockDiscontinuitiesResetQueryWindowButNormalTimeUsesPriorCursor() {
        val clock = ForegroundQueryWindow(100_000, 10_000)
        assertEquals(ForegroundQueryWindow.Window(100_000, false), clock.next(105_000, 15_000))
        assertEquals(ForegroundQueryWindow.Window(90_000, true), clock.next(90_000, 20_000))
        assertEquals(ForegroundQueryWindow.Window(90_000, false), clock.next(95_000, 25_000))
        assertEquals(ForegroundQueryWindow.Window(200_000, true), clock.next(200_000, 30_000))
        assertEquals(ForegroundQueryWindow.Window(205_000, true), clock.next(205_000, 10))
        val reducer = ForegroundReducer(90_000)
        assertEquals(null, reducer.reduce(listOf(ForegroundReducer.Event(
            ForegroundReducer.Kind.RESUMED, "org.example.old", 80_000)), 90_000).packageName)
        assertEquals("org.example.new", reducer.reduce(listOf(ForegroundReducer.Event(
            ForegroundReducer.Kind.RESUMED, "org.example.new", 91_000)), 95_000).packageName)
    }

    @Test fun startAndStopCommitFailuresLeaveLifecycleRetryableWithoutDuplicateMarkers() {
        val p = prefs()
        val store = SupervisionStore(p)
        store.setEnabled(true)
        val s = ObservationSession(store)
        p.failCommits = true
        assertThrows(SupervisionStore.StorageException::class.java) { s.start(100, 10) }
        sample(s) // failed start must not permit sampling
        assertTrue(store.observations().isEmpty())
        p.failCommits = false
        s.start(101, 11)
        s.start(102, 12)
        assertEquals(1, store.observations().size)
        p.failCommits = true
        assertThrows(SupervisionStore.StorageException::class.java) { s.stop(200, 110, "service_destroyed") }
        p.failCommits = false
        s.stop(201, 111, "service_destroyed")
        s.stop(202, 112, "service_destroyed")
        assertEquals(2, store.observations().size)
        assertEquals("serviceStopped", store.observations().first().kind)
    }
}
