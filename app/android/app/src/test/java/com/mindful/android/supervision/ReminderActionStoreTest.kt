package com.mindful.android.supervision

import org.junit.Assert.*
import org.junit.Test
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

class ReminderActionStoreTest {
    private val owner = "com.mindful.android"
    private val applied = N9NotificationTransactions.Outcome.APPLIED
    private val ignored = N9NotificationTransactions.Outcome.IGNORED
    private val failed = N9NotificationTransactions.Outcome.FAILED

    private inner class Fixture(kind: String = "task") : N9NotificationTransactions.Port {
        val prefs = SupervisionStorePersistenceTest.MemoryPreferences()
        val store = SupervisionStore(prefs)
        val rule = SupervisionRules.Rule(UUID.randomUUID().toString(), "PRIVATE_TITLE", kind,
            if (kind == "task") "" else "org.example.app", 0, 2_000_000, true, 10)
        val version: String
        var current: N9NotificationTransactions.Current? = null
        var applies = 0
        var cancels = 0
        var failures = 0
        var now = 100L
        var currentError = false
        var failureUpdateError = false
        var cancelError = false
        var duringApply: (() -> Unit)? = null

        init {
            store.saveRules(listOf(rule))
            version = store.ruleStates(1).single().ruleVersion
            // Feedback never toggles the global service flag, even when globally off.
            store.setEnabled(false)
        }

        fun publish(action: String = if (rule.kind == "task") "snooze" else "allow",
                    useVersion: String = version, notifyVisible: Boolean = true,
                    remember: Boolean = true): N9NotificationPolicy.Action {
            val value = N9NotificationPolicy.actions(rule.id, rule.kind, useVersion,
                UUID.randomUUID().toString()).first { it.action == action }
            N9NotificationTransactions.serialized {
                if (notifyVisible) current = publication(value)
                if (remember) N9NotificationTransactions.published(rule.id, value.publicationId, setOf(rule.id))
            }
            return value
        }

        fun publication(value: N9NotificationPolicy.Action) = N9NotificationTransactions.Current(
            value.publicationId, value.ruleVersion, setOf(N9NotificationPolicy.identity(owner, value)))
        fun handle(value: N9NotificationPolicy.Action, api: Int = 31, locked: () -> Boolean = { false }) =
            N9NotificationTransactions.handle(owner, value, api, locked, this)
        override fun current(ruleId: String): N9NotificationTransactions.Current? {
            if (currentError) throw IllegalStateException("private error")
            return current
        }
        override fun apply(request: SupervisionStore.FeedbackRequest) {
            applies++
            store.applyFeedback(request, now)
            duringApply?.invoke()
        }
        override fun cancel(ruleId: String) {
            cancels++
            if (cancelError) throw IllegalStateException("cancel unavailable")
            current = null
        }
        override fun failure(ruleId: String) {
            failures++
            if (failureUpdateError) throw IllegalStateException("notification unavailable")
            current = current?.copy(identities = emptySet())
        }
    }

    @Test fun successUsesFixedOperationAndMinutesThenCancelsOnlyThatPublication() {
        val fixture = Fixture()
        val action = fixture.publish()
        assertEquals(applied, fixture.handle(action))
        assertEquals(1, fixture.store.feedback().size)
        assertEquals(action.operationId, fixture.store.feedback().single().operationId)
        assertEquals(600_100L, fixture.store.ruleStates(100).single().suppressedUntilMs)
        assertEquals(1, fixture.cancels)
        assertFalse(fixture.store.enabled())
        fixture.now = 1000
        assertEquals(ignored, fixture.handle(action))
        assertEquals(1, fixture.applies)
        assertEquals(600_100L, fixture.store.ruleStates(1000).single().suppressedUntilMs)
    }

    @Test fun completeAndAllowUseExistingStoreSemanticsWithoutChangingServiceFlag() {
        val task = Fixture()
        assertEquals(applied, task.handle(task.publish("complete")))
        assertTrue(task.store.ruleStates(100).single().completed)
        val app = Fixture("avoidApp")
        assertEquals(applied, app.handle(app.publish()))
        assertEquals(300_100L, app.store.ruleStates(100).single().suppressedUntilMs)
        assertFalse(task.store.enabled())
        assertFalse(app.store.enabled())
    }

