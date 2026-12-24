package com.mindful.android.supervision

import org.junit.Assert.*
import org.junit.Test
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

class NotificationReplyTransactionsTest {
    private val owner = "com.mindful.android"
    private val ignored = NotificationReplyTransactions.Outcome.IGNORED
    private val saved = NotificationReplyTransactions.Outcome.SAVED
    private val failed = NotificationReplyTransactions.Outcome.FAILED
    private inner class Port : NotificationReplyTransactions.Port {
        val prefs = NotificationReplyPreferences()
        val store = NotificationReplyStore(prefs)
        val source = replySource()
        var current: NotificationReplyTransactions.Current? = current(source)
        var saves = 0
        val receipts = mutableListOf<Boolean>()
        var duringSave: (() -> Unit)? = null
        var receiptThrows = false
        init { N9NotificationTransactions.published(source.ruleId, source.publicationId, setOf(source.ruleId)) }
        fun current(source: NotificationReplyPolicy.Source) = NotificationReplyTransactions.Current(source,
            NotificationReplyPolicy.identity(owner, source))
        fun handle(text: String? = "说明", locked: () -> Boolean = { false }, source: NotificationReplyPolicy.Source = this.source) =
            NotificationReplyTransactions.handle(owner, source, text, locked, this)
        override fun current(ruleId: String) = current
        override fun save(source: NotificationReplyPolicy.Source, text: String) {
            saves++
            store.append(source, text, 123)
            duringSave?.invoke()
        }
        override fun receipt(source: NotificationReplyPolicy.Source, saved: Boolean) {
            receipts.add(saved)
            if (receiptThrows) throw IllegalStateException("PRIVATE_FAILURE")
            current = null // simulates reply identity removal, not removal of N9 feedback actions
        }
    }

    @Test fun onlyCurrentUnlockedReplySavesOnceAndDuplicateCannotOverwriteOrReceiptAgain() {
        val port = Port()
        assertEquals(saved, port.handle("  原文说明  "))
        assertEquals(listOf(true), port.receipts)
        assertEquals("原文说明", replyEntries(port.store.getSnapshot()).single()["text"])
        assertEquals(ignored, port.handle("second text"))
        assertEquals(1, port.saves)
    }

    @Test fun lockedUnknownKeyguardAndSecondCheckLockNeverSaveOrClaimReceipt() {
        val port = Port()
        assertEquals(ignored, port.handle(locked = { true }))
        var checks = 0
        assertEquals(ignored, port.handle(locked = { ++checks > 1 }))
        assertEquals(failed, port.handle(locked = { throw IllegalStateException("unknown") }))
        assertEquals(0, port.saves)
        assertTrue(port.receipts.isEmpty())
    }

    @Test fun missingSourceDifferentIdentityOldPublicationOrN9RetirementNeverSaves() {
        val port = Port()
        assertEquals(ignored, port.handle(source = port.source.copy(id = UUID.randomUUID().toString())))
        port.current = port.current!!.copy(identity = "evil identity")
        assertEquals(ignored, port.handle())
        port.current = port.current(port.source)
        N9NotificationTransactions.published(port.source.ruleId, UUID.randomUUID().toString(), setOf(port.source.ruleId))
        assertEquals(ignored, port.handle()) // even if NMS still reports old source
        N9NotificationTransactions.published(port.source.ruleId, port.source.publicationId, setOf(port.source.ruleId))
        N9NotificationTransactions.retired(port.source.ruleId, port.source.publicationId)
        assertEquals(ignored, port.handle())
        assertEquals(0, port.saves)
        assertTrue(port.receipts.isEmpty())
    }

    @Test fun invalidTextAndInboxStorageFailureGetFailureReceiptNotSuccessOrSecondAttempt() {
        for (text in listOf(null, " ", "x".repeat(1001), "valid")) {
            val port = Port()
            if (text == "valid") { port.prefs.memory.failCommits = true; port.prefs.memory.applyBeforeFailure = true }
            assertEquals(failed, port.handle(text))
            assertEquals(listOf(false), port.receipts)
            assertEquals(ignored, port.handle("second"))
        }
    }

    @Test fun receiptUpdateFailureStillBlocksDuplicateButDoesNotRetireN9Feedback() {
        val port = Port()
        port.receiptThrows = true
        assertEquals(failed, port.handle())
        assertEquals(ignored, port.handle())
        assertEquals(1, port.saves)
        assertTrue(N9NotificationTransactions.permitsCurrentPublication(port.source.ruleId, port.source.publicationId))
        assertEquals(1, replyEntries(port.store.getSnapshot()).size)
    }

    @Test fun replacementDuringSaveNeverReceivesOldRepliesReceipt() {
        val port = Port()
        val newer = replySource(port.source.ruleId)
        port.duringSave = {
            N9NotificationTransactions.published(newer.ruleId, newer.publicationId, setOf(newer.ruleId))
            port.current = port.current(newer)
        }
        assertEquals(saved, port.handle())
        assertTrue(port.receipts.isEmpty())
        assertEquals(newer, port.current!!.source)
        port.duringSave = null
        assertEquals(saved, port.handle(source = newer))
        assertEquals(2, replyEntries(port.store.getSnapshot()).size)
    }

    @Test fun replySaveAndReceiptCannotInterleaveWithN9Publication() {
        val port = Port()
        val entered = CountDownLatch(1)
        val release = CountDownLatch(1)
        val publishing = CountDownLatch(1)
        val executor = Executors.newFixedThreadPool(2)
        port.duringSave = { entered.countDown(); check(release.await(2, TimeUnit.SECONDS)) }
        try {
            val handle = executor.submit<NotificationReplyTransactions.Outcome> { port.handle() }
            assertTrue(entered.await(2, TimeUnit.SECONDS))
            val newer = replySource(port.source.ruleId)
            val publish = executor.submit {
                publishing.countDown()
                N9NotificationTransactions.serialized {
                    N9NotificationTransactions.published(newer.ruleId, newer.publicationId, setOf(newer.ruleId))
                    port.current = port.current(newer)
                }
            }
            assertTrue(publishing.await(2, TimeUnit.SECONDS))
            assertFalse(publish.isDone)
            release.countDown()
            assertEquals(saved, handle.get(2, TimeUnit.SECONDS))
            publish.get(2, TimeUnit.SECONDS)
            assertEquals(newer, port.current!!.source)
            assertEquals(listOf(true), port.receipts)
        } finally { release.countDown(); executor.shutdownNow() }
    }

    @Test fun interactionMetadataEvictsOldEntriesAtBoundWhileKeepingRecentReceiptFailureBlocked() {
        val oldest = Port().apply { receiptThrows = true }
        assertEquals(failed, oldest.handle())
        val recent = Port().apply { receiptThrows = true }
        assertEquals(failed, recent.handle())
        repeat(NotificationReplyTransactions.INTERACTION_LIMIT) {
            // Refresh the recent LRU entry, then add a different rule's interaction.
            assertEquals(ignored, recent.handle())
            val other = Port().apply { receiptThrows = true }
            assertEquals(failed, other.handle())
        }
        assertEquals(ignored, recent.handle())
        assertEquals(1, recent.saves)
        // Eviction ends in-process deduplication, but the durable bounded inbox still
        // recognizes this same reply ID and never appends or changes receivedAtMs.
        assertEquals(failed, oldest.handle())
        assertEquals(2, oldest.saves)
        assertEquals(1, replyEntries(oldest.store.getSnapshot()).size)
        assertEquals(123L, replyEntries(oldest.store.getSnapshot()).single()["receivedAtMs"])
    }
}
