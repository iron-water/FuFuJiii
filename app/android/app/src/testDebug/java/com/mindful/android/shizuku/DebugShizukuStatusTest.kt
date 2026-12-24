package com.mindful.android.shizuku

import org.junit.Assert.*
import org.junit.Test
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger

/**
 * Behaviour tests for the bounded runner. They never touch a real Binder,
 * Activity, permission, service or storage — query/isMainThread/timeout are injected.
 */
class DebugShizukuStatusTest {
    private fun readBlocking(
        isMain: Boolean = false,
        timeoutMs: Long = 200,
        runner: DebugShizukuStatus.Runner = DebugShizukuStatus.Runner(),
        query: () -> Map<String, Any?>
    ): Map<String, Any?> = runner.run({ isMain }, timeoutMs, query)

    @Test fun returnsSnapshotOffMainThread() {
        val expected = mapOf<String, Any?>("schemaVersion" to 1, "state" to "ready")
        val actual = readBlocking { expected }
        assertEquals("ready", actual["state"])
        assertEquals(1, actual["schemaVersion"])
    }

    @Test fun refusesMainThreadWithoutBlocking() {
        val ran = AtomicInteger(0)
        try {
            readBlocking(isMain = true) { ran.incrementAndGet(); emptyMap() }
            fail("accepted on main thread")
        } catch (e: DebugShizukuStatus.Failure) {
            assertEquals("shizuku_wrong_thread", e.code)
        }
        assertEquals(0, ran.get()) // Query never dispatched, never silently blocked.
    }

    @Test fun brokenMainThreadProbeFailsClosed() {
        // A throwing probe must not silently pass as off-main.
        try {
            DebugShizukuStatus.Runner().run({ throw RuntimeException("no looper") }, 200) { emptyMap() }
            fail("broken probe was treated as off-main")
        } catch (e: DebugShizukuStatus.Failure) {
            assertEquals("shizuku_wrong_thread", e.code)
        }
    }

    @Test fun saturatingWorkerReportsBusyNotPileUp() {
        val entered = CountDownLatch(1)
        val release = CountDownLatch(1)
        val runner = DebugShizukuStatus.Runner()
        val first = Thread {
            try {
                runner.run({ false }, 5_000) { entered.countDown(); release.await(); emptyMap() }
            } catch (_: Throwable) { }
        }.apply { isDaemon = true; start() }
        assertTrue("first read never started", entered.await(2, TimeUnit.SECONDS))
        try {
            runner.run({ false }, 1_000) { emptyMap() }
            fail("second read was queued instead of busy")
        } catch (e: DebugShizukuStatus.Failure) {
            assertEquals("shizuku_busy", e.code)
        } finally {
            release.countDown()
            first.join(2_000)
        }
    }

    @Test fun slowReadTimesOutAndLateResultIsNotPublished() {
        val finished = AtomicInteger(0)
        try {
            readBlocking(timeoutMs = 80) {
                Thread.sleep(2_000)
                finished.incrementAndGet()
                mapOf("state" to "ready")
            }
            fail("hung read returned")
        } catch (e: DebugShizukuStatus.Failure) {
            assertEquals("shizuku_timeout", e.code)
        }
        assertEquals(0, finished.get()) // Caller got timeout, not a late result.
    }

    @Test fun callerInterruptCancelsAndRestoresFlag() {
        val runner = DebugShizukuStatus.Runner()
        val started = CountDownLatch(1)
        val sawInterrupt = AtomicBoolean(false)
        val caller = Thread {
            try {
                runner.run({ false }, 5_000) {
                    started.countDown()
                    Thread.sleep(10_000) // Hang until cancelled.
                    emptyMap()
                }
                fail("read returned")
            } catch (e: DebugShizukuStatus.Failure) {
                sawInterrupt.set(Thread.currentThread().isInterrupted)
                assertEquals("shizuku_timeout", e.code)
            }
        }.apply { isDaemon = true }
        caller.start()
        assertTrue(started.await(2, TimeUnit.SECONDS))
        caller.interrupt() // Simulate the caller being cancelled.
        caller.join(2_000)
        assertFalse("caller did not finish after interrupt", caller.isAlive)
        assertTrue("interrupt flag not restored", sawInterrupt.get())
    }

    @Test fun readerFailureMapsToUnavailable() {
        try {
            readBlocking { throw ShizukuPolicy.Failure("unavailable") }
            fail("reader failure propagated raw")
        } catch (e: DebugShizukuStatus.Failure) {
            assertEquals("shizuku_unavailable", e.code)
        }
    }

    @Test fun arbitraryErrorMapsToUnavailable() {
        try {
            readBlocking { throw IllegalStateException("binder gone") }
            fail("raw error propagated")
        } catch (e: DebugShizukuStatus.Failure) {
            assertEquals("shizuku_unavailable", e.code)
        }
    }

    @Test fun unknownFailureCodeIsNotTrusted() {
        // A Failure carrying a non-frozen string must collapse to unavailable,
        // never leak an arbitrary code to the caller.
        try {
            DebugShizukuStatus.Runner().run({ false }, 200) {
                throw DebugShizukuStatus.Failure("leak_this_string")
            }
            fail("unknown code leaked")
        } catch (e: DebugShizukuStatus.Failure) {
            assertEquals("shizuku_unavailable", e.code)
        }
    }

    @Test fun failureCodesAreExactlyTheFrozenSet() {
        assertEquals(
            setOf("shizuku_busy", "shizuku_timeout", "shizuku_unavailable", "shizuku_wrong_thread"),
            DebugShizukuStatus.CODES
        )
    }
}
