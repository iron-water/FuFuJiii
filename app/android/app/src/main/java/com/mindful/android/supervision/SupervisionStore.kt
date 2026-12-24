package com.mindful.android.supervision

import android.content.Context
import android.content.SharedPreferences
import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID
import java.util.WeakHashMap

/** Single persisted source of truth. Every update is one synchronous preferences commit. */
internal class SupervisionStore internal constructor(private val prefs: SharedPreferences) {
    constructor(context: Context) : this(context.applicationContext.getSharedPreferences(
        "fufujiii_supervision_v1", Context.MODE_PRIVATE
    ))

    @Throws(StorageException::class)
    fun enabled(): Boolean = synchronized(PROCESS_LOCK) { prefs.getBoolean("enabled", false) }

    @Throws(StorageException::class)
    fun setEnabled(value: Boolean) = synchronized(PROCESS_LOCK) {
        commit(prefs.edit().putBoolean("enabled", value))
    }

    fun observations(): List<SupervisionObservation> = synchronized(PROCESS_LOCK) {
        val array = try { JSONArray(prefs.getString("observations", "[]")) } catch (_: Exception) { JSONArray() }
        (0 until array.length()).mapNotNull { index ->
            runCatching {
                val o = array.getJSONObject(index)
                SupervisionObservation(o.getString("id"), o.getString("sessionId"), o.getLong("atMs"),
                    o.getLong("elapsedMs"), o.getString("kind"),
                    if (o.isNull("packageName")) null else o.getString("packageName"), o.getString("reason"))
            }.getOrNull()
        }.take(200)
    }

    /** The final stop marker may follow setEnabled(false); ordinary samples never do. */
    fun appendObservation(observation: SupervisionObservation): Boolean = synchronized(PROCESS_LOCK) {
        if (!enabled() && observation.kind != "serviceStopped") return@synchronized false
        val previous = observations()
        val duplicate = previous.firstOrNull()?.sameState(observation) == true
        if (duplicate && pendingObservationWrites[prefs] != true) return@synchronized true
        val next = JSONArray()
        if (duplicate) previous.forEach { next.put(observationJson(it)) }
        else {
            next.put(observationJson(observation))
            previous.take(199).forEach { next.put(observationJson(it)) }
        }
        // Android may update memory even when the disk commit returns false. A retry must
        // recommit that value, not mistake the in-memory duplicate for durable success.
        pendingObservationWrites[prefs] = true
        commit(prefs.edit().putString("observations", next.toString()))
        pendingObservationWrites.remove(prefs)
        true
    }

    @Throws(StorageException::class)
    fun rules(): List<SupervisionRules.Rule> = synchronized(PROCESS_LOCK) { readRulesLocked() }

    @Throws(StorageException::class)
    fun saveRules(rules: List<SupervisionRules.Rule>) = synchronized(PROCESS_LOCK) {
        val oldRules = readRulesRawLocked()
        val oldById = oldRules.associateBy { it.id }
        val oldState = stateObject()
        val oldStates = oldState.optJSONObject("rules") ?: JSONObject()
        val nextStates = JSONObject()
        rules.forEach { rule ->
            val previous = oldById[rule.id]
            val previousState = oldStates.optJSONObject(rule.id)
            val currentFingerprint = previous?.fingerprint()
            if (previous != null && currentFingerprint == rule.fingerprint() &&
                previousState?.optString("fingerprint") == currentFingerprint
            ) {
                nextStates.put(rule.id, withVersion(previousState))
            } else {
                nextStates.put(rule.id, newRuleState(rule))
            }
        }
        val state = JSONObject(oldState.toString()).put("rules", nextStates)
        val rulesJson = JSONArray().apply { rules.forEach { put(ruleJson(it)) } }
        commit(prefs.edit().putString("rules", rulesJson.toString()).putString("state", state.toString()))
    }

