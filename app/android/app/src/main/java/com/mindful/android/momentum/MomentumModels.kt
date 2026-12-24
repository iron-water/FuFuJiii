package com.mindful.android.momentum

import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID

internal data class Commitment(
    val id: String,
    val title: String,
    val ruleText: String,
    val verification: String,
    val linkedRuleIds: List<String>,
    val createdAtMs: Long,
    val activatedAtMs: Long,
    val status: String,
) {
    fun toJson(): JSONObject = JSONObject()
        .put("id", id)
        .put("title", title)
        .put("ruleText", ruleText)
        .put("verification", verification)
        .put("linkedRuleIds", JSONArray().apply { linkedRuleIds.forEach(::put) })
        .put("createdAtMs", createdAtMs)
        .put("activatedAtMs", activatedAtMs)
        .put("status", status)
}

internal data class PendingVerdict(
    val id: String,
    val commitmentId: String,
    val source: String,
    val evidenceIds: List<String>,
    val createdAtMs: Long,
    val status: String,
    val decidedAtMs: Long?,
    val precedentId: String?,
) {
    fun toJson(): JSONObject = JSONObject()
        .put("id", id)
        .put("commitmentId", commitmentId)
        .put("source", source)
        .put("evidenceIds", JSONArray().apply { evidenceIds.forEach(::put) })
        .put("createdAtMs", createdAtMs)
        .put("status", status)
        .put("decidedAtMs", decidedAtMs ?: JSONObject.NULL)
        .put("precedentId", precedentId ?: JSONObject.NULL)
}

internal data class Precedent(
    val id: String,
    val commitmentId: String,
    val description: String,
    val scope: String,
    val sourceVerdictId: String,
    val createdAtMs: Long,
) {
    fun toJson(): JSONObject = JSONObject()
        .put("id", id)
        .put("commitmentId", commitmentId)
        .put("description", description)
        .put("scope", scope)
        .put("sourceVerdictId", sourceVerdictId)
        .put("createdAtMs", createdAtMs)
}

internal data class Verdict(
    val id: String,
    val pendingVerdictId: String,
    val commitmentId: String,
    val outcome: String,
    val decidedAtMs: Long,
    val precedentId: String?,
) {
    fun toJson(): JSONObject = JSONObject()
        .put("id", id)
        .put("pendingVerdictId", pendingVerdictId)
        .put("commitmentId", commitmentId)
        .put("outcome", outcome)
        .put("decidedAtMs", decidedAtMs)
        .put("precedentId", precedentId ?: JSONObject.NULL)
}

internal data class MomentumSnapshot(
    val commitments: List<Commitment>,
    val pendingVerdicts: List<PendingVerdict>,
    val precedents: List<Precedent>,
    val verdicts: List<Verdict>,
    val error: String? = null,
) {
    fun toMap(): Map<String, Any?> = mapOf(
        "schemaVersion" to 1,
        "commitments" to commitments.map { it.toMap() },
        "pendingVerdicts" to pendingVerdicts.map { it.toMap() },
        "precedents" to precedents.map { it.toMap() },
        "verdicts" to verdicts.map { it.toMap() },
        "error" to error,
    )
}

private fun Commitment.toMap(): Map<String, Any?> = mapOf(
    "id" to id,
    "title" to title,
    "ruleText" to ruleText,
    "verification" to verification,
    "linkedRuleIds" to linkedRuleIds,
    "createdAtMs" to createdAtMs,
    "activatedAtMs" to activatedAtMs,
    "status" to status,
)

private fun PendingVerdict.toMap(): Map<String, Any?> = mapOf(
    "id" to id,
    "commitmentId" to commitmentId,
    "source" to source,
    "evidenceIds" to evidenceIds,
    "createdAtMs" to createdAtMs,
    "status" to status,
    "decidedAtMs" to decidedAtMs,
    "precedentId" to precedentId,
)

private fun Precedent.toMap(): Map<String, Any?> = mapOf(
    "id" to id,
    "commitmentId" to commitmentId,
    "description" to description,
    "scope" to scope,
    "sourceVerdictId" to sourceVerdictId,
    "createdAtMs" to createdAtMs,
)

