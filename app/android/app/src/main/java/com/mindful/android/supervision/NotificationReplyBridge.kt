package com.mindful.android.supervision

import android.content.Context
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel

/** MainActivity owns registration on fufujiii.notificationReplies.v1. No subscriptions. */
class NotificationReplyBridge internal constructor(private val store: NotificationReplyStore) : MethodChannel.MethodCallHandler {
    constructor(context: Context) : this(NotificationReplyStore(context))

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        if (call.method !in setOf("getSnapshot", "markReviewed")) {
            result.notImplemented()
            return
        }
        try {
            val snapshot = when (call.method) {
                "getSnapshot" -> {
                    if (call.arguments != null && (call.arguments !is Map<*, *> || (call.arguments as Map<*, *>).isNotEmpty())) {
                        throw NotificationReplyPolicy.Failure("invalid_argument")
                    }
                    store.getSnapshot()
                }
                else -> {
                    val args = call.arguments as? Map<*, *> ?: throw NotificationReplyPolicy.Failure("invalid_argument")
                    if (args.keys != setOf("id") || args["id"] !is String) throw NotificationReplyPolicy.Failure("invalid_argument")
                    store.markReviewed(args["id"] as String)
                }
            }
            result.success(snapshot)
        } catch (error: NotificationReplyPolicy.Failure) {
            val code = if (error.code in setOf("invalid_argument", "storage_error", "inbox_full", "operation_conflict", "not_found"))
                error.code else "storage_error"
            result.error(code, code, null)
        } catch (_: Exception) {
            result.error("storage_error", "storage_error", null)
        }
    }
}
