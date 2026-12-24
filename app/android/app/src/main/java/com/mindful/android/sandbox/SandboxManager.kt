package com.mindful.android.sandbox

import android.content.Context
import android.os.Build
import android.os.SystemClock
import java.io.File
import java.nio.file.Files
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

/** One app-scoped execution lane. Control calls never run on the execution lane. */
internal class SandboxManager private constructor(context: Context) {
    private val app = context.applicationContext
    private val base = File(app.filesDir, "sandbox")
    private val workspaces = File(base, "workspaces")
    private val installer = RuntimeInstaller(app, File(base, "runtime"))
    private val runner = SandboxProcessRunner(File(app.applicationInfo.nativeLibraryDir), File(base, "tmp"))
    private val ledger = ExecutionLedger(File(base, "execution-ledger.json"))
    private val lock = Any()
    private val worker = Executors.newSingleThreadExecutor { Thread(it, "fufujiii-sandbox-worker").apply { isDaemon = true } }
    private val timer = Executors.newSingleThreadScheduledExecutor { Thread(it, "fufujiii-sandbox-deadlines").apply { isDaemon = true } }
    private val installWorker = Executors.newSingleThreadExecutor { Thread(it, "fufujiii-sandbox-install").apply { isDaemon = true } }
    private val records = LinkedHashMap<ExecutionKey, Record>()
    private val tombstones = LinkedHashMap<ExecutionKey, Long>()
    private val supported = Build.VERSION.SDK_INT >= 26 && android.os.Process.is64Bit() &&
        Build.SUPPORTED_64_BIT_ABIS.contains("arm64-v8a")
    private var state = if (supported) "notInstalled" else "unsupported"
    private var version: String? = null
    private var rootfs: File? = null
    private var error: String? = if (supported) null else "unsupported_device"
    private var ledgerBroken = false
    private var installCallbacks: MutableList<(Map<String, Any?>) -> Unit>? = null

    private class Record(
        var entry: LedgerEntry,
        val request: ExecutionRequest? = null,
        val runtime: File? = null,
        val queuedAt: Long = SystemClock.elapsedRealtime(),
    ) {
        var cancel = false
        var timedOut = false
        var handle: SandboxProcessHandle? = null
        fun snapshot(): LedgerEntry = entry.copy(output = handle?.output?.snapshot() ?: entry.output)
    }

    init {
        // SDK24/25 and unsupported ABIs do not load java.nio ledger code or touch disk.
        if (supported) {
            try {
                ledger.load().forEach { records[it.key] = Record(it) }
                if (records.isNotEmpty()) ledger.save(records.values.map { it.entry })
            } catch (_: Exception) {
                ledgerBroken = true; state = "error"; error = "ledger_unavailable"
            }
        }
    }

    fun status(): Map<String, Any?> = synchronized(lock) { statusLocked() }
    private fun statusLocked(): Map<String, Any?> = linkedMapOf(
        "schemaVersion" to 1, "state" to state, "runtimeVersion" to version,
        "error" to error, "strongIsolation" to false, "networkIsolation" to false,
    )

    fun start(request: ExecutionRequest): Map<String, Any?> = synchronized(lock) {
        // Check existing identities before readiness: terminal retries survive process restart.
        records[request.key]?.let { existing ->
            // request hash includes version; restored records use a separately version-independent identity.
            if (existing.entry.identity != request.identity("v1")) throw SandboxException("execution_conflict")
            return existing.snapshot().receipt()
        }
        if (tombstones.containsKey(request.key)) return emptyEntry(request.key, "cancelled", null).receipt()
        if (ledgerBroken) throw SandboxException("storage_error")
        if (state != "ready" || rootfs == null) throw SandboxException("runtime_not_ready")
        if (records.values.count { it.entry.state == "queued" } >= 4) throw SandboxException("queue_full")
        trimLocked()
        val entry = emptyEntry(request.key, "queued", null).copy(identity = request.identity("v1"), cleanup = "pending", finishedAtMs = null)
        val record = Record(entry, request, rootfs)
        records[request.key] = record
        try { persistLocked() } catch (e: Exception) { records.remove(request.key); throw e }
        worker.execute { execute(record) }
        timer.schedule({
            synchronized(lock) {
                if (record.entry.state == "queued") finishBeforeSpawn(record, "timedOut", "queue_timeout")
            }
        }, 60, TimeUnit.SECONDS)
        entry.receipt()
    }

