package com.mindful.android.shizuku

import android.content.Context
import android.os.Looper
import java.util.concurrent.Future
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.SynchronousQueue
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.TimeoutException

/**
 * Debug-source-set read-only facade over [ShizukuSnapshotReader] for the debug
 * control surface. It owns NO Activity, shows NO permission prompt, binds NO
 * UserService and mutates NO permission/rule/storage. A query is dispatched to a
 * bounded worker runner and the caller (which must not be the UI thread) waits a
 * bounded time; the failure surface is exactly the four frozen codes.
 *
 * Wiring contract (frozen by the controller):
 *   `read(context)` returns the snapshot `Map<String,Any?>`
 *   and throws `Failure` with one of:
 *     shizuku_wrong_thread  — called on the Android main thread
 *     shizuku_busy          — the bounded runner is saturated
 *     shizuku_timeout       — the read did not finish inside the deadline
 *     shizuku_unavailable   — reader/policy failure or any other unexpected error
 *
 * NOTE on force-kill: a hung Binder transaction may ignore Thread.interrupt.
 * We therefore do NOT promise a forcibly killed IPC; instead the runner keeps a
 * fixed daemon thread count and reports `shizuku_busy` while a stuck task
 * occupies the slot, so stale work can never pile up or publish after timeout.
 */
internal object DebugShizukuStatus {
    /** Frozen failure contract. [code] is the only signal the caller must branch on. */
    class Failure(val code: String) : RuntimeException(code)

    /** The only codes that may ever reach the caller. Anything else maps to unavailable. */
    internal val CODES = setOf("shizuku_busy", "shizuku_timeout", "shizuku_unavailable", "shizuku_wrong_thread")

    /** Singleton runner: one daemon worker reused across calls, never recreated per call. */
    private val runner = Runner()

    /** Real Android binding — uses the live Looper and application context. */
    fun read(context: Context): Map<String, Any?> = runner.run(
        isMainThread = { Looper.myLooper() == Looper.getMainLooper() },
        timeoutMs = ShizukuPolicy.SNAPSHOT_TIMEOUT_MS,
        query = { ShizukuSnapshotReader(context.applicationContext).read().toMap() }
    )

    /**
     * Pure-Kotlin bounded runner, separated so the behaviour contract is
     * unit-testable without a real Binder or Android runtime. It holds a single
     * daemon worker thread fed by a SynchronousQueue: at most one read is in
     * flight and a second submission while the slot is held is rejected as busy
     * rather than queued, so a stuck IPC can never pile up. The facade is a
     * singleton so this worker is never recreated per call.
     */
    internal class Runner(
        private val worker: ThreadPoolExecutor = defaultWorker()
    ) {
        /**
         * @param isMainThread invoked on the caller thread to decide wrong-thread
         * @param timeoutMs total bounded budget for the read
         * @param query the actual read, executed on the worker
         */
        fun run(
            isMainThread: () -> Boolean,
            timeoutMs: Long,
            query: () -> Map<String, Any?>
        ): Map<String, Any?> {
            // Fail closed on the caller thread; never silently block the UI thread.
            // A broken main-thread probe must not silently pass as off-main.
            val onMain = try { isMainThread() } catch (_: Exception) { true }
            if (onMain) throw Failure("shizuku_wrong_thread")

            val future: Future<Map<String, Any?>> = try {
                worker.submit<Map<String, Any?>>({ query() })
            } catch (_: RejectedExecutionException) {
                throw Failure("shizuku_busy")
            }

            return try {
                future.get(timeoutMs, TimeUnit.MILLISECONDS)
            } catch (_: TimeoutException) {
                // A late result is never published after the deadline.
                future.cancel(true)
                worker.purge()
                throw Failure("shizuku_timeout")
            } catch (_: InterruptedException) {
                // Caller was interrupted: cancel the in-flight read and restore the
                // interrupt flag so the caller's cancellation is honoured.
                future.cancel(true)
                worker.purge()
                Thread.currentThread().interrupt()
                throw Failure("shizuku_timeout")
            } catch (error: Exception) {
                // Only checked exceptions collapse to the safe surface; Errors propagate.
                throw Failure(mapCode(error))
            }
        }

        /** Any underlying failure collapses to the four fixed codes, never a raw exception. */
        private fun mapCode(error: Exception): String {
            val cause = if (error is java.util.concurrent.ExecutionException) error.cause else error
            val code = (cause as? Failure)?.code
            // Whitelist the frozen codes; a Failure carrying an unknown string is not trusted.
            return if (code in CODES) code!! else "shizuku_unavailable"
        }

        private companion object {
            fun defaultWorker(): ThreadPoolExecutor = ThreadPoolExecutor(
                // SynchronousQueue hands work straight to the single daemon worker;
                // a second submission while one is in flight is rejected as busy
                // rather than queued, so a stuck IPC occupies the slot and any new
                // read reports busy instead of piling up.
                1, 1, 0L, TimeUnit.MILLISECONDS, SynchronousQueue<Runnable>()
            ) { task -> Thread(task, "fufujiii-shizuku-status").apply { isDaemon = true } }
        }
    }
}
