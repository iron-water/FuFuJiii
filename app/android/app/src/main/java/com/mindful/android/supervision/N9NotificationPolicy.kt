package com.mindful.android.supervision

import java.net.URI
import java.net.URLDecoder
import java.net.URLEncoder
import java.util.UUID

/** No Android objects or user-provided display text participate in action parsing. */
internal object N9NotificationPolicy {
    const val ACTION = "com.mindful.android.supervision.NOTIFICATION_FEEDBACK"
    private const val SCHEME = "fufujiii-notification"

    data class Action(
        val ruleId: String,
        val ruleVersion: String,
        val publicationId: String,
        val operationId: String,
        val action: String,
    ) {
        val minutes: Int? get() = when (action) { "snooze" -> 10; "allow" -> 5; else -> null }
        val label: String get() = when (action) {
            "complete" -> "已完成"
            "snooze" -> "延后10分钟"
            "allow" -> "放行5分钟"
            else -> error("invalid action")
        }
        fun request() = SupervisionStore.FeedbackRequest(operationId, ruleId, ruleVersion, action, minutes)
    }

    fun actions(ruleId: String, kind: String, ruleVersion: String, publicationId: String,
                uuid: () -> String = { UUID.randomUUID().toString() }): List<Action> {
        require(validRuleId(ruleId) && isUuid(ruleVersion) && isUuid(publicationId))
        val names = when (kind) {
            "task" -> listOf("complete", "snooze")
            "avoidApp" -> listOf("allow")
            else -> throw IllegalArgumentException("invalid notification kind")
        }
        return names.map { action ->
            val operationId = uuid()
            require(isUuid(operationId))
            Action(ruleId, ruleVersion, publicationId, operationId, action)
        }.also { require(it.map { action -> action.operationId }.toSet().size == it.size) }
    }

    fun identity(owner: String, value: Action): String {
        require(validOwner(owner) && validRuleId(value.ruleId) && isUuid(value.ruleVersion) &&
            isUuid(value.publicationId) && isUuid(value.operationId) &&
            value.action in setOf("complete", "snooze", "allow"))
        return "$SCHEME://$owner/feedback/" + listOf(value.ruleId, value.ruleVersion,
            value.publicationId, value.action, value.operationId).joinToString("/") { encode(it) }
    }

    fun parse(owner: String, raw: String?): Action? = runCatching {
        require(raw != null && raw.length <= 1024 && validOwner(owner))
        val uri = URI(raw)
        require(uri.scheme == SCHEME && uri.rawAuthority == owner && uri.rawQuery == null &&
            uri.rawFragment == null && uri.rawUserInfo == null && uri.port == -1)
        val segments = uri.rawPath.split('/')
        require(segments.size == 7 && segments[0].isEmpty() && segments[1] == "feedback")
        val values = segments.drop(2).map { URLDecoder.decode(it, "UTF-8") }
        val value = Action(values[0], values[1], values[2], values[4], values[3])
        // Reject aliases, extra parameters, malformed/overlong IDs and encoded path tricks.
        require(identity(owner, value) == raw)
        value
    }.getOrNull()

    fun mutatesDirectly(apiLevel: Int) = apiLevel >= 31
    private fun validRuleId(value: String) = value.isNotBlank() && value.length <= 80
    private fun validOwner(value: String) = Regex("[A-Za-z_][A-Za-z0-9_]*(\\.[A-Za-z_][A-Za-z0-9_]*)+").matches(value)
    private fun isUuid(value: String) = runCatching {
        UUID.fromString(value).toString() == value
    }.getOrDefault(false)
    private fun encode(value: String) = URLEncoder.encode(value, "UTF-8").replace("+", "%20")
}

/** Serializes every N9 publish/check/update/cancel, not a shadow rule or persisted journal. */
internal object N9NotificationTransactions {
    private val lock = Any()
    fun <T> serialized(block: () -> T): T = synchronized(lock) { block() }

    // Notification metadata only, never rule state. NMS enqueue/cancel visibility may
    // lag a successful Binder return; don't let that stale view target a newer post.
    private data class Published(val publicationId: String, val actionable: Boolean)
    private val latest = mutableMapOf<String, Published>()

    /** Other notification interactions must not act on an obsolete NMS view. */
    fun permitsCurrentPublication(ruleId: String, publicationId: String): Boolean = serialized {
        latest[ruleId]?.let { it.actionable && it.publicationId == publicationId } ?: true
    }

    fun published(ruleId: String, publicationId: String, retainedRuleIds: Set<String>) = serialized {
        latest.keys.retainAll(retainedRuleIds)
        latest[ruleId] = Published(publicationId, true)
    }

    fun retired(ruleId: String, publicationId: String) = serialized {
        if (latest[ruleId]?.publicationId.let { it == null || it == publicationId }) {
            latest[ruleId] = Published(publicationId, false)
        }
    }

    data class Current(val publicationId: String, val ruleVersion: String, val identities: Set<String>)
    enum class Outcome { IGNORED, APPLIED, FAILED }

    interface Port {
        fun current(ruleId: String): Current?
        fun apply(request: SupervisionStore.FeedbackRequest)
        fun cancel(ruleId: String)
        fun failure(ruleId: String)
    }

    fun handle(owner: String, action: N9NotificationPolicy.Action, apiLevel: Int,
               locked: () -> Boolean, port: Port): Outcome = serialized {
        fun matches(): Boolean {
            val published = latest[action.ruleId]
            if (published != null && (!published.actionable || published.publicationId != action.publicationId)) return false
            val current = port.current(action.ruleId) ?: return false
            return current.publicationId == action.publicationId && current.ruleVersion == action.ruleVersion &&
                N9NotificationPolicy.identity(owner, action) in current.identities
        }
        try {
            if (!N9NotificationPolicy.mutatesDirectly(apiLevel) || locked() || !matches() || locked()) {
                return@serialized Outcome.IGNORED
            }
            try {
                port.apply(action.request())
            } catch (_: Exception) {
                // A failed commit may have changed SharedPreferences memory: don't turn a
                // subsequent idempotency hit into a claim that disk persistence succeeded.
                val stillCurrent = runCatching { matches() }.getOrDefault(false)
                if (latest[action.ruleId]?.publicationId.let { it == null || it == action.publicationId }) {
                    latest[action.ruleId] = Published(action.publicationId, false)
                }
                if (stillCurrent) port.failure(action.ruleId)
                return@serialized Outcome.FAILED
            }
            if (matches()) {
                latest[action.ruleId] = Published(action.publicationId, false)
                port.cancel(action.ruleId)
            }
            Outcome.APPLIED
        } catch (_: Exception) {
            // Failed keyguard/current-notification reads are not permission to write or cancel.
            Outcome.FAILED
        }
    }
}