    @Test fun lockedDeviceLegacyApiAndLockReappearingAtSecondCheckNeverWrite() {
        val fixture = Fixture()
        val action = fixture.publish()
        assertEquals(ignored, fixture.handle(action, locked = { true }))
        for (api in 24..30) assertEquals(ignored, fixture.handle(action, api))
        var checks = 0
        assertEquals(ignored, fixture.handle(action, locked = { ++checks >= 2 }))
        assertEquals(2, checks)
        assertEquals(0, fixture.applies)
        assertEquals(0, fixture.cancels)
        assertEquals(0, fixture.failures)
        assertTrue(fixture.store.feedback().isEmpty())
        assertNotNull(fixture.current)
    }

    @Test fun wrongOperationOrPublicationOrVersionCannotUseTheVisibleNotificationsAuthority() {
        val fixture = Fixture()
        val action = fixture.publish()
        for (malicious in listOf(action.copy(operationId = UUID.randomUUID().toString()),
            action.copy(publicationId = UUID.randomUUID().toString()),
            action.copy(ruleVersion = UUID.randomUUID().toString()), action.copy(action = "allow"))) {
            assertEquals(ignored, fixture.handle(malicious))
        }
        assertEquals(0, fixture.applies)
        assertNotNull(fixture.current)
    }

    @Test fun changedDeletedExpiredAndDisabledRulesFailWithoutCancelOrSuccessFeedback() {
        for (mutation in listOf("version", "deleted", "expired", "disabled")) {
            val fixture = Fixture()
            val action = fixture.publish()
            when (mutation) {
                "version" -> fixture.store.saveRules(listOf(fixture.rule.copy(title = "changed")))
                "deleted" -> fixture.store.saveRules(emptyList())
                "expired" -> fixture.now = fixture.rule.endsAtMs
                "disabled" -> fixture.store.saveRules(listOf(fixture.rule.copy(enabled = false)))
            }
            assertEquals(failed, fixture.handle(action))
            assertEquals(0, fixture.cancels)
            assertEquals(1, fixture.failures)
            assertTrue(fixture.store.feedback().isEmpty())
            assertNotNull(fixture.current)
            assertTrue(fixture.current!!.identities.isEmpty())
        }
    }

    @Test fun commitFailureRetainsNotificationAndDisablesFurtherMutationEvenWithMemoryOnlyLog() {
        for (applyBeforeFailure in listOf(false, true)) {
            val fixture = Fixture()
            val action = fixture.publish()
            fixture.prefs.failCommits = true
            fixture.prefs.applyBeforeFailure = applyBeforeFailure
            assertEquals(failed, fixture.handle(action))
            assertEquals(0, fixture.cancels)
            assertEquals(1, fixture.failures)
            assertNotNull(fixture.current)
            fixture.prefs.failCommits = false
            assertEquals(ignored, fixture.handle(action))
            assertEquals(1, fixture.applies)
            assertEquals(0, fixture.cancels)
        }
    }

    @Test fun failedFailureNotificationUpdateStillBlocksQueuedDuplicateInThisProcess() {
        val fixture = Fixture()
        val action = fixture.publish()
        fixture.prefs.failCommits = true
        fixture.prefs.applyBeforeFailure = true
        fixture.failureUpdateError = true
        assertEquals(failed, fixture.handle(action))
        assertFalse(fixture.current!!.identities.isEmpty()) // simulate original still visible
        fixture.prefs.failCommits = false
        assertEquals(ignored, fixture.handle(action))
        assertEquals(1, fixture.applies)
        assertEquals(0, fixture.cancels)
    }

    @Test fun oldSuccessfulOperationReplayCannotCancelSameVersionNewPublication() {
        val fixture = Fixture()
        val old = fixture.publish()
        assertEquals(applied, fixture.handle(old))
        fixture.now = 700_000
        val new = fixture.publish()
        assertEquals(old.ruleVersion, new.ruleVersion)
        assertNotEquals(old.publicationId, new.publicationId)
        assertEquals(ignored, fixture.handle(old))
        assertEquals(new.publicationId, fixture.current!!.publicationId)
        assertEquals(1, fixture.cancels)
        assertEquals(1, fixture.store.feedback().size)
        assertEquals(applied, fixture.handle(new))
        assertEquals(2, fixture.store.feedback().size)
    }

