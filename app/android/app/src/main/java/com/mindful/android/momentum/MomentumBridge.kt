package com.mindful.android.momentum

import android.app.Activity
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel

/** Flutter-facing facade. MainActivity owns channel registration and later wiring. */
class MomentumBridge private constructor(
    private val store: MomentumStore,
) {
    constructor(activity: Activity) : this(MomentumStore(activity))

    fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        try {
            when (call.method) {
                "getSnapshot" -> {
                    require(call.arguments == null) { "getSnapshot does not accept arguments" }
                    result.success(store.snapshot().toMap())
                }
                "createCommitment" -> {
                    result.success(store.createCommitment(MomentumRequests.create(call.arguments)).toMap())
                }
                "raisePendingVerdict" -> {
                    result.success(
                        store.raisePendingVerdict(MomentumRequests.raise(call.arguments)).toMap(),
                    )
                }
                "decideVerdict" -> {
                    result.success(store.decideVerdict(MomentumRequests.decide(call.arguments)).toMap())
                }
                "archiveCommitment" -> {
                    result.success(
                        store.archiveCommitment(MomentumRequests.archive(call.arguments)).toMap(),
                    )
                }
                else -> result.notImplemented()
            }
        } catch (e: MomentumStore.MomentumException) {
            result.error(e.code, e.code, null)
        } catch (_: MomentumStore.StorageException) {
            result.error("storage_error", "storage_error", null)
        } catch (e: IllegalArgumentException) {
            result.error("invalid_argument", e.message ?: "invalid_argument", null)
        } catch (_: Exception) {
            result.error("state_error", "state_error", null)
        }
    }

    fun dispose() = Unit
}