    /** CAS, versions and the independent success log are written by one editor under one lock. */
    fun commitDraft(value: SupervisionDraft.Request) = synchronized(PROCESS_LOCK) {
        val request = SupervisionDraft.parseRequest(SupervisionDraft.requestMap(value))
        val operations = try {
            JSONArray(prefs.getString("draftOperations", "[]") ?: "[]")
        } catch (_: Exception) { throw StorageException() }
        for (index in 0 until operations.length()) {
            val previous = try {
                draftRequestFromJson(operations.getJSONObject(index))
            } catch (_: Exception) { throw StorageException() }
            if (previous.operationId != request.operationId) continue
            if (previous != request) throw DraftException("operation_conflict")
            if (pendingDraftWrites[prefs] == true) {
                // commit(false) may have published the entire transaction in Android's memory.
                // Recommit CURRENT values, preserving any intervening feedback/service writes.
                // Never acknowledge that memory-only log as a durable success.
                commit(prefs.edit()
                    .putString("rules", prefs.getString("rules", "[]"))
                    .putString("state", prefs.getString("state", "{}"))
                    .putString("draftOperations", operations.toString()))
                pendingDraftWrites.remove(prefs)
            }
            return@synchronized
        }

        // Fail closed on corrupt persisted rules; do not use the legacy forgiving reader here.
        val currentRules = try {
            val array = JSONArray(prefs.getString("rules", "[]") ?: "[]")
            (0 until array.length()).map { ruleFromJson(array.getJSONObject(it)) }
        } catch (_: Exception) { throw StorageException() }
        if (currentRules != request.baseRules) throw DraftException("stale_draft")
        require(currentRules.size + request.rules.size <= 50) { "at most 50 rules are allowed" }
        require(request.rules.none { added -> currentRules.any { it.id == added.id } }) {
            "draft rule ids must not collide with existing rules"
        }

        // Do not call readRulesLocked/saveRules: legacy version migration also belongs in this commit.
        val root = try {
            JSONObject(prefs.getString("state", "{}") ?: "{}")
        } catch (_: Exception) { throw StorageException() }
        val states = root.optJSONObject("rules") ?: JSONObject()
        currentRules.forEach { rule ->
            val old = states.optJSONObject(rule.id)
            states.put(rule.id, if (old != null && old.optString("fingerprint") == rule.fingerprint())
                withVersion(old) else newRuleState(rule))
        }
        request.rules.forEach { states.put(it.id, newRuleState(it)) }
        root.put("rules", states)
        val nextRules = JSONArray().apply { (currentRules + request.rules).forEach { put(ruleJson(it)) } }
        val nextOperations = JSONArray().put(JSONObject(SupervisionDraft.requestMap(request)))
        for (index in 0 until minOf(operations.length(), 99)) nextOperations.put(operations.getJSONObject(index))

        pendingDraftWrites[prefs] = true
        commit(prefs.edit().putString("rules", nextRules.toString()).putString("state", root.toString())
            .putString("draftOperations", nextOperations.toString()))
        pendingDraftWrites.remove(prefs)
    }

    private fun draftRequestFromJson(value: JSONObject): SupervisionDraft.Request {
        fun rules(key: String): List<Map<String, Any>> {
            val array = value.getJSONArray(key)
            return (0 until array.length()).map { SupervisionDraft.ruleMap(ruleFromJson(array.getJSONObject(it))) }
        }
        return SupervisionDraft.parseRequest(mapOf("operationId" to value.getString("operationId"),
            "baseRules" to rules("baseRules"), "rules" to rules("rules")))
    }

    @Throws(StorageException::class)
    fun events(): List<SupervisionRules.Event> = synchronized(PROCESS_LOCK) {
        val array = try { JSONArray(prefs.getString("events", "[]")) } catch (_: Exception) { JSONArray() }
        (0 until array.length()).mapNotNull { index ->
            runCatching { eventFromJson(array.getJSONObject(index)) }.getOrNull()
        }
    }