    fun get(key: ExecutionKey): Map<String, Any?> = synchronized(lock) {
        records[key]?.snapshot()?.receipt() ?: if (tombstones.containsKey(key)) {
            emptyEntry(key, "cancelled", null).receipt()
        } else emptyEntry(key, "unknown", "not_found").copy(cleanup = "unknown", finishedAtMs = null).receipt()
    }

    fun cancel(key: ExecutionKey): Map<String, Any?> {
        var handle: SandboxProcessHandle? = null
        val receipt = synchronized(lock) {
            val record = records[key]
            if (record == null) {
                tombstones[key] = SystemClock.elapsedRealtime()
                while (tombstones.size > 256) tombstones.remove(tombstones.keys.first())
                return@synchronized emptyEntry(key, "cancelled", null).receipt()
            }
            if (record.entry.state !in TERMINAL_STATES) {
                record.cancel = true
                if (record.entry.state == "queued") finishBeforeSpawn(record, "cancelled", null)
                else record.entry = record.entry.copy(state = "cancelling")
                handle = record.handle
            }
            record.snapshot().receipt()
        }
        handle?.cancel()
        return receipt
    }

    fun cancelSession(sessionId: String) {
        val keys = synchronized(lock) { records.keys.filter { it.sessionId == sessionId } }
        keys.forEach { cancel(it) }
    }

    fun install(callback: (Map<String, Any?>) -> Unit) {
        synchronized(lock) {
            if (!supported || ledgerBroken) { callback(statusLocked()); return }
            installCallbacks?.let { it.add(callback); return }
            // Never mutate a runtime under an executing command or invalidate its pinned rootfs.
            if (records.values.any { it.entry.state !in TERMINAL_STATES }) throw SandboxException("execution_active")
            installCallbacks = mutableListOf(callback)
            state = "installing"; error = null
        }
        installWorker.execute {
            try {
                val manifest = installer.manifest()
                if (Build.VERSION.SDK_INT < manifest.minSdk) throw SandboxException("unsupported_device")
                val installed = installer.install(manifest)
                probe(installed, listOf("/bin/sh", "-c", "printf FUFUJIII"), "FUFUJIII")
                probe(installed, listOf("/bin/sh", "-c", "python3 -c 'import sys; sys.stdout.write(\"FUFUJIII-PY\")'"), "FUFUJIII-PY")
                synchronized(lock) { rootfs = installed; version = manifest.version; state = "ready"; error = null }
            } catch (e: Exception) {
                synchronized(lock) { rootfs = null; version = null; state = "error"; error = (e as? SandboxException)?.code ?: "install_failed" }
            }
            val callbacks: List<(Map<String, Any?>) -> Unit>
            val result: Map<String, Any?>
            synchronized(lock) {
                callbacks = installCallbacks?.toList() ?: emptyList()
                installCallbacks = null
                result = statusLocked()
            }
            callbacks.forEach { callback -> try { callback(result) } catch (_: Exception) { } }
        }
    }

    private fun execute(record: Record) {
        synchronized(lock) {
            if (record.entry.state != "queued") return
            if (SystemClock.elapsedRealtime() - record.queuedAt >= 60_000) {
                finishBeforeSpawn(record, "timedOut", "queue_timeout"); return
            }
            if (ledgerBroken) { finishBeforeSpawn(record, "failed", "storage_error"); return }
            record.entry = record.entry.copy(state = "starting")
            try { persistLocked() } catch (_: Exception) { finishBeforeSpawn(record, "failed", "storage_error"); return }
        }
        val request = record.request!!
        val workspace: File
        try {
            workspace = workspace(request.key.sessionId, request.cwd)
        } catch (_: Exception) {
            synchronized(lock) { finishBeforeSpawn(record, if (record.cancel) "cancelled" else "failed", if (record.cancel) null else "invalid_cwd") }
            return
        }
        val handle: SandboxProcessHandle
        // This short lock covers the final cancellation check AND spawn publication. A cancel
        // linearizes before spawn (zero launch) or after publication (immediate launcher cancel).
        synchronized(lock) {
            if (record.cancel) { finishBeforeSpawn(record, "cancelled", null); return }
            try {
                handle = runner.start(SandboxLaunch(record.runtime!!, workspace, request.cwd, request.argv, request.timeoutMs))
            } catch (_: Exception) { finishBeforeSpawn(record, "failed", "spawn_failed"); return }
            record.handle = handle
            record.entry = record.entry.copy(state = "running", startedAtMs = System.currentTimeMillis(), cleanup = "unknown")
            persistBestEffortLocked()
        }
        val completed = CountDownLatch(1)
        val timeout = timer.schedule({
            val cancelHandle = synchronized(lock) {
                if (record.entry.state !in TERMINAL_STATES && !record.cancel) {
                    record.timedOut = true; record.handle
                } else null
            }
            cancelHandle?.cancel()
        }, request.timeoutMs, TimeUnit.MILLISECONDS)
        handle.awaitExit { code, drainFailed ->
            synchronized(lock) {
                val snapshot = handle.output.snapshot()
                record.entry = record.entry.copy(
                    state = when { record.cancel -> "cancelled"; record.timedOut -> "timedOut"; code == null -> "unknown"; else -> "exited" },
                    // This is observed launcher exit evidence; host reason is never inferred from 124/130/125.
                    exitCode = code, output = snapshot, finishedAtMs = System.currentTimeMillis(), cleanup = "unknown",
                    error = when { code == null -> "runner_wait_failed"; drainFailed -> "output_drain_failed"; else -> null },
                )
                record.handle = null
                if (code == null) { state = "error"; error = "runner_wait_failed"; rootfs = null }
                persistBestEffortLocked()
            }
            completed.countDown()
        }
        try { completed.await() } catch (_: InterruptedException) { handle.cancel(); Thread.currentThread().interrupt() }
        finally { timeout.cancel(false) }
    }

