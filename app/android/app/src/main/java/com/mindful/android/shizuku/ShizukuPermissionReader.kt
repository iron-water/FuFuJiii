package com.mindful.android.shizuku

import android.Manifest
import android.app.AlarmManager
import android.app.AppOpsManager
import android.app.NotificationManager
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import android.os.Process
import android.provider.Settings

/** Read in the ordinary application process, not the privileged UserService Context. */
internal class ShizukuPermissionReader(private val context: Context) {
    fun read(): Map<String, ShizukuPolicy.Permission> = ShizukuPolicy.capabilities.associateWith { capability ->
        val granted = try {
            when (capability) {
                "notifications" -> {
                    val manager = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager
                    if (manager == null) null else {
                        val runtime = Build.VERSION.SDK_INT < 33 ||
                            context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED
                        runtime && manager.areNotificationsEnabled()
                    }
                }
                "usageAccess" -> usageAccess()
                "overlay" -> Settings.canDrawOverlays(context)
                "exactAlarms" -> if (Build.VERSION.SDK_INT < 31) true else {
                    (context.getSystemService(Context.ALARM_SERVICE) as? AlarmManager)?.canScheduleExactAlarms()
                }
                else -> null
            }
        } catch (_: Exception) { null }
        ShizukuPolicy.Permission(ShizukuPolicy.supported(capability, Build.VERSION.SDK_INT), granted)
    }

    @Suppress("DEPRECATION")
    private fun usageAccess(): Boolean? {
        val manager = context.getSystemService(Context.APP_OPS_SERVICE) as? AppOpsManager ?: return null
        return when (manager.checkOpNoThrow(AppOpsManager.OPSTR_GET_USAGE_STATS, Process.myUid(), context.packageName)) {
            AppOpsManager.MODE_ALLOWED -> true
            AppOpsManager.MODE_IGNORED, AppOpsManager.MODE_ERRORED -> false
            AppOpsManager.MODE_DEFAULT ->
                context.checkSelfPermission(Manifest.permission.PACKAGE_USAGE_STATS) == PackageManager.PERMISSION_GRANTED
            else -> null // Unknown/OEM/foreground-only mode is not proof of a usable grant.
        }
    }
}
