package com.mindful.android.supervision

import org.junit.Assert.*
import org.junit.Test
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

class NotificationReplyStoreTest {
    @Test fun appendUsesFrozenSchemaNewestAppendOrderAndOriginalReceivedTimeOnDuplicate() {
        val prefs = NotificationReplyPreferences()
        val store = NotificationReplyStore(prefs)
        val first = replySource()
        val entry = store.append(first, "  私有说明\n正文  ", 900)
        assertEquals("私有说明\n正文", entry.text)
        store.markReviewed(first.id)
        assertTrue(store.append(first, entry.text, 1).reviewed)
        val second = replySource()
        store.append(second, "第二条", 100) // Wall-clock rollback does not reorder retained facts.
        val snapshot = store.getSnapshot()
        assertEquals(setOf("schemaVersion", "entries"), snapshot.keys)
        assertEquals(1, snapshot["schemaVersion"])
        val entries = replyEntries(snapshot)
        assertEquals(listOf(second.id, first.id), entries.map { it["id"] })
        assertEquals(900L, entries[1]["receivedAtMs"])
        assertEquals(true, entries[1]["reviewed"])
        assertEquals(setOf("id", "ruleId", "ruleVersion", "publicationId", "receivedAtMs", "text", "reviewed"), entries.first().keys)
        assertThrows(UnsupportedOperationException::class.java) { (snapshot as MutableMap)["schemaVersion"] = 2 }
        assertThrows(UnsupportedOperationException::class.java) { (entries as MutableList).clear() }
        assertThrows(UnsupportedOperationException::class.java) { (entries[0] as MutableMap)["text"] = "changed" }
        assertEquals(prefs.durableRaw, prefs.getString("entries", null))
    }

    @Test fun duplicateContextTextOrSecondIdForSamePublicationNeverOverwritesOriginal() {
        val prefs = NotificationReplyPreferences()
        val store = NotificationReplyStore(prefs)
        val source = replySource()
        store.append(source, "original", 10)
        val before = prefs.durableRaw
        for (changed in listOf(source.copy(ruleId = "other"), source.copy(ruleVersion = UUID.randomUUID().toString()),
            source.copy(publicationId = UUID.randomUUID().toString()))) {
            replyError("operation_conflict") { store.append(changed, "original", 20) }
        }
        replyError("operation_conflict") { store.append(source, "changed", 20) }
        replyError("operation_conflict") { store.append(source.copy(id = UUID.randomUUID().toString()), "original", 20) }
        assertEquals(before, prefs.durableRaw)
        assertEquals("original", replyEntries(store.getSnapshot()).single()["text"])
    }

    @Test fun fullUnreadInboxRejectsInsteadOfEvictingPendingAndRemovesOnlyOldestReviewed() {
        val store = NotificationReplyStore(NotificationReplyPreferences())
        val sources = (0 until 50).map { replySource() }
        sources.forEachIndexed { index, source -> store.append(source, "$index", index.toLong()) }
        val before = store.getSnapshot()
        replyError("inbox_full") { store.append(replySource(), "51", 51) }
        assertEquals(before, store.getSnapshot())
        store.markReviewed(sources[8].id)
        store.markReviewed(sources[20].id)
        val new = replySource()
        store.append(new, "new", 52)
        val ids = replyEntries(store.getSnapshot()).map { it["id"] }
        assertEquals(50, ids.size)
        assertEquals(new.id, ids.first())
        assertFalse(sources[8].id in ids)
        assertTrue(sources[20].id in ids)
        assertTrue(sources[0].id in ids) // Oldest pending was protected.
    }

    @Test fun dirtyAppendCannotReturnSnapshotDuplicateOrReviewedSuccessUntilCurrentRawRecommitSucceeds() {
        for (operation in listOf("get", "duplicate", "mark")) {
            val prefs = NotificationReplyPreferences()
            val first = NotificationReplyStore(prefs)
            val second = NotificationReplyStore(prefs)
            val source = replySource()
            prefs.memory.failCommits = true
            prefs.memory.applyBeforeFailure = true
            replyError("storage_error") { first.append(source, "PRIVATE_REPLY", 10) }
            assertNull(prefs.durableRaw)
            val current = prefs.getString("entries", null)
            assertTrue(current!!.contains("PRIVATE_REPLY"))
            val attempts = prefs.commits
            fun operation() = when (operation) {
                "get" -> second.getSnapshot()
                "duplicate" -> second.append(source, "PRIVATE_REPLY", 99)
                else -> second.markReviewed(source.id)
            }
            replyError("storage_error") { operation() }
            assertEquals(attempts + 1, prefs.commits)
            prefs.memory.failCommits = false
            operation()
            val entries = replyEntries(first.getSnapshot())
            assertEquals(10L, entries.single()["receivedAtMs"])
            assertEquals(operation == "mark", entries.single()["reviewed"])
            assertEquals(prefs.getString("entries", null), prefs.durableRaw)
        }
    }