    @Test fun newerEnqueuedPublicationBlocksOldActionEvenBeforeSystemQueryShowsTheNewNotification() {
        val fixture = Fixture()
        val old = fixture.publish()
        val new = fixture.publish(notifyVisible = false)
        assertEquals(old.publicationId, fixture.current!!.publicationId)
        assertEquals(ignored, fixture.handle(old))
        assertEquals(0, fixture.applies)
        fixture.current = fixture.publication(new)
        assertEquals(applied, fixture.handle(new))
    }

    @Test fun notificationReplacementDuringFeedbackNeverGetsCancelledOrOverwritten() {
        for (commitFails in listOf(false, true)) {
            val fixture = Fixture()
            val old = fixture.publish()
            var newer: N9NotificationPolicy.Action? = null
            fixture.duringApply = {
                newer = fixture.publish()
                if (commitFails) throw SupervisionStore.StorageException()
            }
            assertEquals(if (commitFails) failed else applied, fixture.handle(old))
            assertEquals(newer!!.publicationId, fixture.current!!.publicationId)
            assertEquals(0, fixture.cancels)
            assertEquals(0, fixture.failures)
        }
    }

    @Test fun coldReceiverCanUseSystemPublicationWithoutAnyInMemoryPublicationJournal() {
        val fixture = Fixture()
        val action = fixture.publish(remember = false)
        assertEquals(applied, fixture.handle(action))
        assertEquals(1, fixture.store.feedback().size)
        assertEquals(1, fixture.cancels)
    }

    @Test fun unavailableKeyguardOrNotificationLookupDoesNotWriteOrThrow() {
        val fixture = Fixture()
        val action = fixture.publish()
        assertEquals(failed, fixture.handle(action, locked = { throw IllegalStateException("unknown") }))
        fixture.currentError = true
        assertEquals(failed, fixture.handle(action))
        assertEquals(0, fixture.applies)
        assertEquals(0, fixture.cancels)
    }

    @Test fun cancelFailureAfterSuccessfulFeedbackDoesNotAllowDuplicateToReapply() {
        val fixture = Fixture()
        val action = fixture.publish()
        fixture.cancelError = true
        assertEquals(failed, fixture.handle(action))
        assertNotNull(fixture.current)
        assertEquals(ignored, fixture.handle(action))
        assertEquals(1, fixture.store.feedback().size)
        assertEquals(1, fixture.applies)
    }

    @Test fun serviceCancellationRetiresItsPublicationEvenIfSystemStillListsTheCancelledNotification() {
        val fixture = Fixture()
        val action = fixture.publish()
        N9NotificationTransactions.retired(action.ruleId, action.publicationId)
        assertEquals(ignored, fixture.handle(action))
        assertEquals(0, fixture.applies)
        assertEquals(0, fixture.cancels)
    }

    @Test fun publicationWaitsUntilFeedbackCheckAndCancellationLeaveTheSameSerialSection() {
        val fixture = Fixture()
        val old = fixture.publish()
        val entered = CountDownLatch(1)
        val release = CountDownLatch(1)
        val publishing = CountDownLatch(1)
        fixture.duringApply = { entered.countDown(); check(release.await(2, TimeUnit.SECONDS)) }
        val executor = Executors.newFixedThreadPool(2)
        try {
            val operation = executor.submit<N9NotificationTransactions.Outcome> { fixture.handle(old) }
            assertTrue(entered.await(2, TimeUnit.SECONDS))
            val publish = executor.submit<N9NotificationPolicy.Action> {
                publishing.countDown()
                fixture.publish()
            }
            assertTrue(publishing.await(2, TimeUnit.SECONDS))
            assertFalse(publish.isDone)
            release.countDown()
            assertEquals(applied, operation.get(2, TimeUnit.SECONDS))
            val latest = publish.get(2, TimeUnit.SECONDS)
            assertEquals(latest.publicationId, fixture.current!!.publicationId)
            assertEquals(1, fixture.cancels)
        } finally {
            release.countDown()
            executor.shutdownNow()
        }
    }
}
