package com.mindful.android.supervision

import android.Manifest
import android.app.AppOpsManager
import android.app.NotificationManager
import android.app.usage.UsageStatsManager
import android.content.ContentProvider
import android.content.ContentProviderOperation
import android.content.ContentProviderResult
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.pm.ApplicationInfo
import android.content.pm.PackageManager
import android.database.Cursor
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.ParcelFileDescriptor
import android.util.Base64
import androidx.core.app.NotificationManagerCompat
import com.mindful.android.helpers.usages.ScreenUsageHelper
import com.mindful.android.shizuku.DebugShizukuStatus
import org.json.JSONArray
import org.json.JSONObject

/** Debug source set only. ADB shell's DUMP permission is checked explicitly for ContentProvider.call. */
class DebugControlProvider : ContentProvider() {
    override fun onCreate(): Boolean {
        requireDebuggable()
        return true
    }

    override fun call(method: String, arg: String?, extras: Bundle?): Bundle {
        val app = requireDebuggable()
        // ContentProvider.call does NOT inherit query/insert's read/write permission enforcement.
        app.enforceCallingPermission(Manifest.permission.DUMP, "debug_control_permission_required")
        var requestId: String? = null
        return try {
            if (method != "execute" || (extras != null && !extras.isEmpty)) {
                throw DebugControlProtocol.Failure("invalid_request")
            }
            val request = decode(arg)
            requestId = request.requestId
            val result = synchronized(COMMAND_LOCK) { execute(app, request) }
            response(requestId, result = result)
        } catch (e: DebugControlProtocol.Failure) {
            response(requestId, error = safeCode(e.code))
        } catch (e: SupervisionStore.DraftException) {
            response(requestId, error = safeCode(e.code))
        } catch (e: DebugShizukuStatus.Failure) {
            response(requestId, error = safeCode(e.code))
        } catch (e: SupervisionStore.FeedbackException) {
            response(requestId, error = safeCode(e.code))
        } catch (_: SupervisionStore.StorageException) {
            response(requestId, error = "storage_error")
        } catch (_: IllegalArgumentException) {
            response(requestId, error = "invalid_argument")
        } catch (_: Exception) {
            response(requestId, error = "control_error")
        }
    }

    private fun requireDebuggable(): Context {
        val app = context ?: throw SecurityException("debug_control_unavailable")
        if (app.applicationInfo.flags and ApplicationInfo.FLAG_DEBUGGABLE == 0) {
            throw SecurityException("debug_control_unavailable")
        }
        return app
    }

    private fun decode(encoded: String?): DebugControlProtocol.Request {
        if (encoded == null) throw DebugControlProtocol.Failure("invalid_request")
        if (encoded.length > DebugControlProtocol.MAX_BASE64_CHARS) {
            throw DebugControlProtocol.Failure("request_too_large")
        }
        val padding = encoded.takeLast(2).count { it == '=' }
        val body = encoded.dropLast(padding)
        if (encoded.length % 4 != 0 || body.any {
                it !in 'A'..'Z' && it !in 'a'..'z' && it !in '0'..'9' && it != '+' && it != '/'
            }) throw DebugControlProtocol.Failure("invalid_request")
        val bytes = try { Base64.decode(encoded, Base64.NO_WRAP) } catch (_: Exception) {
            throw DebugControlProtocol.Failure("invalid_request")
        }
        if (Base64.encodeToString(bytes, Base64.NO_WRAP) != encoded) {
            throw DebugControlProtocol.Failure("invalid_request")
        }
        return DebugControlProtocol.parse(bytes)
    }