    private fun probe(runtime: File, argv: List<String>, expected: String) {
        val directory = File(base, "health-workspace")
        if (!directory.mkdirs() && !directory.isDirectory) throw SandboxException("storage_error")
        val handle = runner.start(SandboxLaunch(runtime, directory, ".", argv, 20_000))
        val completed = CountDownLatch(1)
        var code: Int? = null
        var drainFailed = false
        val expired = java.util.concurrent.atomic.AtomicBoolean(false)
        val timeout = timer.schedule({ expired.set(true); handle.cancel() }, 20, TimeUnit.SECONDS)
        handle.awaitExit { observed, failed -> code = observed; drainFailed = failed; completed.countDown() }
        try { completed.await() } finally { timeout.cancel(false) }
        val output = handle.output.snapshot()
        if (expired.get() || code != 0 || drainFailed || output.truncated || output.text != expected) {
            throw SandboxException("runtime_health_failed")
        }
    }

    private fun workspace(sessionId: String, cwd: String): File {
        val directory = File(workspaces, sessionId)
        if (Files.isSymbolicLink(directory.toPath())) throw SandboxException("invalid_workspace")
        if (!directory.mkdirs() && !directory.isDirectory) throw SandboxException("storage_error")
        val root = directory.canonicalFile.toPath()
        if (!root.startsWith(workspaces.canonicalFile.toPath())) throw SandboxException("invalid_workspace")
        var current = directory
        cwd.split('/').filter { it != "." && it.isNotEmpty() }.forEach {
            current = File(current, it)
            if (Files.isSymbolicLink(current.toPath())) throw SandboxException("invalid_cwd")
        }
        if (!current.isDirectory || !current.canonicalFile.toPath().startsWith(root)) throw SandboxException("invalid_cwd")
        return directory
    }

    private fun finishBeforeSpawn(record: Record, terminal: String, failure: String?) {
        record.entry = record.entry.copy(state = terminal, error = failure, finishedAtMs = System.currentTimeMillis(), cleanup = "complete")
        persistBestEffortLocked()
    }

    private fun trimLocked() {
        while (records.size >= 32) {
            val key = records.entries.firstOrNull { it.value.entry.state in TERMINAL_STATES }?.key
                ?: throw SandboxException("ledger_full")
            records.remove(key)
        }
    }

    private fun persistLocked() {
        try { ledger.save(records.values.map { it.snapshot() }) }
        catch (_: Exception) { ledgerBroken = true; error = "storage_error"; throw SandboxException("storage_error") }
    }

    private fun persistBestEffortLocked() {
        try { persistLocked() } catch (_: Exception) {
            // Existing processes retain their true state; new work is blocked rather than replayed.
            state = "error"
        }
    }

    private fun emptyEntry(key: ExecutionKey, state: String, error: String?) = LedgerEntry(
        key, "", state, null, OutputSnapshot("", 0, false), null,
        System.currentTimeMillis(), "complete", error,
    )

    companion object {
        @Volatile private var instance: SandboxManager? = null
        fun get(context: Context): SandboxManager = instance ?: synchronized(this) {
            instance ?: SandboxManager(context).also { instance = it }
        }
    }
}
