package com.mindful.android.supervision

/** Pure validation and rule matching shared by the bridge and background service. */
internal object SupervisionRules {
    private val packageNamePattern = Regex("[A-Za-z_][A-Za-z0-9_]*(\\.[A-Za-z_][A-Za-z0-9_]*)+")

    fun isPackageName(value: String?): Boolean = value != null && packageNamePattern.matches(value)

    data class Rule(
        val id: String,
        val title: String,
        val kind: String,
        val packageName: String,
        val startsAtMs: Long,
        val endsAtMs: Long,
        val enabled: Boolean,
        val cooldownMinutes: Int,
    ) {
        fun fingerprint(): String = listOf(
            title, kind, packageName, startsAtMs, endsAtMs, enabled, cooldownMinutes
        ).joinToString(separator = "") { item -> item.toString().let { "${it.length}:$it" } }
    }

    data class Event(
        val id: String,
        val ruleId: String,
        val atMs: Long,
        val title: String,
        val message: String,
        val packageName: String,
    )

    fun parseRules(value: Any?): List<Rule> {
        require(value is List<*>) { "rules must be a list" }
        require(value.size <= 50) { "at most 50 rules are allowed" }
        val parsed = value.mapIndexed { index, item ->
            require(item is Map<*, *>) { "rule[$index] must be a map" }
            require(item.keys.all { it is String } && item.keys.all {
                it in setOf("id", "title", "kind", "packageName", "startsAtMs", "endsAtMs", "enabled", "cooldownMinutes")
            }) { "rule[$index] contains unknown fields" }
            fun string(key: String): String = item[key] as? String
                ?: throw IllegalArgumentException("rule[$index].$key must be a string")
            fun bool(key: String): Boolean = item[key] as? Boolean
                ?: throw IllegalArgumentException("rule[$index].$key must be a boolean")
            fun integer(key: String): Long {
                val number = item[key]
                return when (number) {
                    is Byte -> number.toLong()
                    is Short -> number.toLong()
                    is Int -> number.toLong()
                    is Long -> number
                    else -> throw IllegalArgumentException("rule[$index].$key must be an integer")
                }
            }
            val id = string("id")
            val title = string("title").trim()
            val kind = string("kind")
            val packageName = string("packageName")
            val starts = integer("startsAtMs")
            val ends = integer("endsAtMs")
            val enabled = bool("enabled")
            val cooldown = if (item.containsKey("cooldownMinutes")) integer("cooldownMinutes") else 10L
            require(id.isNotBlank() && id.length <= 80) { "rule[$index].id is invalid" }
            require(title.isNotEmpty() && title.length <= 120) { "rule[$index].title is invalid" }
            require(kind == "task" || kind == "avoidApp") { "rule[$index].kind is invalid" }
            require(kind != "avoidApp" || isPackageName(packageName)) { "rule[$index].packageName is invalid" }
            require(kind != "task" || packageName.isEmpty()) { "task packageName must be empty" }
            require(starts >= 0 && ends > starts) { "rule[$index] time range is invalid" }
            require(cooldown in 1..1440) { "rule[$index].cooldownMinutes is invalid" }
            Rule(id, title, kind, packageName, starts, ends, enabled, cooldown.toInt())
        }
        require(parsed.map { it.id }.toSet().size == parsed.size) { "rule ids must be unique" }
        return parsed
    }

    fun isActive(rule: Rule, nowMs: Long): Boolean =
        rule.enabled && nowMs >= rule.startsAtMs && nowMs < rule.endsAtMs

    fun matchesAvoidApp(rule: Rule, nowMs: Long, observedPackage: String?): Boolean =
        rule.kind == "avoidApp" && isActive(rule, nowMs) &&
            isPackageName(observedPackage) && observedPackage == rule.packageName

    fun shouldAlertAvoidApp(
        rule: Rule,
        nowMs: Long,
        observedPackage: String?,
        lastAlertAtMs: Long?,
    ): Boolean = matchesAvoidApp(rule, nowMs, observedPackage) &&
        // A wall-clock rollback must not suppress the rule until real time
        // catches up with an alert that belongs to the future.
        (lastAlertAtMs == null || lastAlertAtMs > nowMs ||
            nowMs - lastAlertAtMs >= rule.cooldownMinutes * 60_000L)
}

/** Tracks only foreground transitions observed since this process began. */
internal class ForegroundReducer(private val startedAtMs: Long) {
    enum class Kind { RESUMED, PAUSED, STOPPED, SCREEN_NON_INTERACTIVE, KEYGUARD_SHOWN }
    data class Event(val kind: Kind, val packageName: String?, val atMs: Long)
    data class State(val packageName: String?, val observedAtMs: Long?)

    private var packageName: String? = null
    private var observedAtMs: Long? = null

    fun reduce(events: Iterable<Event>?, nowMs: Long): State {
        if (events == null) clear()
        else for (event in events) {
            if (event.atMs < startedAtMs || event.atMs > nowMs) continue
            when (event.kind) {
                Kind.RESUMED -> if (SupervisionRules.isPackageName(event.packageName)) {
                    packageName = event.packageName
                    observedAtMs = event.atMs
                } else clear()
                Kind.PAUSED, Kind.STOPPED -> if (event.packageName.isNullOrBlank() || packageName == event.packageName) clear()
                Kind.SCREEN_NON_INTERACTIVE, Kind.KEYGUARD_SHOWN -> clear()
            }
        }
        return State(packageName, observedAtMs)
    }

    fun current(): State = State(packageName, observedAtMs)

    fun clear() { packageName = null; observedAtMs = null }
}

internal object ReminderNotificationPolicy {
    enum class SettingsAction { REQUEST_PERMISSION, OPEN_APP_SETTINGS, OPEN_CHANNEL_SETTINGS, NONE }

    fun channelEnabled(apiLevel: Int, channelImportance: Int?): Boolean =
        apiLevel < 26 || (channelImportance != null && channelImportance > 0)

    fun wasSuccessfullyPosted(channelEnabled: Boolean, notifyReturnedNormally: Boolean): Boolean =
        channelEnabled && notifyReturnedNormally

    fun settingsAction(
        apiLevel: Int,
        permissionGranted: Boolean,
        appNotificationsEnabled: Boolean,
        channelEnabled: Boolean,
        requestAttempts: Int,
        shouldShowRationale: Boolean,
    ): SettingsAction {
        if (apiLevel >= 33 && !permissionGranted) {
            return if (requestAttempts == 0 || shouldShowRationale) SettingsAction.REQUEST_PERMISSION
            else SettingsAction.OPEN_APP_SETTINGS
        }
        if (!appNotificationsEnabled) return SettingsAction.OPEN_APP_SETTINGS
        if (apiLevel >= 26 && !channelEnabled) return SettingsAction.OPEN_CHANNEL_SETTINGS
        return SettingsAction.NONE
    }
}
