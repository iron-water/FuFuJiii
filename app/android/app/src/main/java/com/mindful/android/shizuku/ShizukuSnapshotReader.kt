package com.mindful.android.shizuku

import android.content.Context
import android.content.pm.PackageManager
import android.os.IBinder
import rikka.shizuku.Shizuku

internal data class ShizukuSnapshot(
    val binder: IBinder?,
    val state: String,
    val binderAlive: Boolean,
    val permissionGranted: Boolean,
    val managerInstalled: Boolean,
    val backendUid: Int?,
    val backendVersion: Int?,
    val permissions: Map<String, ShizukuPolicy.Permission>
) {
    fun toMap(): Map<String, Any?> = linkedMapOf(
        "schemaVersion" to 1,
        "state" to state,
        "binderAlive" to binderAlive,
        "permissionGranted" to permissionGranted,
        "managerInstalled" to managerInstalled,
        "backendUid" to backendUid,
        "backendVersion" to backendVersion,
        "permissions" to permissions.mapValues { it.value.toMap() }
    )
}

internal class ShizukuSnapshotReader(private val context: Context) {
    private val permissions = ShizukuPermissionReader(context)

    /** Worker-thread only. A query failure stays unknown/error; it never becomes a grant. */
    fun read(): ShizukuSnapshot {
        val binder = Shizuku.getBinder()
        val alive = binder?.pingBinder() == true
        val installed = managerInstalled()
        val version = if (alive) query { Shizuku.getVersion().takeIf { it >= 0 } } else null
        val uid = if (alive) query { Shizuku.getUid().takeIf { it >= 0 } } else null
        val granted = if (alive && version != null && version >= ShizukuPolicy.MIN_BACKEND_VERSION) {
            query { Shizuku.checkSelfPermission() == PackageManager.PERMISSION_GRANTED }
        } else null
        val result = ShizukuSnapshot(
            binder, ShizukuPolicy.state(alive, installed, version, uid, granted), alive,
            alive && granted == true, installed, uid, version, permissions.read()
        )
        if (Shizuku.getBinder() !== binder || (binder?.pingBinder() == true) != alive) {
            throw ShizukuPolicy.Failure("unavailable")
        }
        return result
    }

    @Suppress("DEPRECATION")
    private fun managerInstalled(): Boolean = try {
        context.packageManager.getPackageInfo("moe.shizuku.privileged.api", 0)
        true
    } catch (_: PackageManager.NameNotFoundException) { false }

    private fun <T> query(block: () -> T): T? = try { block() } catch (_: Exception) { null }
}