    @Test fun dirtyMarkReviewedCannotReturnSuccessThroughReadsOrRepeatedMark() {
        for (readOnly in listOf(true, false)) {
            val prefs = NotificationReplyPreferences()
            val store = NotificationReplyStore(prefs)
            val source = replySource()
            store.append(source, "private", 10)
            val durable = prefs.durableRaw
            prefs.memory.failCommits = true
            prefs.memory.applyBeforeFailure = true
            replyError("storage_error") { store.markReviewed(source.id) }
            assertEquals(durable, prefs.durableRaw)
            val other = NotificationReplyStore(prefs)
            replyError("storage_error") { if (readOnly) other.getSnapshot() else other.markReviewed(source.id) }
            prefs.memory.failCommits = false
            assertEquals(true, replyEntries(other.markReviewed(source.id)).single()["reviewed"])
            assertEquals(prefs.getString("entries", null), prefs.durableRaw)
        }
    }

    @Test fun throwingCommitBeforeOrAfterMemoryMutationKeepsSharedDirtyStateUntilRepair() {
        for (after in listOf(false, true)) {
            val prefs = NotificationReplyPreferences()
            val store = NotificationReplyStore(prefs)
            val source = replySource()
            prefs.throwBefore = !after
            prefs.throwAfter = after
            replyError("storage_error") { store.append(source, "private", 10) }
            replyError("storage_error") { NotificationReplyStore(prefs).getSnapshot() }
            prefs.throwBefore = false
            prefs.throwAfter = false
            val recovered = replyEntries(NotificationReplyStore(prefs).getSnapshot())
            assertEquals(if (after) 1 else 0, recovered.size)
            assertEquals(prefs.getString("entries", null), prefs.durableRaw)
        }
    }

    @Test fun repairWritesCurrentRawRatherThanAnOlderFailedMutationAndPreservesInterveningEntries() {
        val prefs = NotificationReplyPreferences()
        val store = NotificationReplyStore(prefs)
        val source = replySource()
        prefs.memory.failCommits = true
        prefs.memory.applyBeforeFailure = true
        replyError("storage_error") { store.append(source, "old pending", 10) }
        val current = NotificationReplyPolicy.decode(prefs.getString("entries", null)!!).single()
        val newerSource = replySource()
        val newer = NotificationReplyPolicy.Entry(newerSource.id, newerSource.ruleId, newerSource.ruleVersion,
            newerSource.publicationId, 11, "intervening", false)
        val currentRaw = replyRaw(listOf(newer, current.copy(reviewed = true)))
        prefs.memory.seed("entries", currentRaw)
        prefs.memory.failCommits = false
        val snapshot = NotificationReplyStore(prefs).getSnapshot()
        assertEquals(currentRaw, prefs.durableRaw)
        assertEquals(listOf(newer.id, current.id), replyEntries(snapshot).map { it["id"] })
        assertEquals(true, replyEntries(snapshot)[1]["reviewed"])
    }

    @Test fun corruptCurrentJsonIsNeverClearedOrRecommittedAndMissingIdIsNotFound() {
        val prefs = NotificationReplyPreferences()
        val store = NotificationReplyStore(prefs)
        for (raw in listOf("not-json", "{}", "null", "[null]", "[1]", "[{}]", "[] trailing")) {
            prefs.seed(raw)
            val before = prefs.commits
            replyError("storage_error") { store.getSnapshot() }
            replyError("storage_error") { store.append(replySource(), "new", 1) }
            assertEquals(raw, prefs.getString("entries", null))
            assertEquals(before, prefs.commits)
        }
        prefs.seed("[]")
        replyError("not_found") { store.markReviewed(UUID.randomUUID().toString()) }
        replyError("invalid_argument") { store.markReviewed("") }
        prefs.memory.seed("entries", true)
        replyError("storage_error") { store.getSnapshot() }
    }

    @Test fun invalidTextTimeAndIdentityNeverStartPersistence() {
        val prefs = NotificationReplyPreferences()
        val store = NotificationReplyStore(prefs)
        val source = replySource()
        for (text in listOf("", " \n ", "a".repeat(1001))) {
            replyError("invalid_argument") { store.append(source, text, 1) }
        }
        for (time in listOf(-1L, NotificationReplyPolicy.MAX_TIME + 1)) {
            replyError("invalid_argument") { store.append(source, "private", time) }
        }
        replyError("invalid_argument") { store.append(source.copy(id = "not-uuid"), "private", 1) }
        assertEquals(0, prefs.commits)
        store.append(source, "😀".repeat(500), NotificationReplyPolicy.MAX_TIME)
        assertEquals(1000, (replyEntries(store.getSnapshot()).single()["text"] as String).length)
    }

    @Test fun instancesShareLockForConcurrentAppendAndMarkWithoutLosingUpdates() {
        val prefs = NotificationReplyPreferences()
        val first = NotificationReplyStore(prefs)
        val second = NotificationReplyStore(prefs)
        val sources = (0 until 20).map { replySource() }
        val start = CountDownLatch(1)
        val executor = Executors.newFixedThreadPool(4)
        try {
            val jobs = sources.mapIndexed { index, source -> executor.submit {
                start.await()
                val store = if (index % 2 == 0) first else second
                store.append(source, "reply$index", index.toLong())
                store.markReviewed(source.id)
            } }
            start.countDown()
            jobs.forEach { it.get(5, TimeUnit.SECONDS) }
            val entries = replyEntries(first.getSnapshot())
            assertEquals(20, entries.size)
            assertEquals(sources.map { it.id }.toSet(), entries.map { it["id"] }.toSet())
            assertTrue(entries.all { it["reviewed"] == true })
            assertEquals(prefs.durableRaw, prefs.getString("entries", null))
        } finally { executor.shutdownNow() }
    }
}