    @Throws(StorageException::class)
    fun lastAlert(rule: SupervisionRules.Rule): Long? = synchronized(PROCESS_LOCK) {
        val obj = currentRuleStateLocked(rule) ?: return@synchronized null
        if (obj.has("lastAlert")) obj.optLong("lastAlert") else null
    }

    @Throws(StorageException::class)
    fun taskWasSent(rule: SupervisionRules.Rule): Boolean = synchronized(PROCESS_LOCK) {
        currentRuleStateLocked(rule)?.optBoolean("taskSent") == true
    }

    @Throws(StorageException::class)
    fun shouldSuppress(rule: SupervisionRules.Rule, nowMs: Long): Boolean = synchronized(PROCESS_LOCK) {
        val state = currentRuleStateLocked(rule) ?: return@synchronized false
        val feedbackState = feedbackState(state)
        if (SupervisionFeedback.isSuppressed(feedbackState, nowMs)) return@synchronized true
        val currentUntil = feedbackState.suppressedUntilMs ?: return@synchronized false
        val expired = SupervisionFeedback.clearExpired(feedbackState, nowMs)
        if (expired.suppressedUntilMs == currentUntil) return@synchronized false
        applyFeedbackState(state, expired)
        val root = stateObject()
        val states = root.optJSONObject("rules") ?: JSONObject()
        states.put(rule.id, state)
        root.put("rules", states)
        commit(prefs.edit().putString("state", root.toString()))
        false
    }

    @Throws(StorageException::class)
    fun ruleStates(nowMs: Long): List<RuleState> = synchronized(PROCESS_LOCK) {
        val rules = readRulesLocked()
        rules.mapNotNull { rule ->
            val state = currentRuleStateLocked(rule) ?: return@mapNotNull null
            val beforeExpiry = feedbackState(state)
            val afterExpiry = SupervisionFeedback.clearExpired(beforeExpiry, nowMs)
            val until = afterExpiry.suppressedUntilMs
            if (until != beforeExpiry.suppressedUntilMs) {
                applyFeedbackState(state, afterExpiry)
                persistRuleStateLocked(rule.id, state)
            }
            RuleState(rule.id, state.optString("ruleVersion"),
                if (until != null && nowMs < until) until else null, state.optBoolean("completed"))
        }
    }

    @Throws(StorageException::class)
    fun feedback(): List<Feedback> = synchronized(PROCESS_LOCK) {
        val array = try { JSONArray(prefs.getString("feedback", "[]")) } catch (_: Exception) { JSONArray() }
        (0 until array.length()).mapNotNull { index ->
            runCatching { feedbackFromJson(array.getJSONObject(index)) }.getOrNull()
        }
    }