private fun Verdict.toMap(): Map<String, Any?> = mapOf(
    "id" to id,
    "pendingVerdictId" to pendingVerdictId,
    "commitmentId" to commitmentId,
    "outcome" to outcome,
    "decidedAtMs" to decidedAtMs,
    "precedentId" to precedentId,
)

internal data class CreateCommitmentRequest(
    val operationId: String,
    val title: String,
    val ruleText: String,
    val verification: String,
    val linkedRuleIds: List<String>,
) {
    fun toJson(): JSONObject = JSONObject()
        .put("operationId", operationId)
        .put("title", title)
        .put("ruleText", ruleText)
        .put("verification", verification)
        .put("linkedRuleIds", JSONArray().apply { linkedRuleIds.forEach(::put) })
}

internal data class RaisePendingVerdictRequest(
    val operationId: String,
    val commitmentId: String,
    val source: String,
    val evidenceIds: List<String>,
) {
    fun toJson(): JSONObject = JSONObject()
        .put("operationId", operationId)
        .put("commitmentId", commitmentId)
        .put("source", source)
        .put("evidenceIds", JSONArray().apply { evidenceIds.forEach(::put) })
}

internal data class DecideVerdictRequest(
    val operationId: String,
    val verdictId: String,
    val pendingVerdictId: String,
    val outcome: String,
    val precedentId: String?,
    val precedentDescription: String?,
) {
    fun toJson(): JSONObject = JSONObject()
        .put("operationId", operationId)
        .put("verdictId", verdictId)
        .put("pendingVerdictId", pendingVerdictId)
        .put("outcome", outcome)
        .put("precedentId", precedentId ?: JSONObject.NULL)
        .put("precedentDescription", precedentDescription ?: JSONObject.NULL)
}

internal data class ArchiveCommitmentRequest(
    val operationId: String,
    val commitmentId: String,
) {
    fun toJson(): JSONObject = JSONObject()
        .put("operationId", operationId)
        .put("commitmentId", commitmentId)
}

internal data class MomentumOperation(
    val operationId: String,
    val method: String,
    val argumentsJson: String,
) {
    fun toJson(): JSONObject = JSONObject()
        .put("operationId", operationId)
        .put("method", method)
        .put("arguments", JSONObject(argumentsJson))
}

internal object MomentumValidation {
    private val uuidPattern = Regex(
        "^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$",
    )

    fun uuid(value: Any?, field: String): String {
        require(value is String) { "$field must be a UUID" }
        require(uuidPattern.matches(value)) { "$field must be a UUID" }
        return UUID.fromString(value).toString()
    }

    fun text(value: Any?, field: String, maxLength: Int): String {
        require(value is String) { "$field must be a string" }
        val trimmed = value.trim()
        require(trimmed.isNotEmpty() && trimmed.length <= maxLength) {
            "$field length is invalid"
        }
        return trimmed
    }

    fun nonNegativeLong(value: Any?, field: String): Long {
        require(value is Long || value is Int || value is Short || value is Byte) {
            "$field must be a non-negative integer"
        }
        val result = (value as Number).toLong()
        require(result >= 0) { "$field must be a non-negative integer" }
        return result
    }

    fun exactKeys(value: Map<*, *>, expected: Set<String>, field: String) {
        require(value.keys.all { it is String } && value.keys == expected) {
            "$field contains unknown or missing fields"
        }
    }

    fun exactJsonKeys(value: JSONObject, expected: Set<String>, field: String) {
        val actual = value.keys().asSequence().toSet()
        require(actual == expected) { "$field contains unknown or missing fields" }
    }

    fun stringList(
        value: Any?,
        field: String,
        maxSize: Int,
        unique: Boolean = true,
        normalizeUuidValues: Boolean = false,
    ): List<String> {
        require(value is List<*>) { "$field must be a list" }
        require(value.size <= maxSize) { "$field is too long" }
        val result = value.map { item ->
            if (normalizeUuidValues) uuid(item, field) else {
                require(item is String && item.isNotBlank()) { "$field contains an invalid ID" }
                item
            }
        }
        if (unique) require(result.toSet().size == result.size) { "$field contains duplicates" }
        return result
    }

    fun jsonLong(value: JSONObject, key: String): Long {
        val raw = value.get(key)
        require(raw is Long || raw is Int || raw is Short || raw is Byte) {
            "$key must be a non-negative integer"
        }
        val result = (raw as Number).toLong()
        require(result >= 0) { "$key must be a non-negative integer" }
        return result
    }

