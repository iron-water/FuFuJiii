package com.mindful.android.sandbox

import java.io.File
import java.io.IOException
import java.util.concurrent.atomic.AtomicBoolean

internal data class SandboxLaunch(
    val rootfs: File,
    val workspace: File,
    val cwd: String,
    val argv: List<String>,
    val timeoutMs: Long,
)

/** Native launcher owns only its task process group. No guest PID files are trusted. */
internal class SandboxProcessRunner(private val nativeDir: File, private val temporaryDir: File) {
    fun start(spec: SandboxLaunch): SandboxProcessHandle {
        if (!temporaryDir.mkdirs() && !temporaryDir.isDirectory) throw SandboxException("storage_error")
        val command = listOf(
            File(nativeDir, "libfufujiii_sandbox_exec.so").absolutePath,
            (spec.timeoutMs + 1000).toString(), // independent native backup, host timer owns reason
            File(nativeDir, "libproot.so").absolutePath,
            "--kill-on-exit", "-r", spec.rootfs.absolutePath,
            "-b", "${spec.workspace.absolutePath}:/workspace",
            "-w", if (spec.cwd == ".") "/workspace" else "/workspace/${spec.cwd}",
        ) + spec.argv
        val builder = ProcessBuilder(command).directory(temporaryDir).redirectErrorStream(true)
        builder.environment().apply {
            clear()
            put("PATH", "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin")
            put("HOME", "/root")
            put("TMPDIR", "/tmp")
            put("LANG", "C.UTF-8")
            put("LC_ALL", "C.UTF-8")
            put("TERM", "dumb")
            put("LD_LIBRARY_PATH", nativeDir.absolutePath)
            put("PROOT_LOADER", File(nativeDir, "libproot-loader.so").absolutePath)
            put("PROOT_TMP_DIR", temporaryDir.absolutePath)
        }
        return SandboxProcessHandle(builder.start())
    }
}

internal class SandboxProcessHandle(private val process: Process) {
    val output = BoundedOutput()
    @Volatile private var drainFailed = false
    private val waiting = AtomicBoolean(false)
    private val cancelled = AtomicBoolean(false)
    private val drainer = Thread({
        val buffer = ByteArray(8192)
        try {
            process.inputStream.use { input ->
                while (true) {
                    val n = input.read(buffer)
                    if (n < 0) break
                    if (n > 0) output.append(buffer, n)
                }
            }
        } catch (_: IOException) { drainFailed = true }
    }, "fufujiii-sandbox-output").apply { isDaemon = true; start() }

    /** Start waiting only after manager has published the handle, eliminating fast-exit regression. */
    fun awaitExit(completed: (Int?, Boolean) -> Unit) {
        check(waiting.compareAndSet(false, true))
        Thread({
            var code: Int? = null
            try {
                code = process.waitFor()
                drainer.join(1500)
                if (drainer.isAlive) {
                    drainFailed = true
                    process.inputStream.close()
                    drainer.join(500)
                }
            } catch (_: Exception) { drainFailed = true }
            finally {
                try { process.outputStream.close() } catch (_: Exception) { }
                completed(code, drainFailed)
            }
        }, "fufujiii-sandbox-reaper").apply { isDaemon = true; start() }
    }

    /** Never queued behind execution. Closing this launcher's stdin also requests cancellation. */
    fun cancel() {
        if (!cancelled.compareAndSet(false, true)) return
        try {
            process.outputStream.write("cancel\n".toByteArray(Charsets.US_ASCII))
            process.outputStream.flush()
        } catch (_: Exception) {
            try { process.outputStream.close() } catch (_: Exception) { }
        }
    }
}
