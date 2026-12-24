package com.mindful.android.supervision

import android.Manifest
import android.app.Activity
import android.app.AppOpsManager
import android.app.NotificationManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.core.app.ActivityCompat
import androidx.core.app.NotificationManagerCompat
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel

/** Flutter-facing supervision API. MainActivity owns channel registration and calls this facade. */
class SupervisionBridge(private val activity: Activity) {
    private val store = SupervisionStore(activity)

    fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        try {
            when (call.method) {
                "getSnapshot" -> result.success(snapshot())
                "saveRules" -> {
                    val args = call.arguments as? Map<*, *> ?: error("arguments must be a map")
                    val rules = SupervisionRules.parseRules(args["rules"])
                    store.saveRules(rules)
                    result.success(snapshot())
                }
                "applyFeedback" -> {
                    val request = SupervisionStore.parseFeedbackRequest(call.arguments)
                    store.applyFeedback(request, System.currentTimeMillis())
                    result.success(snapshot())
                }
                "commitDraft" -> {
                    val request = SupervisionDraft.parseRequest(call.arguments)
                    store.commitDraft(request)
                    result.success(snapshot())
                }
                "setEnabled" -> {
                    val args = call.arguments as? Map<*, *> ?: error("arguments must be a map")
                    val enabled = args["enabled"] as? Boolean ?: error("enabled must be a boolean")
                    if (enabled) {
                        if (!hasUsageAccess()) throw IllegalStateException("usage_access_required")
                        if (!reminderNotificationsAllowed()) throw IllegalStateException(
                            if (notificationsAllowed()) "reminder_channel_disabled" else "notifications_required"
                        )
                        store.setEnabled(true)
                        try {
                            val started = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                                activity.startForegroundService(Intent(activity, SupervisionService::class.java))
                            } else activity.startService(Intent(activity, SupervisionService::class.java))
                            checkNotNull(started) { "service_start_failed" }
                        } catch (e: Exception) {
                            store.setEnabled(false)
                            SupervisionService.reportError("service_start_failed")
                            SupervisionService.clearObservation()
                            throw e
                        }
                    } else {
                        store.setEnabled(false)
                        SupervisionService.reportError(null)
                        SupervisionService.cancelReminderNotifications(activity)
                        activity.stopService(Intent(activity, SupervisionService::class.java))
                        SupervisionService.clearObservation()
                    }
                    result.success(snapshot())
                }
                "openUsageAccess" -> {
                    activity.startActivity(Intent(Settings.ACTION_USAGE_ACCESS_SETTINGS))
                    result.success(null)
                }
                "requestNotifications" -> {
                    requestOrOpenNotificationSettings()
                    result.success(null)
                }
                else -> result.notImplemented()
            }
        } catch (e: SupervisionStore.DraftException) {
            result.error(e.code, e.message, null)
        } catch (e: SupervisionStore.FeedbackException) {
            result.error(e.code, e.message, null)
        } catch (_: SupervisionStore.StorageException) {
            result.error("storage_error", "storage_error", null)
        } catch (e: IllegalArgumentException) {
            result.error("invalid_argument", e.message, null)
        } catch (e: IllegalStateException) {
            val code = e.message?.takeIf { it in setOf(
                "usage_access_required",
                "notifications_required",
                "reminder_channel_disabled",
                "service_start_failed",
            ) } ?: "state_error"
            result.error(code, e.message, null)
        } catch (e: Exception) {
            result.error("supervision_error", e.message, null)
        }
    }

    fun dispose() = Unit

    private fun snapshot(): Map<String, Any?> {
        val now = System.currentTimeMillis()
        return mapOf(
        "schemaVersion" to 1,
        "enabled" to store.enabled(),
        "rules" to store.rules().map { r -> mapOf("id" to r.id, "title" to r.title, "kind" to r.kind,
            "packageName" to r.packageName, "startsAtMs" to r.startsAtMs, "endsAtMs" to r.endsAtMs,
            "enabled" to r.enabled, "cooldownMinutes" to r.cooldownMinutes) },
        "events" to store.events().map { e -> mapOf("id" to e.id, "ruleId" to e.ruleId, "atMs" to e.atMs,
            "title" to e.title, "message" to e.message, "packageName" to e.packageName) },
        "ruleStates" to store.ruleStates(now).map { state -> mapOf("ruleId" to state.ruleId,
            "ruleVersion" to state.ruleVersion, "suppressedUntilMs" to state.suppressedUntilMs,
            "completed" to state.completed) },
        "feedback" to store.feedback().map { feedback -> mapOf("operationId" to feedback.operationId,
            "ruleId" to feedback.ruleId, "ruleVersion" to feedback.ruleVersion, "action" to feedback.action,
            "atMs" to feedback.atMs, "untilMs" to feedback.untilMs) },
        "observations" to store.observations().map { it.toMap() },
        "usageAccess" to hasUsageAccess(),
        "notificationsAllowed" to reminderNotificationsAllowed(),
        "serviceRunning" to SupervisionService.isRunning(),
        "lastObservedPackage" to SupervisionService.lastObservedPackage(),
        "lastObservedAtMs" to SupervisionService.lastObservedAtMs(),
        "error" to (SupervisionService.currentError() ?: permissionError()),
        )
    }

    private fun hasUsageAccess(): Boolean {
        val ops = activity.getSystemService(Context.APP_OPS_SERVICE) as AppOpsManager
        val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            ops.unsafeCheckOpNoThrow(AppOpsManager.OPSTR_GET_USAGE_STATS, android.os.Process.myUid(), activity.packageName)
        } else @Suppress("DEPRECATION") ops.checkOpNoThrow(AppOpsManager.OPSTR_GET_USAGE_STATS,
            android.os.Process.myUid(), activity.packageName)
        return mode == AppOpsManager.MODE_ALLOWED
    }

    private fun notificationsAllowed(): Boolean = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
        activity.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED &&
            NotificationManagerCompat.from(activity).areNotificationsEnabled()
    } else {
        (activity.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager).areNotificationsEnabled()
    }

    private fun reminderNotificationsAllowed(): Boolean = notificationsAllowed() &&
        !reminderChannelDisabled()

    private fun reminderChannelDisabled(): Boolean = Build.VERSION.SDK_INT >= Build.VERSION_CODES.O &&
        (activity.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager)
            .getNotificationChannel(SupervisionService.REMINDER_CHANNEL_ID)?.importance == NotificationManager.IMPORTANCE_NONE

    private fun requestOrOpenNotificationSettings() {
        val permissionGranted = Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU ||
            activity.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED
        val prefs = activity.getSharedPreferences("fufujiii_supervision_v1", Context.MODE_PRIVATE)
        val attempts = prefs.getInt("notificationPermissionRequests", 0)
        val rationale = Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && !permissionGranted &&
            ActivityCompat.shouldShowRequestPermissionRationale(activity, Manifest.permission.POST_NOTIFICATIONS)
        when (ReminderNotificationPolicy.settingsAction(Build.VERSION.SDK_INT, permissionGranted,
            notificationsAllowed(), !reminderChannelDisabled(), attempts, rationale)) {
            ReminderNotificationPolicy.SettingsAction.REQUEST_PERMISSION -> {
                prefs.edit().putInt("notificationPermissionRequests", attempts + 1).apply()
                ActivityCompat.requestPermissions(activity, arrayOf(Manifest.permission.POST_NOTIFICATIONS), NOTIFICATION_REQUEST)
            }
            ReminderNotificationPolicy.SettingsAction.OPEN_APP_SETTINGS -> openAppNotificationSettings()
            ReminderNotificationPolicy.SettingsAction.OPEN_CHANNEL_SETTINGS -> activity.startActivity(
                Intent(Settings.ACTION_CHANNEL_NOTIFICATION_SETTINGS)
                    .putExtra(Settings.EXTRA_APP_PACKAGE, activity.packageName)
                    .putExtra(Settings.EXTRA_CHANNEL_ID, SupervisionService.REMINDER_CHANNEL_ID)
            )
            ReminderNotificationPolicy.SettingsAction.NONE -> Unit
        }
    }

    private fun openAppNotificationSettings() {
        val intent = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS).putExtra(Settings.EXTRA_APP_PACKAGE, activity.packageName)
        } else {
            Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS).setData(Uri.parse("package:${activity.packageName}"))
        }
        activity.startActivity(intent)
    }

    private fun permissionError(): String? = when {
        store.enabled() && !hasUsageAccess() -> "usage_access_revoked"
        store.enabled() && !notificationsAllowed() -> "notifications_revoked"
        store.enabled() && reminderChannelDisabled() -> "reminder_channel_disabled"
        else -> null
    }

    companion object { private const val NOTIFICATION_REQUEST = 4801 }
}