    private fun execute(app: Context, request: DebugControlProtocol.Request): Any {
        val args = request.arguments
        val store = SupervisionStore(app)
        return when (request.command) {
            "shizukuSnapshot" -> {
                DebugControlProtocol.exactKeys(args, emptySet())
                DebugShizukuStatus.read(app)
            }
            "snapshot" -> {
                DebugControlProtocol.exactKeys(args, emptySet())
                snapshot(app, store)
            }
            "apps" -> {
                DebugControlProtocol.exactKeys(args, emptySet())
                apps(app)
            }
            "screenUsage" -> {
                val query = DebugControlUsage.parse(args, System.currentTimeMillis())
                if (!hasUsageAccess(app)) throw DebugControlProtocol.Failure("usage_access_required")
                val manager = app.getSystemService(Context.USAGE_STATS_SERVICE) as UsageStatsManager
                val usages = ScreenUsageHelper.fetchUsageForInterval(manager, query.startMs, query.endMs)
                if (!hasUsageAccess(app)) throw DebugControlProtocol.Failure("usage_access_required")
                DebugControlUsage.render(query, usages)
            }
            "saveRules" -> {
                DebugControlProtocol.exactKeys(args, setOf("rules"))
                store.saveRules(SupervisionRules.parseRules(args["rules"]))
                snapshot(app, store)
            }
            "feedback" -> {
                val fields = setOf("operationId", "ruleId", "ruleVersion", "action")
                DebugControlProtocol.exactKeys(args, if (args.containsKey("minutes")) fields + "minutes" else fields)
                store.applyFeedback(SupervisionStore.parseFeedbackRequest(args), System.currentTimeMillis())
                snapshot(app, store)
            }
            "commitDraft" -> {
                DebugControlProtocol.exactKeys(args, setOf("operationId", "baseRules", "rules"))
                store.commitDraft(SupervisionDraft.parseRequest(args))
                snapshot(app, store)
            }
            "setEnabled" -> {
                DebugControlProtocol.exactKeys(args, setOf("enabled"))
                val enabled = args["enabled"] as? Boolean
                    ?: throw DebugControlProtocol.Failure("invalid_argument")
                setEnabled(app, store, enabled)
                snapshot(app, store)
            }
            "aiConfig.get" -> {
                DebugControlProtocol.exactKeys(args, emptySet())
                DebugControlAiConfig(app).get()
            }
            "aiConfig.set" -> DebugControlAiConfig(app).set(args)
            else -> throw DebugControlProtocol.Failure("unknown_command")
        }
    }