    fun jsonString(value: JSONObject, key: String): String =
        value.get(key).let { raw ->
            require(raw is String) { "$key must be a string" }
            raw
        }

    fun nullableJsonString(value: JSONObject, key: String): String? {
        val raw = value.get(key)
        if (raw == JSONObject.NULL) return null
        require(raw is String) { "$key must be a string or null" }
        return raw
    }

    fun jsonUuid(value: JSONObject, key: String): String = uuid(jsonString(value, key), key)

    fun nullableJsonUuid(value: JSONObject, key: String): String? {
        val raw = value.get(key)
        if (raw == JSONObject.NULL) return null
        return uuid(raw, key)
    }

    fun jsonStringList(value: JSONObject, key: String, maxSize: Int, unique: Boolean = true): List<String> {
        val array = value.get(key)
        require(array is JSONArray) { "$key must be a list" }
        require(array.length() <= maxSize) { "$key is too long" }
        val result = (0 until array.length()).map { index ->
            val item = array.get(index)
            require(item is String && item.isNotBlank()) { "$key contains an invalid ID" }
            item
        }
        if (unique) require(result.toSet().size == result.size) { "$key contains duplicates" }
        return result
    }
}

internal object MomentumRequests {
    private val createKeys = setOf("operationId", "title", "ruleText", "verification", "linkedRuleIds")
    private val raiseKeys = setOf("operationId", "commitmentId", "source", "evidenceIds")
    private val decideKeys = setOf(
        "operationId",
        "verdictId",
        "pendingVerdictId",
        "outcome",
        "precedentId",
        "precedentDescription",
    )
    private val archiveKeys = setOf("operationId", "commitmentId")

    fun create(value: Any?): CreateCommitmentRequest {
        val map = map(value, "createCommitment")
        MomentumValidation.exactKeys(map, createKeys, "createCommitment")
        val operationId = MomentumValidation.uuid(map["operationId"], "operationId")
        val title = MomentumValidation.text(map["title"], "title", 120)
        val ruleText = MomentumValidation.text(map["ruleText"], "ruleText", 1000)
        val verification = map["verification"] as? String
            ?: throw IllegalArgumentException("verification must be a string")
        require(verification == "observable" || verification == "selfReport") {
            "verification is invalid"
        }
        val linkedRuleIds = MomentumValidation.stringList(
            map["linkedRuleIds"],
            "linkedRuleIds",
            20,
            normalizeUuidValues = true,
        )
        if (verification == "observable") require(linkedRuleIds.isNotEmpty()) {
            "observable commitments require a linked rule"
        }
        return CreateCommitmentRequest(operationId, title, ruleText, verification, linkedRuleIds)
    }

    fun raise(value: Any?): RaisePendingVerdictRequest {
        val map = map(value, "raisePendingVerdict")
        MomentumValidation.exactKeys(map, raiseKeys, "raisePendingVerdict")
        val operationId = MomentumValidation.uuid(map["operationId"], "operationId")
        val commitmentId = MomentumValidation.uuid(map["commitmentId"], "commitmentId")
        val source = map["source"] as? String
            ?: throw IllegalArgumentException("source must be a string")
        require(source == "observation" || source == "selfReport" || source == "manual") {
            "source is invalid"
        }
        val evidenceIds = MomentumValidation.stringList(map["evidenceIds"], "evidenceIds", 50)
        return RaisePendingVerdictRequest(operationId, commitmentId, source, evidenceIds)
    }

    fun decide(value: Any?): DecideVerdictRequest {
        val map = map(value, "decideVerdict")
        MomentumValidation.exactKeys(map, decideKeys, "decideVerdict")
        val operationId = MomentumValidation.uuid(map["operationId"], "operationId")
        val verdictId = MomentumValidation.uuid(map["verdictId"], "verdictId")
        val pendingVerdictId = MomentumValidation.uuid(map["pendingVerdictId"], "pendingVerdictId")
        val outcome = map["outcome"] as? String
            ?: throw IllegalArgumentException("outcome must be a string")
        require(outcome == "violation" || outcome == "precedent") { "outcome is invalid" }
        val precedentId = nullableUuid(map["precedentId"], "precedentId")
        val description = nullableText(map["precedentDescription"], "precedentDescription", 500)
        if (outcome == "precedent") {
            require(precedentId != null) { "precedentId is required" }
            require(description != null) { "precedentDescription is required" }
        } else {
            require(precedentId == null && description == null) {
                "precedent fields are only valid for precedent outcome"
            }
        }
        return DecideVerdictRequest(
            operationId,
            verdictId,
            pendingVerdictId,
            outcome,
            precedentId,
            description,
        )
    }

