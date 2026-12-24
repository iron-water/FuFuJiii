package com.mindful.android.sandbox

import org.junit.Assert.*
import org.junit.Test
import java.io.ByteArrayInputStream
import java.nio.file.Files

class SandboxCoreTest {
    private val session = "11111111-2222-4333-8444-555555555555"
    private val execution = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee"
    private fun request(vararg changes: Pair<String, Any?>): Map<String, Any?> = mapOf(
        "sessionId" to session, "executionId" to execution,
        "argv" to listOf("/bin/sh", "-c", "printf safe"), "cwd" to ".", "timeoutMs" to 1000,
    ) + changes

    @Test fun strictRequestAndCanonicalIdentity() {
        val a = SandboxRequests.start(request("cwd" to "./child//"))
        val b = SandboxRequests.start(request("cwd" to "child"))
        assertEquals("child", a.cwd)
        assertEquals(a.identity("v1"), b.identity("v1"))
        assertNotEquals(a.identity("v1"), b.copy(argv = listOf("different")).identity("v1"))
    }

    @Test fun rejectsInvalidRequests() {
        for (map in listOf(request("cwd" to "../host"), request("argv" to listOf("--help")),
            request("timeoutMs" to 1000.0), request("sessionId" to "invalid"),
            request("extra" to true), request("argv" to listOf("a\u0000b")))) {
            assertThrows(IllegalArgumentException::class.java) { SandboxRequests.start(map) }
        }
    }

    @Test fun rejectsUtf8ArgumentOverflow() {
        assertThrows(IllegalArgumentException::class.java) {
            SandboxRequests.start(request("argv" to listOf("中".repeat(2731))))
        }
    }

    @Test fun outputJoinsSplitUtf8Chunks() {
        val buffer = BoundedOutput(32)
        val bytes = "手机✓".toByteArray()
        bytes.forEach { buffer.append(byteArrayOf(it), 1) }
        assertEquals("手机✓", buffer.snapshot().text)
        assertFalse(buffer.snapshot().truncated)
        assertEquals(bytes.size.toLong(), buffer.snapshot().totalBytes)
    }

    @Test fun outputKeepsHeadAndTailWithinByteBudget() {
        val buffer = BoundedOutput(64)
        val bytes = ("HEAD" + "中".repeat(10000) + "TAIL").toByteArray()
        buffer.append(bytes, bytes.size)
        val result = buffer.snapshot()
        assertTrue(result.truncated)
        assertTrue(result.text.startsWith("HEAD"))
        assertTrue(result.text.endsWith("TAIL"))
        assertFalse(result.text.contains('\uFFFD'))
        assertTrue(result.text.toByteArray().size <= 64)
        assertEquals(bytes.size.toLong(), result.totalBytes)
    }

    @Test fun unknownExitRemainsUnknownInReceipt() {
        val receipt = LedgerEntry(ExecutionKey(session, execution), "", "unknown", null,
            OutputSnapshot("", 0, false), null, null, "unknown", "not_found").receipt()
        assertTrue(receipt.containsKey("exitCode"))
        assertNull(receipt["exitCode"])
        assertEquals("unknown", receipt["cleanup"])
    }

    @Test fun restartInterruptsWorkWithoutReplaying() {
        val path = Files.createTempDirectory("fufujiii-ledger-").resolve("ledger.json").toFile()
        try {
            val ledger = ExecutionLedger(path)
            ledger.save(listOf(LedgerEntry(ExecutionKey(session, execution), "", "running", null,
                OutputSnapshot("seen", 4, false), 100, null, "pending", null)))
            val entry = ledger.load().single()
            assertEquals("interrupted", entry.state)
            assertEquals("process_restarted", entry.error)
            assertNull(entry.exitCode)
            assertEquals("seen", entry.output.text)
            assertEquals("unknown", entry.cleanup)
        } finally { path.delete(); path.parentFile.delete() }
    }

    @Test fun corruptLedgerIsNotReplacedWithEmptySuccess() {
        val path = Files.createTempFile("fufujiii-ledger-", ".json").toFile()
        try {
            path.writeText("not JSON")
            assertThrows(SandboxException::class.java) { ExecutionLedger(path).load() }
        } finally { path.delete() }
    }

    @Test fun truncatedArchiveIsRejected() {
        val directory = Files.createTempDirectory("fufujiii-tar-")
        try {
            assertThrows(SandboxException::class.java) {
                TarSafeExtractor().extract(ByteArrayInputStream(ByteArray(10)), 1024, directory)
            }
        } finally { Files.delete(directory) }
    }
}
