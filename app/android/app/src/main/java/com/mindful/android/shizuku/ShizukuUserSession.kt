package com.mindful.android.shizuku

import android.content.ComponentName
import android.content.Context
import android.content.ServiceConnection
import android.os.Binder
import android.os.Handler
import android.os.IBinder
import rikka.shizuku.Shizuku
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean

/** One explicit grant owns one non-daemon service, never a reusable arbitrary-command endpoint. */
internal class ShizukuUserSession(
    context: Context,
    uid: Int,
    private val ownerBinder: IBinder,
    private val handler: Handler,
    private val operationId: String,
    private val deadlineElapsedMs: Long,
    private val capability: String,
    execute: (() -> Unit) -> Unit,
    onComplete: (Int) -> Unit,
    onUnavailable: () -> Unit
) {
    private val stopped = AtomicBoolean(false)
    private val replied = AtomicBoolean(false)
    private val lock = Any()
    private var bindingAttempted = false
    @Volatile private var remote: IShizukuPermissionService? = null
    // Release Activity/Result closures even if upstream keeps a connection until a dead backend clears it.
    @Volatile private var dispatch: ((() -> Unit) -> Unit)? = execute
    @Volatile private var complete: ((Int) -> Unit)? = onComplete
    @Volatile private var unavailable: (() -> Unit)? = onUnavailable
    private val args = Shizuku.UserServiceArgs(ComponentName(context, ShizukuPermissionService::class.java))
        .daemon(false)
        .tag("fufujiii-self-permissions-v1-$uid-${UUID.randomUUID()}")
        .version(1)
        .processNameSuffix("fufujiii_permissions")
    private val death = IBinder.DeathRecipient { handler.post { if (!stopped.get()) unavailable?.invoke() } }
    private val callback = object : IShizukuGrantCallback.Stub() {
        override fun onComplete(id: String?, status: Int) {
            // The callback is held only by our privileged service; ordinary app UIDs are not accepted.
            val caller = Binder.getCallingUid()
            if (caller != 0 && caller != 2000) return
            if (id != operationId || stopped.get() || !replied.compareAndSet(false, true)) return
            handler.post {
                if (!stopped.get() && currentBackend()) {
                    if (status in GrantStatus.OK..GrantStatus.CANCELLED) complete?.invoke(status)
                    else complete?.invoke(GrantStatus.FAILED)
                } else if (!stopped.get()) unavailable?.invoke()
            }
        }
    }
    private val connection = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName?, service: IBinder?) {
            handler.post {
                if (stopped.get()) return@post
                if (service == null || !service.pingBinder() || !currentBackend()) {
                    unavailable?.invoke()
                    return@post
                }
                // Reject duplicate/late connections; never issue the grant twice.
                if (remote != null) return@post
                try {
                    service.linkToDeath(death, 0)
                    val api = IShizukuPermissionService.Stub.asInterface(service)
                        ?: throw ShizukuPolicy.Failure("unavailable")
                    remote = api
                    dispatch?.invoke {
                        if (!stopped.get() && currentBackend()) {
                            try { api.grant(capability, operationId, deadlineElapsedMs, callback) }
                            catch (_: Exception) { handler.post { if (!stopped.get()) unavailable?.invoke() } }
                        } else handler.post { if (!stopped.get()) unavailable?.invoke() }
                    }
                } catch (_: Exception) { unavailable?.invoke() }
            }
        }

        override fun onServiceDisconnected(name: ComponentName?) {
            handler.post { if (!stopped.get() && !replied.get()) unavailable?.invoke() }
        }
    }

    /** Worker only. Stop may race a bind; the finally branch removes any late registration. */
    fun bind() {
        synchronized(lock) {
            if (stopped.get()) return
            if (!currentBackend()) throw ShizukuPolicy.Failure("unavailable")
            bindingAttempted = true
            try { Shizuku.bindUserService(args, connection) }
            finally { if (stopped.get()) unbindLocked() }
        }
    }

    /** Immediate local invalidation; actual cancel/unbind runs outside the UI thread. */
    fun markStopped() {
        stopped.set(true)
        dispatch = null
        complete = null
        unavailable = null
    }

    fun cleanup() {
        markStopped()
        val api = remote
        try { api?.cancel(operationId) } catch (_: Exception) { }
        try { api?.asBinder()?.unlinkToDeath(death, 0) } catch (_: Exception) { }
        synchronized(lock) { unbindLocked() }
        remote = null
    }

    private fun unbindLocked() {
        if (!bindingAttempted) return
        // remove=true invokes official destroy; false removes the API's local callback bookkeeping.
        // Never issue a removal through a replacement backend for an old generation's connection.
        if (currentBackend()) {
            try { Shizuku.unbindUserService(args, connection, true) } catch (_: Exception) { }
            try { Shizuku.unbindUserService(args, connection, false) } catch (_: Exception) { }
        } else {
            // Clearing local connection holders with remove=false is safe after backend death.
            try { Shizuku.unbindUserService(args, connection, false) } catch (_: Exception) { }
        }
        bindingAttempted = false
    }

    private fun currentBackend(): Boolean = Shizuku.getBinder() === ownerBinder && ownerBinder.pingBinder()
}