    private fun setEnabled(app: Context, store: SupervisionStore, enabled: Boolean) {
        if (!enabled) {
            disable(app, store)
            SupervisionService.reportError(null)
            return
        }
        val permissionError = when {
            !hasUsageAccess(app) -> "usage_access_required"
            !notificationsAllowed(app) -> "notifications_required"
            reminderChannelDisabled(app) -> "reminder_channel_disabled"
            else -> null
        }
        if (permissionError != null) {
            disable(app, store)
            throw DebugControlProtocol.Failure(permissionError)
        }
        store.setEnabled(true)
        try {
            val intent = Intent(app, SupervisionService::class.java)
            val started = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) app.startForegroundService(intent)
                else app.startService(intent)
            if (started == null) throw DebugControlProtocol.Failure("service_start_failed")
        } catch (_: Exception) {
            disable(app, store)
            SupervisionService.reportError("service_start_failed")
            throw DebugControlProtocol.Failure("service_start_failed")
        }
    }

    private fun disable(app: Context, store: SupervisionStore) {
        store.setEnabled(false)
        SupervisionService.clearObservation()
        SupervisionService.cancelReminderNotifications(app)
        app.stopService(Intent(app, SupervisionService::class.java))
    }

    /** Field-for-field equivalent of SupervisionBridge.snapshot, including actual channel permission. */
    private fun snapshot(app: Context, store: SupervisionStore): Map<String, Any?> {
        val now = System.currentTimeMillis()
        val enabled = store.enabled()
        val usage = hasUsageAccess(app)
        val notifications = notificationsAllowed(app)
        val channelDisabled = reminderChannelDisabled(app)
        val permissionError = when {
            enabled && !usage -> "usage_access_revoked"
            enabled && !notifications -> "notifications_revoked"
            enabled && channelDisabled -> "reminder_channel_disabled"
            else -> null
        }
        return mapOf(
            "schemaVersion" to 1,
            "enabled" to enabled,
            "rules" to store.rules().map(SupervisionDraft::ruleMap),
            "events" to store.events().map { mapOf("id" to it.id, "ruleId" to it.ruleId,
                "atMs" to it.atMs, "title" to it.title, "message" to it.message, "packageName" to it.packageName) },
            "ruleStates" to store.ruleStates(now).map { mapOf("ruleId" to it.ruleId,
                "ruleVersion" to it.ruleVersion, "suppressedUntilMs" to it.suppressedUntilMs, "completed" to it.completed) },
            "feedback" to store.feedback().map { mapOf("operationId" to it.operationId,
                "ruleId" to it.ruleId, "ruleVersion" to it.ruleVersion, "action" to it.action,
                "atMs" to it.atMs, "untilMs" to it.untilMs) },
            "observations" to store.observations().map { it.toMap() },
            "usageAccess" to usage,
            "notificationsAllowed" to (notifications && !channelDisabled),
            "serviceRunning" to SupervisionService.isRunning(),
            "lastObservedPackage" to SupervisionService.lastObservedPackage(),
            "lastObservedAtMs" to SupervisionService.lastObservedAtMs(),
            "error" to (SupervisionService.currentError() ?: permissionError),
        )
    }

    private fun hasUsageAccess(app: Context): Boolean {
        val ops = app.getSystemService(Context.APP_OPS_SERVICE) as AppOpsManager
        val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            ops.unsafeCheckOpNoThrow(AppOpsManager.OPSTR_GET_USAGE_STATS, android.os.Process.myUid(), app.packageName)
        } else @Suppress("DEPRECATION") ops.checkOpNoThrow(AppOpsManager.OPSTR_GET_USAGE_STATS,
            android.os.Process.myUid(), app.packageName)
        return mode == AppOpsManager.MODE_ALLOWED
    }

    private fun notificationsAllowed(app: Context): Boolean = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
        app.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED &&
            NotificationManagerCompat.from(app).areNotificationsEnabled()
    } else {
        (app.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager).areNotificationsEnabled()
    }

    private fun reminderChannelDisabled(app: Context): Boolean = Build.VERSION.SDK_INT >= Build.VERSION_CODES.O &&
        (app.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager)
            .getNotificationChannel(SupervisionService.REMINDER_CHANNEL_ID)?.importance == NotificationManager.IMPORTANCE_NONE

    private fun apps(app: Context): List<Map<String, String>> {
        val intent = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
        @Suppress("DEPRECATION")
        return app.packageManager.queryIntentActivities(intent, 0)
            .distinctBy { it.activityInfo.packageName }
            .map { mapOf("packageName" to it.activityInfo.packageName,
                "name" to it.loadLabel(app.packageManager).toString()) }
            .sortedBy { it["packageName"] }
    }

    private fun response(requestId: String?, result: Any? = null, error: String? = null): Bundle {
        fun envelope(failure: String?): JSONObject = JSONObject().put("requestId", requestId ?: JSONObject.NULL)
            .put("ok", failure == null).apply {
                if (failure == null) put("result", jsonValue(result))
                else put("error", JSONObject().put("code", failure).put("message", failure))
            }
        var bytes = envelope(error).toString().toByteArray(Charsets.UTF_8)
        if (bytes.size > DebugControlProtocol.MAX_RESPONSE_BYTES) {
            bytes = envelope("response_too_large").toString().toByteArray(Charsets.UTF_8)
        }
        return Bundle().apply { putString("result_b64", Base64.encodeToString(bytes, Base64.NO_WRAP)) }
    }

    private fun jsonValue(value: Any?): Any = when (value) {
        null -> JSONObject.NULL
        is Map<*, *> -> JSONObject().apply { value.forEach { (key, item) -> put(key as String, jsonValue(item)) } }
        is Iterable<*> -> JSONArray().apply { value.forEach { put(jsonValue(it)) } }
        else -> value
    }

    private fun safeCode(code: String): String = if (code in SAFE_CODES) code else "control_error"

    override fun query(uri: Uri, projection: Array<out String>?, selection: String?,
        selectionArgs: Array<out String>?, sortOrder: String?): Cursor? = unsupported()
    override fun getType(uri: Uri): String? = unsupported()
    override fun insert(uri: Uri, values: ContentValues?): Uri? = unsupported()
    override fun bulkInsert(uri: Uri, values: Array<out ContentValues>): Int = unsupported()
    override fun applyBatch(operations: ArrayList<ContentProviderOperation>): Array<ContentProviderResult> = unsupported()
    override fun delete(uri: Uri, selection: String?, selectionArgs: Array<out String>?): Int = unsupported()
    override fun update(uri: Uri, values: ContentValues?, selection: String?, selectionArgs: Array<out String>?): Int = unsupported()
    override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor? = unsupported()
    private fun unsupported(): Nothing = throw UnsupportedOperationException("debug_control_execute_only")

    companion object {
        private val COMMAND_LOCK = Any()
        private val SAFE_CODES = setOf("invalid_request", "invalid_argument", "request_too_large",
            "shizuku_busy", "shizuku_timeout", "shizuku_unavailable", "shizuku_wrong_thread",
            "response_too_large", "unknown_command", "invalid_config", "config_storage_error", "storage_error",
            "stale_draft", "operation_conflict", "stale_rule", "rule_disabled", "rule_expired",
            "usage_access_required", "notifications_required", "reminder_channel_disabled", "service_start_failed")
    }
}
