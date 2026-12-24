package com.mindful.android.shizuku

import java.io.InputStream
import java.util.concurrent.atomic.AtomicReference

/** One command, bounded time/output; no output is collected, logged or returned. */
internal class ShizukuCommandRunner {
    internal class Cancellation {
        private var stopped = false
        private var process: Process? = null

        /** Start and cancellation use the same lock: a cancelled operation cannot later spawn. */
        @Synchronized fun start(command: List<String>): Process? {
            if (stopped) return null
            return ProcessBuilder(command).start().also { process = it }
        }

        @Synchronized fun cancelled(): Boolean = stopped

        @Synchronized fun cancel() {
            stopped = true
            // Android Process.destroy() sends SIGKILL; do not use API-26-only Process APIs on minSdk 24.
            try { process?.destroy() } catch (_: Exception) { }
        }

        @Synchronized fun detach() { process = null }
    }

    fun run(command: List<String>, cancellation: Cancellation, timeoutMs: Long): Int {
        if (timeoutMs <= 0 || timeoutMs > ShizukuPolicy.COMMAND_TIMEOUT_MS) return GrantStatus.TIMEOUT
        var process: Process? = null
        var stdout: Thread? = null
        var stderr: Thread? = null
        val streamFailure = AtomicReference(false)
        val startedAt = System.nanoTime()
        try {
            process = cancellation.start(command) ?: return GrantStatus.CANCELLED
            process.outputStream.close() // No interactive input, no shell interpreter.
            stdout = drain(process.inputStream, cancellation, streamFailure)
            stderr = drain(process.errorStream, cancellation, streamFailure)
            var exit: Int? = null
            while (exit == null) {
                if (Thread.currentThread().isInterrupted || cancellation.cancelled()) return GrantStatus.CANCELLED
                if ((System.nanoTime() - startedAt) / 1_000_000 >= timeoutMs) {
                    return GrantStatus.TIMEOUT
                }
                exit = try { process.exitValue() } catch (_: IllegalThreadStateException) { null }
                if (exit == null) Thread.sleep(20)
            }
            // Wait briefly for EOF and the final output-limit check before accepting exit status.
            stdout.join(200)
            stderr.join(200)
            return if (exit == 0 && !stdout.isAlive && !stderr.isAlive &&
                !streamFailure.get() && !cancellation.cancelled()) GrantStatus.OK else GrantStatus.FAILED
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
            return GrantStatus.CANCELLED
        } catch (_: Exception) {
            return GrantStatus.FAILED
        } finally {
            cancellation.cancel()
            process?.let {
                // Close pipes even on timeout/cancellation; readers must not stay blocked on a child.
                try { it.inputStream.close() } catch (_: Exception) { }
                try { it.errorStream.close() } catch (_: Exception) { }
                try { it.outputStream.close() } catch (_: Exception) { }
                // Bounded reap only: even cleanup must not wait forever on an abnormal OEM process.
                val reapUntil = System.nanoTime() + 200_000_000L
                while (System.nanoTime() < reapUntil && !Thread.currentThread().isInterrupted) {
                    try { it.exitValue(); break } catch (_: IllegalThreadStateException) { }
                    try { Thread.sleep(10) } catch (_: InterruptedException) {
                        Thread.currentThread().interrupt()
                        break
                    }
                }
            }
            stdout?.interrupt()
            stderr?.interrupt()
            cancellation.detach()
        }
    }

    private fun drain(input: InputStream, cancellation: Cancellation, failure: AtomicReference<Boolean>): Thread =
        Thread({
            try {
                val bytes = ByteArray(4096)
                var total = 0
                while (true) {
                    val count = input.read(bytes)
                    if (count < 0) break
                    total += count
                    if (total > ShizukuPolicy.OUTPUT_LIMIT_BYTES) {
                        failure.set(true)
                        cancellation.cancel()
                        break
                    }
                }
            } catch (_: Exception) {
                failure.set(true)
                cancellation.cancel()
            }
        }, "fufujiii-shizuku-drain").apply { isDaemon = true; start() }
}
