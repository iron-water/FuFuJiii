package com.mindful.android.supervision

import android.app.AppOpsManager
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.Build

/** Restores only an explicitly enabled supervision session after boot or package replacement. */
class SupervisionBootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent?) {
        if (intent?.action !in setOf(Intent.ACTION_BOOT_COMPLETED, Intent.ACTION_MY_PACKAGE_REPLACED)) return
        // A boot receiver must never take down the process because preferences
        // are temporarily unwritable. The next boot/package update retries.
        try {
            val store = SupervisionStore(context)
            if (!store.enabled()) return
            val ops = context.getSystemService(Context.APP_OPS_SERVICE) as AppOpsManager
            @Suppress("DEPRECATION")
            val usageAllowed = ops.checkOpNoThrow(AppOpsManager.OPSTR_GET_USAGE_STATS,
                android.os.Process.myUid(), context.packageName) == AppOpsManager.MODE_ALLOWED
            val notifications = context.getSystemService(Context.NOTIFICATION_SERVICE) as android.app.NotificationManager
            val notificationAllowed = if (Build.VERSION.SDK_INT >= 33) {
                context.checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS) == android.content.pm.PackageManager.PERMISSION_GRANTED &&
                    notifications.areNotificationsEnabled()
            } else notifications.areNotificationsEnabled()
            if (!usageAllowed || !notificationAllowed) {
                SupervisionService.reportError(if (!usageAllowed) "usage_access_revoked" else "notifications_revoked")
                disableQuietly(store)
                return
            }
            runCatching {
                val service = Intent(context, SupervisionService::class.java)
                val started = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) context.startForegroundService(service)
                else context.startService(service)
                checkNotNull(started) { "service_start_failed" }
            }.onFailure {
                SupervisionService.reportError("service_start_failed")
                disableQuietly(store)
            }
        } catch (_: SupervisionStore.StorageException) {
            SupervisionService.reportError("storage_error")
        } catch (_: Exception) {
            SupervisionService.reportError("service_start_failed")
        }
    }

    private fun disableQuietly(store: SupervisionStore) {
        runCatching { store.setEnabled(false) }
            .onFailure { SupervisionService.reportError("storage_error") }
    }
}