    @Throws(StorageException::class)
    fun applyFeedback(request: FeedbackRequest, nowMs: Long) = synchronized(PROCESS_LOCK) {
        val operations = operationArray()
        for (index in 0 until operations.length()) {
            val operation = runCatching { operations.getJSONObject(index) }.getOrNull() ?: continue
            if (operation.optString("operationId") != request.operationId) continue
            if (runCatching { requestFromJson(operation.getJSONObject("request")) }.getOrNull() != request) {
                throw FeedbackException("operation_conflict")
            }
            // Android may update memory even when the disk commit returns false. A same-id/same-params
            // retry must recommit the CURRENT raw values, not mistake in-memory publication for
            // durable success; recommitting must not overwrite intervening state/feedback/observations.
            if (pendingFeedbackWrites[prefs] == true) {
                commit(prefs.edit()
                    .putString("state", prefs.getString("state", "{}") ?: "{}")
                    .putString("feedback", prefs.getString("feedback", "[]") ?: "[]")
                    .putString("feedbackOperations", prefs.getString("feedbackOperations", "[]") ?: "[]"))
                pendingFeedbackWrites.remove(prefs)
            }
            return@synchronized
        }

        val rules = readRulesLocked()
        val rule = rules.firstOrNull { it.id == request.ruleId } ?: throw FeedbackException("stale_rule")
        val state = currentRuleStateLocked(rule) ?: throw FeedbackException("stale_rule")
        if (state.optString("ruleVersion") != request.ruleVersion) throw FeedbackException("stale_rule")
        if (!rule.enabled) throw FeedbackException("rule_disabled")
        if (nowMs >= rule.endsAtMs) throw FeedbackException("rule_expired")

        val nextFeedbackState = try {
            SupervisionFeedback.transition(rule, request.action, request.minutes, nowMs, feedbackState(state))
        } catch (e: IllegalArgumentException) {
            throw FeedbackException("invalid_argument", e.message ?: "invalid feedback")
        }
        applyFeedbackState(state, nextFeedbackState)
        val untilMs = nextFeedbackState.suppressedUntilMs

        val entry = Feedback(request.operationId, rule.id, request.ruleVersion, request.action, nowMs, untilMs)
        val nextFeedback = JSONArray().put(feedbackJson(entry))
        feedback().take(99).forEach { nextFeedback.put(feedbackJson(it)) }
        val nextOperations = JSONArray().put(JSONObject()
            .put("operationId", request.operationId)
            .put("request", requestJson(request)))
        for (index in 0 until minOf(operations.length(), 99)) {
            nextOperations.put(operations.getJSONObject(index))
        }
        val root = stateObject()
        val states = root.optJSONObject("rules") ?: JSONObject()
        states.put(rule.id, state)
        root.put("rules", states)
        pendingFeedbackWrites[prefs] = true
        commit(prefs.edit()
            .putString("state", root.toString())
            .putString("feedback", nextFeedback.toString())
            .putString("feedbackOperations", nextOperations.toString()))
        pendingFeedbackWrites.remove(prefs)
    }

    @Throws(StorageException::class)
    fun markTaskSent(rule: SupervisionRules.Rule) = synchronized(PROCESS_LOCK) {
        val state = currentRuleStateLocked(rule) ?: return@synchronized
        state.put("taskSent", true)
        persistRuleStateLocked(rule.id, state)
    }

    @Throws(StorageException::class)
    fun recordAlert(rule: SupervisionRules.Rule, event: SupervisionRules.Event) = synchronized(PROCESS_LOCK) {
        val state = currentRuleStateLocked(rule) ?: return@synchronized
        state.put("lastAlert", event.atMs)
            .put("taskSent", rule.kind == "task" || state.optBoolean("taskSent"))
        val all = JSONArray().put(eventJson(event))
        events().take(99).forEach { all.put(eventJson(it)) }
        val root = stateObject()
        val states = root.optJSONObject("rules") ?: JSONObject()
        states.put(rule.id, state)
        root.put("rules", states)
        commit(prefs.edit().putString("state", root.toString()).putString("events", all.toString()))
    }

    private fun readRulesLocked(): List<SupervisionRules.Rule> {
        val rules = readRulesRawLocked()
        val root = stateObject()
        val states = root.optJSONObject("rules") ?: JSONObject()
        var changed = root.optJSONObject("rules") == null
        val validIds = rules.map { it.id }.toSet()
        states.keys().asSequence().toList().filter { it !in validIds }.forEach { states.remove(it); changed = true }
        rules.forEach { rule ->
            val old = states.optJSONObject(rule.id)
            val fingerprint = rule.fingerprint()
            if (old == null || old.optString("fingerprint") != fingerprint) {
                states.put(rule.id, newRuleState(rule)); changed = true
            } else if (!isUuid(old.optString("ruleVersion"))) {
                states.put(rule.id, withVersion(old)); changed = true
            }
        }
        if (changed) {
            root.put("rules", states)
            commit(prefs.edit().putString("state", root.toString()))
        }
        return rules
    }

    private fun readRulesRawLocked(): List<SupervisionRules.Rule> = try {
        val array = JSONArray(prefs.getString("rules", "[]"))
        (0 until array.length()).map { ruleFromJson(array.getJSONObject(it)) }
    } catch (_: Exception) { emptyList() }

