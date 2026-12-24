package com.mindful.android.supervision

import java.util.UUID

/** Complete, normalized arguments used both by CAS and the independent idempotency log. */
internal object SupervisionDraft {
    data class Request(val operationId: String, val baseRules: List<SupervisionRules.Rule>,
        val rules: List<SupervisionRules.Rule>)

    private val ruleFields = setOf("id", "title", "kind", "packageName", "startsAtMs",
        "endsAtMs", "enabled", "cooldownMinutes")

    fun parseRequest(value: Any?): Request {
        require(value is Map<*, *>) { "arguments must be a map" }
        require(value.keys == setOf("operationId", "baseRules", "rules")) {
            "draft arguments must contain exactly operationId, baseRules and rules"
        }
        val operationId = value["operationId"] as? String
            ?: throw IllegalArgumentException("operationId must be a string")
        require(isUuid(operationId)) { "operationId must be a UUID" }
        val base = parseCompleteRules(value["baseRules"])
        val rules = parseCompleteRules(value["rules"])
        require(rules.size in 1..10) { "draft must add 1..10 rules" }
        require(rules.all { isUuid(it.id) && !it.enabled }) {
            "draft rule ids must be UUIDs and rules must be disabled"
        }
        return Request(operationId, base, rules)
    }

    private fun parseCompleteRules(value: Any?): List<SupervisionRules.Rule> {
        require(value is List<*>) { "rules must be a list" }
        require(value.all { it is Map<*, *> && it.keys == ruleFields }) {
            "draft rules must contain all rule fields and no unknown fields"
        }
        return SupervisionRules.parseRules(value)
    }

    // Used to revalidate and copy typed callers as well as encode complete log parameters.
    fun requestMap(request: Request): Map<String, Any> = mapOf(
        "operationId" to request.operationId,
        "baseRules" to request.baseRules.map(::ruleMap),
        "rules" to request.rules.map(::ruleMap),
    )

    fun ruleMap(rule: SupervisionRules.Rule): Map<String, Any> = mapOf(
        "id" to rule.id, "title" to rule.title, "kind" to rule.kind,
        "packageName" to rule.packageName, "startsAtMs" to rule.startsAtMs,
        "endsAtMs" to rule.endsAtMs, "enabled" to rule.enabled,
        "cooldownMinutes" to rule.cooldownMinutes,
    )

    private fun isUuid(value: String): Boolean = runCatching {
        UUID.fromString(value).toString().equals(value, ignoreCase = true)
    }.getOrDefault(false)
}
