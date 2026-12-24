package com.mindful.android.sandbox

import android.content.Context
import android.os.Handler
import android.os.Looper
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

/** Control/ledger IO is off the UI thread and never queued behind guest execution. */
class SandboxBridge(context: Context) : MethodChannel.MethodCallHandler, AutoCloseable {
    private val app = context.applicationContext
    private val main = Handler(Looper.getMainLooper())
    private val closed = AtomicBoolean(false)
    private val worker = ThreadPoolExecutor(1, 1, 0, TimeUnit.MILLISECONDS,
        ArrayBlockingQueue<Runnable>(64)) { task ->
        Thread(task, "fufujiii-sandbox-bridge").apply { isDaemon = true }
    }
    // Confined to the control worker, including close's final cleanup.
    private val sessions = HashSet<String>()

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        val replied = AtomicBoolean(false)
        fun reply(value: Any? = null, error: String? = null, unknown: Boolean = false) {
            if (!replied.compareAndSet(false, true)) return
            main.post {
                when {
                    error != null -> result.error(error, error, null)
                    unknown -> result.notImplemented()
                    else -> result.success(value)
                }
            }
        }
        if (closed.get()) { reply(error = "bridge_closed"); return }
        try {
            worker.execute {
                if (closed.get()) { reply(error = "bridge_closed"); return@execute }
                try {
                    val manager = SandboxManager.get(app)
                    when (call.method) {
                        "getStatus" -> {
                            require(call.arguments == null)
                            reply(manager.status())
                        }
                        "installRuntime" -> {
                            require(call.arguments == null)
                            manager.install { reply(it) }
                        }
                        "startExecution" -> {
                            val request = SandboxRequests.start(call.arguments)
                            sessions.add(request.key.sessionId)
                            reply(manager.start(request))
                        }
                        "getExecution", "cancelExecution" -> {
                            val key = SandboxRequests.key(call.arguments)
                            if (call.method == "cancelExecution") {
                                sessions.add(key.sessionId)
                                reply(manager.cancel(key))
                            } else reply(manager.get(key))
                        }
                        "cancelSession" -> {
                            val session = SandboxRequests.session(call.arguments)
                            manager.cancelSession(session)
                            reply()
                        }
                        else -> reply(unknown = true)
                    }
                } catch (error: SandboxException) {
                    reply(error = error.code)
                } catch (_: IllegalArgumentException) {
                    reply(error = "invalid_arguments")
                } catch (_: Exception) {
                    reply(error = "sandbox_unavailable")
                }
            }
        } catch (_: RejectedExecutionException) {
            reply(error = if (closed.get()) "bridge_closed" else "bridge_busy")
        }
    }

    override fun close() {
        if (!closed.compareAndSet(false, true)) return
        // Do not discard queued requests: each must receive its one failure reply.
        // The final cleanup cannot be lost when the bounded request queue is full.
        Thread({
            worker.shutdown()
            while (!worker.awaitTermination(1, TimeUnit.SECONDS)) { /* finite control calls */ }
            if (sessions.isNotEmpty()) {
                val manager = SandboxManager.get(app)
                sessions.forEach { manager.cancelSession(it) }
            }
        }, "fufujiii-sandbox-bridge-close").apply { isDaemon = true; start() }
    }
}