    private fun currentRuleStateLocked(rule: SupervisionRules.Rule): JSONObject? {
        val current = readRulesLocked().firstOrNull { it.id == rule.id } ?: return null
        if (current.fingerprint() != rule.fingerprint()) return null
        return stateObject().optJSONObject("rules")?.optJSONObject(rule.id)
    }

    private fun persistRuleStateLocked(ruleId: String, state: JSONObject) {
        val root = stateObject()
        val states = root.optJSONObject("rules") ?: JSONObject()
        states.put(ruleId, state)
        root.put("rules", states)
        commit(prefs.edit().putString("state", root.toString()))
    }

    private fun feedbackState(value: JSONObject) = SupervisionFeedback.State(
        completed = value.optBoolean("completed"),
        suppressedUntilMs = if (value.has("suppressedUntilMs")) value.optLong("suppressedUntilMs") else null,
        taskSent = value.optBoolean("taskSent"),
    )

    private fun applyFeedbackState(target: JSONObject, value: SupervisionFeedback.State) {
        target.put("completed", value.completed).put("taskSent", value.taskSent)
        if (value.suppressedUntilMs == null) target.remove("suppressedUntilMs")
        else target.put("suppressedUntilMs", value.suppressedUntilMs)
    }

    private fun withVersion(source: JSONObject): JSONObject = JSONObject(source.toString()).apply {
        if (!isUuid(optString("ruleVersion"))) put("ruleVersion", UUID.randomUUID().toString())
    }

    private fun newRuleState(rule: SupervisionRules.Rule) = JSONObject()
        .put("fingerprint", rule.fingerprint())
        .put("ruleVersion", UUID.randomUUID().toString())
        .put("completed", false)
        .put("taskSent", false)

    private fun stateObject() = try { JSONObject(prefs.getString("state", "{}") ?: "{}") } catch (_: Exception) { JSONObject() }
    private fun operationArray() = try { JSONArray(prefs.getString("feedbackOperations", "[]") ?: "[]") } catch (_: Exception) { JSONArray() }

    private fun commit(editor: SharedPreferences.Editor) {
        try {
            if (!editor.commit()) throw StorageException()
        } catch (_: StorageException) {
            throw StorageException()
        } catch (_: Exception) {
            throw StorageException()
        }
    }

    private fun ruleJson(r: SupervisionRules.Rule) = JSONObject().put("id", r.id).put("title", r.title)
        .put("kind", r.kind).put("packageName", r.packageName).put("startsAtMs", r.startsAtMs)
        .put("endsAtMs", r.endsAtMs).put("enabled", r.enabled).put("cooldownMinutes", r.cooldownMinutes)
    private fun observationJson(o: SupervisionObservation) = JSONObject()
        .put("id", o.id).put("sessionId", o.sessionId).put("atMs", o.atMs).put("elapsedMs", o.elapsedMs)
        .put("kind", o.kind).put("packageName", o.packageName ?: JSONObject.NULL).put("reason", o.reason)
    private fun ruleFromJson(o: JSONObject) = SupervisionRules.Rule(o.getString("id"), o.getString("title"),
        o.getString("kind"), o.getString("packageName"), o.getLong("startsAtMs"), o.getLong("endsAtMs"),
        o.getBoolean("enabled"), o.getInt("cooldownMinutes"))
    private fun eventJson(e: SupervisionRules.Event) = JSONObject().put("id", e.id).put("ruleId", e.ruleId)
        .put("atMs", e.atMs).put("title", e.title).put("message", e.message).put("packageName", e.packageName)
    private fun eventFromJson(o: JSONObject) = SupervisionRules.Event(o.getString("id"), o.getString("ruleId"),
        o.getLong("atMs"), o.getString("title"), o.getString("message"), o.optString("packageName"))
    private fun feedbackJson(f: Feedback) = JSONObject().put("operationId", f.operationId).put("ruleId", f.ruleId)
        .put("ruleVersion", f.ruleVersion).put("action", f.action).put("atMs", f.atMs)
        .put("untilMs", f.untilMs ?: JSONObject.NULL)
    private fun feedbackFromJson(o: JSONObject) = Feedback(o.getString("operationId"), o.getString("ruleId"),
        o.getString("ruleVersion"), o.getString("action"), o.getLong("atMs"),
        if (o.isNull("untilMs")) null else o.getLong("untilMs"))
    private fun requestJson(r: FeedbackRequest) = JSONObject().put("operationId", r.operationId)
        .put("ruleId", r.ruleId).put("ruleVersion", r.ruleVersion).put("action", r.action)
        .put("minutes", r.minutes ?: JSONObject.NULL)
    private fun requestFromJson(o: JSONObject) = FeedbackRequest(o.getString("operationId"), o.getString("ruleId"),
        o.getString("ruleVersion"), o.getString("action"), if (o.isNull("minutes")) null else o.getInt("minutes"))