    fun archive(value: Any?): ArchiveCommitmentRequest {
        val map = map(value, "archiveCommitment")
        MomentumValidation.exactKeys(map, archiveKeys, "archiveCommitment")
        return ArchiveCommitmentRequest(
            MomentumValidation.uuid(map["operationId"], "operationId"),
            MomentumValidation.uuid(map["commitmentId"], "commitmentId"),
        )
    }

    fun create(value: JSONObject): CreateCommitmentRequest {
        MomentumValidation.exactJsonKeys(value, createKeys, "createCommitment")
        return CreateCommitmentRequest(
            MomentumValidation.jsonUuid(value, "operationId"),
            MomentumValidation.text(MomentumValidation.jsonString(value, "title"), "title", 120),
            MomentumValidation.text(MomentumValidation.jsonString(value, "ruleText"), "ruleText", 1000),
            value.get("verification").let { raw ->
                require(raw is String && (raw == "observable" || raw == "selfReport")) {
                    "verification is invalid"
                }
                raw
            },
            MomentumValidation.jsonStringList(value, "linkedRuleIds", 20).map {
                MomentumValidation.uuid(it, "linkedRuleIds")
            }.also { ids ->
                if (value.get("verification") == "observable") require(ids.isNotEmpty()) {
                    "observable commitments require a linked rule"
                }
            },
        )
    }

    fun raise(value: JSONObject): RaisePendingVerdictRequest {
        MomentumValidation.exactJsonKeys(value, raiseKeys, "raisePendingVerdict")
        val source = MomentumValidation.jsonString(value, "source")
        require(source == "observation" || source == "selfReport" || source == "manual") {
            "source is invalid"
        }
        return RaisePendingVerdictRequest(
            MomentumValidation.jsonUuid(value, "operationId"),
            MomentumValidation.jsonUuid(value, "commitmentId"),
            source,
            MomentumValidation.jsonStringList(value, "evidenceIds", 50),
        )
    }

    fun decide(value: JSONObject): DecideVerdictRequest {
        MomentumValidation.exactJsonKeys(value, decideKeys, "decideVerdict")
        val outcome = MomentumValidation.jsonString(value, "outcome")
        require(outcome == "violation" || outcome == "precedent") { "outcome is invalid" }
        val precedentId = MomentumValidation.nullableJsonUuid(value, "precedentId")
        val description = MomentumValidation.nullableJsonString(value, "precedentDescription")?.let {
            MomentumValidation.text(it, "precedentDescription", 500)
        }
        if (outcome == "precedent") {
            require(precedentId != null && description != null) { "precedent fields are required" }
        } else {
            require(precedentId == null && description == null) {
                "precedent fields are only valid for precedent outcome"
            }
        }
        return DecideVerdictRequest(
            MomentumValidation.jsonUuid(value, "operationId"),
            MomentumValidation.jsonUuid(value, "verdictId"),
            MomentumValidation.jsonUuid(value, "pendingVerdictId"),
            outcome,
            precedentId,
            description,
        )
    }

    fun archive(value: JSONObject): ArchiveCommitmentRequest {
        MomentumValidation.exactJsonKeys(value, archiveKeys, "archiveCommitment")
        return ArchiveCommitmentRequest(
            MomentumValidation.jsonUuid(value, "operationId"),
            MomentumValidation.jsonUuid(value, "commitmentId"),
        )
    }

    private fun map(value: Any?, name: String): Map<*, *> =
        value as? Map<*, *> ?: throw IllegalArgumentException("$name arguments must be a map")

    private fun nullableUuid(value: Any?, field: String): String? =
        if (value == null) null else MomentumValidation.uuid(value, field)

    private fun nullableText(value: Any?, field: String, maxLength: Int): String? =
        if (value == null) null else MomentumValidation.text(value, field, maxLength)
}
