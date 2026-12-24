package com.mindful.android.shizuku

import android.app.Activity
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.Process
import android.os.SystemClock
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleOwner
import com.mindful.android.BuildConfig
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel
import rikka.shizuku.Shizuku
import java.util.UUID
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.Future
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicBoolean

/** MainActivity registers this on fufujiii.shizuku.v1 and calls close() before disposing its channel. */
class ShizukuBridge(private val activity: Activity) : MethodChannel.MethodCallHandler, AutoCloseable {
    private val main = Handler(Looper.getMainLooper())
    private val context = activity.applicationContext
    private val reader = ShizukuSnapshotReader(context)
    private val gate = ShizukuOperationGate()
    // Bounded workers/queues, including when an OEM Binder transaction hangs after cancellation.
    private val worker = ThreadPoolExecutor(2, 2, 0L, TimeUnit.MILLISECONDS, ArrayBlockingQueue<Runnable>(4)) {
        task -> Thread(task, "fufujiii-shizuku-query").apply { isDaemon = true }
    }
    private val cleanupWorker = ThreadPoolExecutor(1, 1, 0L, TimeUnit.MILLISECONDS, ArrayBlockingQueue<Runnable>(8)) {
        task -> Thread(task, "fufujiii-shizuku-cleanup").apply { isDaemon = true }
    }
    private var closed = false // Main-thread confined, as are pending and all Flutter Result calls.
    private var pending: Pending? = null
    private val cleaning = AtomicBoolean(false)

    private class Pending(
        val token: ShizukuOperationGate.Token,
        val result: MethodChannel.Result,
        val binder: IBinder?,
        val binderAlive: Boolean,
        val permissionRequest: Boolean
    ) {
        var delivered = false
        var future: Future<*>? = null
        var session: ShizukuUserSession? = null
        var timeout: Runnable? = null
        var requestCode: Int? = null
        var permissionReplyHandled = false
    }

    private val receivedListener = Shizuku.OnBinderReceivedListener { invalidate() }
    private val deadListener = Shizuku.OnBinderDeadListener { invalidate() }
    private val permissionListener = Shizuku.OnRequestPermissionResultListener { requestCode, _ ->
        val p = pending
        if (p != null && p.permissionRequest && p.requestCode == requestCode &&
            !p.permissionReplyHandled && current(p)) {
            p.permissionReplyHandled = true
            snapshot(p) { finish(p, it.toMap()) } // Read current authorization, never trust the callback flag alone.
        }
    }