    data class RuleState(val ruleId: String, val ruleVersion: String, val suppressedUntilMs: Long?, val completed: Boolean)
    data class Feedback(val operationId: String, val ruleId: String, val ruleVersion: String,
        val action: String, val atMs: Long, val untilMs: Long?)
    data class FeedbackRequest(val operationId: String, val ruleId: String, val ruleVersion: String,
        val action: String, val minutes: Int?)

    class StorageException : RuntimeException("storage_error")
    class FeedbackException(val code: String, message: String = code) : RuntimeException(message)
    class DraftException(val code: String) : RuntimeException(code)

    companion object {
        private val PROCESS_LOCK = Any()
        private val pendingObservationWrites = WeakHashMap<SharedPreferences, Boolean>()
        private val pendingDraftWrites = WeakHashMap<SharedPreferences, Boolean>()
        private val pendingFeedbackWrites = WeakHashMap<SharedPreferences, Boolean>()
        private fun isUuid(value: String): Boolean = runCatching {
            UUID.fromString(value).toString().equals(value, ignoreCase = true)
        }.getOrDefault(false)

        fun parseFeedbackRequest(value: Any?): FeedbackRequest {
            require(value is Map<*, *>) { "arguments must be a map" }
            require(value.keys.all { it is String && it in setOf(
                "operationId", "ruleId", "ruleVersion", "action", "minutes"
            ) }) { "feedback arguments contain unknown fields" }
            fun string(key: String): String = value[key] as? String
                ?: throw IllegalArgumentException("$key must be a string")
            val operationId = string("operationId")
            require(isUuid(operationId)) { "operationId must be a UUID" }
            val ruleId = string("ruleId")
            require(ruleId.isNotBlank()) { "ruleId is invalid" }
            val ruleVersion = string("ruleVersion")
            require(ruleVersion.isNotBlank()) { "ruleVersion is invalid" }
            val action = string("action")
            require(action in setOf("complete", "snooze", "allow", "resume")) { "action is invalid" }
            val needsMinutes = action == "snooze" || action == "allow"
            val rawMinutes = value["minutes"]
            val minutes = if (needsMinutes) {
                val number = when (rawMinutes) {
                    is Byte -> rawMinutes.toLong()
                    is Short -> rawMinutes.toLong()
                    is Int -> rawMinutes.toLong()
                    is Long -> rawMinutes
                    else -> throw IllegalArgumentException("minutes must be an integer")
                }
                require(number in 1..1440) { "minutes is invalid" }
                number.toInt()
            } else {
                require(!value.containsKey("minutes")) { "minutes is not accepted for this action" }
                null
            }
            return FeedbackRequest(operationId, ruleId, ruleVersion, action, minutes)
        }

        fun newEvent(rule: SupervisionRules.Rule, now: Long, packageName: String?) = SupervisionRules.Event(
            UUID.randomUUID().toString(), rule.id, now, rule.title,
            if (rule.kind == "task") "请完成：${rule.title}" else "你正在使用设定的提醒应用：${rule.title}",
            packageName.orEmpty(),
        )
    }
}
