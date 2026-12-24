package com.mindful.android.shizuku

import android.content.Context
import android.os.Binder
import android.os.Build
import android.os.Process
import android.os.SystemClock
import android.os.IBinder
import com.mindful.android.BuildConfig
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import kotlin.system.exitProcess

/** Loaded only by official Shizuku UserService(Context), not an Android manifest Service. */
class ShizukuPermissionService(context: Context) : IShizukuPermissionService.Stub() {
    // No zero-argument fallback. An unknown package/user is a hard refusal, never user 0 by default.
    private val identity = ShizukuPolicy.Identity.fromTrustedContext(
        BuildConfig.APPLICATION_ID, context.packageName, context.applicationInfo.packageName, context.applicationInfo.uid
    )
    private val lock = Any()
    private val worker = Executors.newSingleThreadExecutor { task -> Thread(task, "fufujiii-shizuku-command") }
    private var closed = false
    private var active: Work? = null
    private val admission = ShizukuServiceAdmission()

    private data class Work(
        val id: String,
        val callback: IShizukuGrantCallback,
        val cancellation: ShizukuCommandRunner.Cancellation = ShizukuCommandRunner.Cancellation()
    )

    private fun isSelfCaller(): Boolean = ShizukuPolicy.selfCaller(identity, Binder.getCallingUid(), Process.myUid())

    override fun grant(capability: String?, operationId: String?, deadlineElapsedMs: Long, callback: IShizukuGrantCallback?) {
        if (callback == null) return
        if (!isSelfCaller()) return // Never give any caller a general root/shell endpoint.
        if (capability !in ShizukuPolicy.capabilities || !ShizukuServiceAdmission.validId(operationId)) {
            reply(callback, if (ShizukuServiceAdmission.validId(operationId)) operationId!! else "", GrantStatus.REJECTED)
            return
        }
        val work = Work(operationId!!, callback)
        synchronized(lock) {
            if (closed || !admission.admit(work.id, SystemClock.elapsedRealtime(), deadlineElapsedMs)) {
                reply(callback, work.id, GrantStatus.REJECTED)
                return
            }
            active = work
        }
        val client = callback.asBinder()
        val clientDeath = IBinder.DeathRecipient { work.cancellation.cancel() }
        try { client.linkToDeath(clientDeath, 0) } catch (_: Exception) {
            work.cancellation.cancel()
            synchronized(lock) { if (active === work) active = null }
            return
        }
        try {
            worker.execute {
                val status = try {
                    val command = ShizukuPolicy.command(capability!!, Build.VERSION.SDK_INT, identity)
                    val remaining = deadlineElapsedMs - SystemClock.elapsedRealtime()
                    when {
                        command == null -> GrantStatus.UNSUPPORTED
                        remaining <= 0 -> GrantStatus.TIMEOUT
                        else -> ShizukuCommandRunner().run(command, work.cancellation,
                            minOf(remaining, ShizukuPolicy.COMMAND_TIMEOUT_MS))
                    }
                } catch (_: Exception) { GrantStatus.FAILED }
                finally { try { client.unlinkToDeath(clientDeath, 0) } catch (_: Exception) { } }
                synchronized(lock) { if (active === work) active = null }
                reply(callback, work.id, status)
            }
        } catch (_: RejectedExecutionException) {
            synchronized(lock) { if (active === work) active = null }
            work.cancellation.cancel()
            try { client.unlinkToDeath(clientDeath, 0) } catch (_: Exception) { }
            reply(callback, work.id, GrantStatus.FAILED)
        }
    }

    override fun cancel(operationId: String?) {
        if (!isSelfCaller()) return
        synchronized(lock) {
            admission.cancel(operationId) // Tombstone even a queued grant that has not arrived yet.
            active?.takeIf { it.id == operationId }?.cancellation?.cancel()
        }
    }

    /** AIDL id 16777114 => official reserved transaction 16777115. */
    override fun destroy() {
        val caller = Binder.getCallingUid()
        if (caller != 0 && caller != 2000 && caller != identity.uid) throw SecurityException("unavailable")
        synchronized(lock) {
            closed = true
            active?.cancellation?.cancel()
        }
        worker.shutdownNow()
        exitProcess(0) // The dedicated non-daemon UserService process only.
    }

    private fun reply(callback: IShizukuGrantCallback, id: String, status: Int) {
        try { callback.onComplete(id, status) } catch (_: Exception) { }
    }
}
