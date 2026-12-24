package com.mindful.android.shizuku

/** Pure policy. No external package, user, command or shell text comes from the channel. */
internal object ShizukuPolicy {
    const val CHANNEL = "fufujiii.shizuku.v1"
    const val MIN_BACKEND_VERSION = 13 // The trusted Context constructor requires v13.
    const val SNAPSHOT_TIMEOUT_MS = 10_000L
    const val REQUEST_TIMEOUT_MS = 45_000L
    const val GRANT_TIMEOUT_MS = 20_000L
    const val COMMAND_TIMEOUT_MS = 6_000L
    const val OUTPUT_LIMIT_BYTES = 64 * 1024 // Per stream; output is discarded, never returned.
    val capabilities = listOf("notifications", "usageAccess", "overlay", "exactAlarms")

    class Failure(val code: String) : IllegalArgumentException(code)

    data class Identity private constructor(val packageName: String, val uid: Int, val userId: Int) {
        companion object {
            /** All arguments originate from build metadata / package Context, never AIDL arguments. */
            fun fromTrustedContext(buildPackage: String, contextPackage: String, appPackage: String, uid: Int): Identity {
                val appId = uid % 100_000
                if (!buildPackage.matches(Regex("[A-Za-z][A-Za-z0-9_]*(\\.[A-Za-z][A-Za-z0-9_]*)+")) ||
                    buildPackage != contextPackage || buildPackage != appPackage ||
                    uid < 0 || appId !in 10_000..19_999) throw Failure("unavailable")
                return Identity(buildPackage, uid, uid / 100_000)
            }
        }
    }

    data class Permission(val supported: Boolean, val granted: Boolean?) {
        fun toMap(): Map<String, Any?> = mapOf("supported" to supported, "granted" to granted)
    }

    fun noArguments(arguments: Any?) {
        if (arguments != null && (arguments !is Map<*, *> || arguments.isNotEmpty())) {
            throw Failure("invalid_argument")
        }
    }

    fun selfCaller(identity: Identity, callerUid: Int, backendUid: Int): Boolean =
        callerUid == identity.uid && (backendUid == 0 || backendUid == 2000)

    fun capability(arguments: Any?): String {
        val args = arguments as? Map<*, *> ?: throw Failure("invalid_argument")
        val value = args["capability"] as? String ?: throw Failure("invalid_argument")
        if (args.keys != setOf("capability") || value !in capabilities) throw Failure("invalid_argument")
        return value
    }

    fun supported(capability: String, sdk: Int): Boolean = when (capability) {
        "notifications" -> sdk >= 33
        "usageAccess" -> sdk >= 21
        "overlay" -> sdk >= 23
        "exactAlarms" -> sdk >= 31
        else -> false
    }

    fun command(capability: String, sdk: Int, identity: Identity): List<String>? {
        if (capability !in capabilities) throw Failure("invalid_argument")
        if (!supported(capability, sdk)) return null
        val user = identity.userId.toString()
        return if (capability == "notifications") {
            listOf("/system/bin/pm", "grant", "--user", user, identity.packageName,
                "android.permission.POST_NOTIFICATIONS")
        } else {
            val op = when (capability) {
                "usageAccess" -> "GET_USAGE_STATS"
                "overlay" -> "SYSTEM_ALERT_WINDOW"
                else -> "SCHEDULE_EXACT_ALARM"
            }
            listOf("/system/bin/appops", "set", "--user", user, identity.packageName, op, "allow")
        }
    }

    fun state(alive: Boolean, managerInstalled: Boolean, version: Int?, uid: Int?, granted: Boolean?): String = when {
        !alive -> if (managerInstalled) "notRunning" else "notInstalled"
        version == null -> "error"
        version < MIN_BACKEND_VERSION -> "unsupported"
        uid == null -> "error"
        uid != 0 && uid != 2000 -> "unsupported"
        granted == null -> "error"
        granted -> "ready"
        else -> "permissionRequired"
    }

    fun outcome(permission: Permission, status: Int): String = when {
        !permission.supported -> "unsupported"
        permission.granted == true -> "granted"
        status == GrantStatus.OK -> "unconfirmed"
        status == GrantStatus.UNSUPPORTED -> "unsupported"
        else -> "failed"
    }
}

/** Internal AIDL status codes; process stdout/stderr never cross Binder. */
internal object GrantStatus {
    const val OK = 0
    const val FAILED = 1
    const val TIMEOUT = 2
    const val UNSUPPORTED = 3
    const val REJECTED = 4
    const val CANCELLED = 5
}