    init {
        // Explicit handler overloads are public in official API 13.1.5. No automatic permission request.
        Shizuku.addBinderReceivedListener(receivedListener, main)
        Shizuku.addBinderDeadListener(deadListener, main)
        Shizuku.addRequestPermissionResultListener(permissionListener, main)
    }

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        if (Looper.myLooper() != Looper.getMainLooper()) {
            main.post { onMethodCall(call, result) }
            return
        }
        if (call.method !in setOf("getSnapshot", "requestPermission", "grantPermission")) {
            result.notImplemented()
            return
        }
        try {
            val capability = if (call.method == "grantPermission") ShizukuPolicy.capability(call.arguments) else {
                ShizukuPolicy.noArguments(call.arguments)
                null
            }
            if (closed) throw ShizukuPolicy.Failure("unavailable")
            if (call.method == "grantPermission" && cleaning.get()) throw ShizukuPolicy.Failure("busy")
            if (call.method != "getSnapshot" && !resumed()) throw ShizukuPolicy.Failure("unavailable")
            val timeout = when (call.method) {
                "requestPermission" -> ShizukuPolicy.REQUEST_TIMEOUT_MS
                "grantPermission" -> ShizukuPolicy.GRANT_TIMEOUT_MS
                else -> ShizukuPolicy.SNAPSHOT_TIMEOUT_MS
            }
            val binder = Shizuku.getBinder()
            val alive = binder?.pingBinder() == true
            val p = Pending(gate.begin(now(), timeout), result, binder, alive, call.method == "requestPermission")
            pending = p
            val timeoutAction = Runnable { fail(p, "timeout") }
            p.timeout = timeoutAction
            main.postDelayed(timeoutAction, timeout)
            when (call.method) {
                "getSnapshot" -> snapshot(p) { finish(p, it.toMap()) }
                "requestPermission" -> requestPermission(p)
                else -> grant(p, capability!!)
            }
        } catch (error: ShizukuPolicy.Failure) {
            val p = pending
            if (p?.result === result) fail(p, error.code)
            else result.error(error.code, error.code, null)
        } catch (_: Exception) {
            // A failure after begin must also release the gate and finish the same result once.
            val p = pending
            if (p?.result === result) fail(p, "operation_failed")
            else result.error("operation_failed", "operation_failed", null)
        }
    }

    private fun requestPermission(p: Pending) {
        snapshot(p) { state ->
            // Unsupported, unavailable or query-unknown states are returned as observed, without a prompt.
            if (state.state != "permissionRequired") {
                finish(p, state.toMap())
                return@snapshot
            }
            val code = requestCodes.incrementAndGet()
            if (code <= 0) { fail(p, "operation_failed"); return@snapshot }
            p.requestCode = code
            submit(p) {
                val rationale = Shizuku.shouldShowRequestPermissionRationale()
                main.post {
                    if (!current(p)) return@post
                    // Official Shizuku: true means "deny and don't ask again". Never loop or re-prompt.
                    if (rationale) finish(p, state.toMap()) else if (!resumed()) fail(p, "unavailable")
                    else submit(p) {
                        if (currentWorker(p)) Shizuku.requestPermission(code)
                        else throw ShizukuPolicy.Failure("unavailable")
                    }
                }
            }
        }
    }

    private fun grant(p: Pending, capability: String) {
        snapshot(p) { state ->
            val permission = state.permissions.getValue(capability)
            when {
                !permission.supported -> grantResult(p, capability, "unsupported", state)
                permission.granted == true -> grantResult(p, capability, "alreadyGranted", state)
                state.state == "permissionRequired" -> fail(p, "permission_required")
                state.state == "unsupported" -> grantResult(p, capability, "unsupported", state)
                state.state != "ready" -> grantResult(p, capability, "unavailable", state)
                !resumed() -> fail(p, "unavailable")
                else -> {
                    val binder = state.binder ?: run { fail(p, "unavailable"); return@snapshot }
                    val identity = try {
                        ShizukuPolicy.Identity.fromTrustedContext(BuildConfig.APPLICATION_ID,
                            context.packageName, context.applicationInfo.packageName, context.applicationInfo.uid)
                    } catch (_: Exception) { fail(p, "unavailable"); return@snapshot }
                    if (identity.uid != Process.myUid()) { fail(p, "unavailable"); return@snapshot }
                    val session = ShizukuUserSession(context, identity.uid, binder, main,
                        UUID.randomUUID().toString(), p.token.deadline, capability,
                        execute = { task -> submit(p, task) },
                        onComplete = { status ->
                            if (current(p)) snapshot(p) { after ->
                                grantResult(p, capability, ShizukuPolicy.outcome(after.permissions.getValue(capability), status), after)
                            }
                        },
                        onUnavailable = { if (!p.delivered) fail(p, "unavailable") }
                    )
                    p.session = session
                    submit(p) { session.bind() }
                }
            }
        }
    }

    private fun grantResult(p: Pending, capability: String, outcome: String, snapshot: ShizukuSnapshot) {
        finish(p, mapOf("capability" to capability, "outcome" to outcome, "snapshot" to snapshot.toMap()))
    }

    private fun snapshot(p: Pending, receive: (ShizukuSnapshot) -> Unit) {
        submit(p) {
            val state = reader.read()
            main.post { if (current(p)) receive(state) }
        }
    }

    /** All official API IPC and Android permission queries run off the UI thread. */
    private fun submit(p: Pending, task: () -> Unit) {
        if (!current(p)) return
        try {
            p.future = worker.submit {
                try {
                    if (!currentWorker(p)) throw ShizukuPolicy.Failure("unavailable")
                    task()
                }
                catch (error: ShizukuPolicy.Failure) { main.post { fail(p, error.code) } }
                catch (_: Exception) { main.post { fail(p, "operation_failed") } }
            }
        } catch (_: RejectedExecutionException) { fail(p, "busy") }
    }

    private fun currentWorker(p: Pending): Boolean =
        gate.current(p.token, now()) && Shizuku.getBinder() === p.binder &&
            (p.binder?.pingBinder() == true) == p.binderAlive

    private fun current(p: Pending): Boolean {
        if (p.delivered || pending !== p) return false
        if (now() >= p.token.deadline) { fail(p, "timeout"); return false }
        if (!currentWorker(p)) { fail(p, "unavailable"); return false }
        return true
    }

    private fun finish(p: Pending, value: Any?) {
        if (!current(p)) return
        when (gate.complete(p.token, now())) {
            ShizukuOperationGate.Completion.CURRENT -> deliver(p, value, null)
            ShizukuOperationGate.Completion.EXPIRED -> deliver(p, null, "timeout")
            ShizukuOperationGate.Completion.STALE -> deliver(p, null, "unavailable")
        }
    }

    private fun fail(p: Pending, code: String) {
        if (p.delivered || pending !== p) return
        gate.complete(p.token, now())
        deliver(p, null, code)
    }

    private fun deliver(p: Pending, value: Any?, error: String?) {
        if (p.delivered) return
        p.delivered = true
        if (pending === p) pending = null
        p.timeout?.let { main.removeCallbacks(it) }
        p.future?.cancel(true)
        p.session?.let { session ->
            session.markStopped()
            cleaning.set(true)
            // Each task owns unique args; an old cleanup cannot destroy a later operation's service.
            cleanupWorker.execute { try { session.cleanup() } finally { cleaning.set(false) } }
        }
        if (error == null) p.result.success(value) else p.result.error(error, error, null)
    }

    private fun invalidate() {
        gate.invalidate()
        pending?.let { deliver(it, null, "unavailable") }
    }

    private fun resumed(): Boolean = !activity.isFinishing && !activity.isDestroyed &&
        (activity as? LifecycleOwner)?.lifecycle?.currentState?.isAtLeast(Lifecycle.State.RESUMED) == true

    override fun close() {
        if (Looper.myLooper() != Looper.getMainLooper()) { main.post { close() }; return }
        if (closed) return
        closed = true
        gate.close()
        pending?.let { deliver(it, null, "unavailable") }
        Shizuku.removeBinderReceivedListener(receivedListener)
        Shizuku.removeBinderDeadListener(deadListener)
        Shizuku.removeRequestPermissionResultListener(permissionListener)
        worker.shutdownNow()
        // Run queued cancel/destroy tasks; no waiting on UI and no indefinite executor accepting work.
        cleanupWorker.shutdown()
    }

    private fun now(): Long = SystemClock.elapsedRealtime()

    private companion object {
        // Unique across Activity recreation: old permission-dialog callbacks cannot satisfy a new call.
        val requestCodes = AtomicInteger(0x4A00)
    }
}
