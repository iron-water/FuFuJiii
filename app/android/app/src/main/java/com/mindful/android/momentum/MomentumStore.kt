package com.mindful.android.momentum

import android.content.Context
import android.content.SharedPreferences
import org.json.JSONArray
import org.json.JSONObject
import java.util.WeakHashMap
import java.util.UUID

/** Local source of truth for Momentum. Every mutation writes all collections in one commit. */
internal class MomentumStore internal constructor(
    private val prefs: SharedPreferences,
    private val nowMs: () -> Long = { System.currentTimeMillis() },
) {
    constructor(context: Context) : this(
        context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE),
    )

    fun snapshot(): MomentumSnapshot = synchronized(PROCESS_LOCK) {
        readStateLocked().snapshot()
    }

    fun createCommitment(request: CreateCommitmentRequest): MomentumSnapshot =
        synchronized(PROCESS_LOCK) {
            val current = readStateLocked()
            existingResultLocked(current, "createCommitment", request.operationId, request.toJson())
                ?.let { return@synchronized it }
            if (current.pendingVerdicts.any { it.status == "pending" }) {
                throw MomentumException("pending_verdict")
            }
            require(current.commitments.size < MAX_COMMITMENTS) {
                "at most 50 commitments are allowed"
            }
            val createdAt = nonNegativeNow()
            val commitment = Commitment(
                id = UUID.randomUUID().toString(),
                title = request.title,
                ruleText = request.ruleText,
                verification = request.verification,
                linkedRuleIds = request.linkedRuleIds,
                createdAtMs = createdAt,
                activatedAtMs = createdAt,
                status = "active",
            )
            val next = current.copy(commitments = listOf(commitment) + current.commitments)
            persistLocked(next, operation("createCommitment", request.operationId, request.toJson()))
            next.snapshot()
        }

    fun raisePendingVerdict(request: RaisePendingVerdictRequest): MomentumSnapshot =
        synchronized(PROCESS_LOCK) {
            val current = readStateLocked()
            existingResultLocked(current, "raisePendingVerdict", request.operationId, request.toJson())
                ?.let { return@synchronized it }
            val commitment = current.commitments.firstOrNull { it.id == request.commitmentId }
                ?: throw MomentumException("not_found")
            if (commitment.status != "active") throw MomentumException("stale_commitment")
            if (current.pendingVerdicts.any {
                    it.commitmentId == request.commitmentId && it.status == "pending"
                }
            ) {
                throw MomentumException("pending_verdict")
            }
            if (current.precedents.any {
                    it.commitmentId == request.commitmentId &&
                        current.commitments.any { item ->
                            item.id == it.commitmentId && item.status == "active"
                        }
                }
            ) {
                throw MomentumException("precedent_applies")
            }
            val pending = PendingVerdict(
                id = UUID.randomUUID().toString(),
                commitmentId = commitment.id,
                source = request.source,
                evidenceIds = request.evidenceIds,
                createdAtMs = nonNegativeNow(),
                status = "pending",
                decidedAtMs = null,
                precedentId = null,
            )
            val next = current.copy(
                pendingVerdicts = (listOf(pending) + current.pendingVerdicts).take(MAX_HISTORY),
            )
            persistLocked(
                next,
                operation("raisePendingVerdict", request.operationId, request.toJson()),
            )
            next.snapshot()
        }

    fun decideVerdict(request: DecideVerdictRequest): MomentumSnapshot =
        synchronized(PROCESS_LOCK) {
            val current = readStateLocked()
            existingResultLocked(current, "decideVerdict", request.operationId, request.toJson())
                ?.let { return@synchronized it }
            val pending = current.pendingVerdicts.firstOrNull { it.id == request.pendingVerdictId }
                ?: throw MomentumException("stale_verdict")
            if (pending.status != "pending") throw MomentumException("stale_verdict")
            if (current.verdicts.any { it.id == request.verdictId }) {
                throw MomentumException("state_error")
            }
            if (request.precedentId != null &&
                current.precedents.any { it.id == request.precedentId }
            ) {
                throw MomentumException("state_error")
            }
            val decidedAt = nonNegativeNow()
            val updatedPending = pending.copy(
                status = request.outcome,
                decidedAtMs = decidedAt,
                precedentId = request.precedentId,
            )
            val pendingVerdicts = current.pendingVerdicts.map {
                if (it.id == pending.id) updatedPending else it
            }
            val verdict = Verdict(
                id = request.verdictId,
                pendingVerdictId = pending.id,
                commitmentId = pending.commitmentId,
                outcome = request.outcome,
                decidedAtMs = decidedAt,
                precedentId = request.precedentId,
            )
            val commitments = if (request.outcome == "violation") {
                current.commitments.map {
                    if (it.id == pending.commitmentId) it.copy(status = "archived") else it
                }
            } else {
                current.commitments
            }
            val precedents = if (request.outcome == "precedent") {
                listOf(
                    Precedent(
                        id = checkNotNull(request.precedentId),
                        commitmentId = pending.commitmentId,
                        description = checkNotNull(request.precedentDescription),
                        scope = "commitment",
                        sourceVerdictId = verdict.id,
                        createdAtMs = decidedAt,
                    ),
                ) + current.precedents
            } else {
                current.precedents
            }
            val next = current.copy(
                commitments = commitments,
                pendingVerdicts = pendingVerdicts,
                precedents = precedents,
                verdicts = (listOf(verdict) + current.verdicts).take(MAX_HISTORY),
            )
            persistLocked(next, operation("decideVerdict", request.operationId, request.toJson()))
            next.snapshot()
        }

    fun archiveCommitment(request: ArchiveCommitmentRequest): MomentumSnapshot =
        synchronized(PROCESS_LOCK) {
            val current = readStateLocked()
            existingResultLocked(current, "archiveCommitment", request.operationId, request.toJson())
                ?.let { return@synchronized it }
            val commitment = current.commitments.firstOrNull { it.id == request.commitmentId }
                ?: throw MomentumException("not_found")
            if (commitment.status != "active") throw MomentumException("stale_commitment")
            if (current.pendingVerdicts.any {
                    it.commitmentId == request.commitmentId && it.status == "pending"
                }
            ) {
                throw MomentumException("pending_verdict")
            }
            val next = current.copy(
                commitments = current.commitments.map {
                    if (it.id == commitment.id) it.copy(status = "archived") else it
                },
            )
            persistLocked(next, operation("archiveCommitment", request.operationId, request.toJson()))
            next.snapshot()
        }

    private fun existingResultLocked(
        current: MomentumState,
        method: String,
        operationId: String,
        arguments: JSONObject,
    ): MomentumSnapshot? {
        val existing = current.operations.firstOrNull { it.operationId == operationId }
            ?: return null
        if (existing.method != method || existing.argumentsJson != arguments.toString()) {
            throw MomentumException("operation_conflict")
        }
        if (pendingWrites[prefs] == true) {
            recommitCurrentLocked()
            pendingWrites.remove(prefs)
            return readStateLocked().snapshot()
        }
        return current.snapshot()
    }

    private fun operation(method: String, operationId: String, arguments: JSONObject): MomentumOperation =
        MomentumOperation(operationId, method, arguments.toString())

    private fun persistLocked(next: MomentumState, operation: MomentumOperation) {
        val operations = (listOf(operation) + next.operations).take(MAX_OPERATIONS)
        val state = next.copy(operations = operations)
        pendingWrites[prefs] = true
        try {
            commitStateLocked(state)
            pendingWrites.remove(prefs)
        } catch (_: Exception) {
            // Keep the marker: Android may have published the values in memory even when
            // commit() returned false or threw. A same-operation retry must recommit them.
            throw StorageException()
        }
    }

    private fun commitStateLocked(state: MomentumState) {
        val editor = prefs.edit()
            .putString(KEY_COMMITMENTS, jsonArray(state.commitments.map { it.toJson() }).toString())
            .putString(KEY_PENDING, jsonArray(state.pendingVerdicts.map { it.toJson() }).toString())
            .putString(KEY_PRECEDENTS, jsonArray(state.precedents.map { it.toJson() }).toString())
            .putString(KEY_VERDICTS, jsonArray(state.verdicts.map { it.toJson() }).toString())
            .putString(KEY_OPERATIONS, jsonArray(state.operations.map { it.toJson() }).toString())
        if (!editor.commit()) throw StorageException()
    }

    private fun recommitCurrentLocked() {
        val editor = prefs.edit()
            .putString(KEY_COMMITMENTS, rawString(KEY_COMMITMENTS, "[]"))
            .putString(KEY_PENDING, rawString(KEY_PENDING, "[]"))
            .putString(KEY_PRECEDENTS, rawString(KEY_PRECEDENTS, "[]"))
            .putString(KEY_VERDICTS, rawString(KEY_VERDICTS, "[]"))
            .putString(KEY_OPERATIONS, rawString(KEY_OPERATIONS, "[]"))
        if (!editor.commit()) throw StorageException()
    }

    private fun readStateLocked(): MomentumState {
        try {
            val commitments = readCommitments()
            val pending = readPendingVerdicts()
            val precedents = readPrecedents()
            val verdicts = readVerdicts()
            val operations = readOperations()
            require(commitments.size <= MAX_COMMITMENTS)
            require(pending.size <= MAX_HISTORY && verdicts.size <= MAX_HISTORY)
            require(operations.size <= MAX_OPERATIONS)
            require(commitments.map { it.id }.toSet().size == commitments.size)
            require(pending.map { it.id }.toSet().size == pending.size)
            require(precedents.map { it.id }.toSet().size == precedents.size)
            require(verdicts.map { it.id }.toSet().size == verdicts.size)
            require(verdicts.map { it.pendingVerdictId }.toSet().size == verdicts.size)
            require(operations.map { it.operationId }.toSet().size == operations.size)
            val commitmentIds = commitments.map { it.id }.toSet()
            val pendingById = pending.associateBy { it.id }
            val verdictIds = verdicts.map { it.id }.toSet()
            require(pending.all { it.commitmentId in commitmentIds })
            require(precedents.all {
                it.commitmentId in commitmentIds && it.sourceVerdictId in verdictIds
            })
            require(verdicts.all {
                it.commitmentId in commitmentIds &&
                    pendingById[it.pendingVerdictId]?.commitmentId == it.commitmentId
            })
            return MomentumState(commitments, pending, precedents, verdicts, operations)
        } catch (_: StorageException) {
            throw StorageException()
        } catch (_: Exception) {
            throw StorageException()
        }
    }

    private fun readCommitments(): List<Commitment> = readArray(KEY_COMMITMENTS) { value ->
        MomentumValidation.exactJsonKeys(
            value,
            setOf(
                "id",
                "title",
                "ruleText",
                "verification",
                "linkedRuleIds",
                "createdAtMs",
                "activatedAtMs",
                "status",
            ),
            "commitment",
        )
        val id = MomentumValidation.jsonUuid(value, "id")
        val title = MomentumValidation.text(MomentumValidation.jsonString(value, "title"), "title", 120)
        val ruleText = MomentumValidation.text(
            MomentumValidation.jsonString(value, "ruleText"),
            "ruleText",
            1000,
        )
        val verification = MomentumValidation.jsonString(value, "verification")
        require(verification == "observable" || verification == "selfReport")
        val linked = MomentumValidation.jsonStringList(value, "linkedRuleIds", 20)
            .map { MomentumValidation.uuid(it, "linkedRuleIds") }
        require(linked.toSet().size == linked.size)
        if (verification == "observable") require(linked.isNotEmpty())
        val status = MomentumValidation.jsonString(value, "status")
        require(status == "active" || status == "archived")
        Commitment(
            id,
            title,
            ruleText,
            verification,
            linked,
            MomentumValidation.jsonLong(value, "createdAtMs"),
            MomentumValidation.jsonLong(value, "activatedAtMs"),
            status,
        )
    }

    private fun readPendingVerdicts(): List<PendingVerdict> = readArray(KEY_PENDING) { value ->
        MomentumValidation.exactJsonKeys(
            value,
            setOf(
                "id",
                "commitmentId",
                "source",
                "evidenceIds",
                "createdAtMs",
                "status",
                "decidedAtMs",
                "precedentId",
            ),
            "pendingVerdict",
        )
        val status = MomentumValidation.jsonString(value, "status")
        require(status == "pending" || status == "violation" || status == "precedent")
        val decidedAt = value.get("decidedAtMs").let {
            if (it == JSONObject.NULL) null else {
                require(it is Long || it is Int || it is Short || it is Byte)
                val result = (it as Number).toLong()
                require(result >= 0)
                result
            }
        }
        val precedentId = MomentumValidation.nullableJsonUuid(value, "precedentId")
        if (status == "pending") require(decidedAt == null && precedentId == null)
        if (status == "violation") require(decidedAt != null && precedentId == null)
        if (status == "precedent") require(decidedAt != null && precedentId != null)
        PendingVerdict(
            MomentumValidation.jsonUuid(value, "id"),
            MomentumValidation.jsonUuid(value, "commitmentId"),
            MomentumValidation.jsonString(value, "source").also {
                require(it == "observation" || it == "selfReport" || it == "manual")
            },
            MomentumValidation.jsonStringList(value, "evidenceIds", 50),
            MomentumValidation.jsonLong(value, "createdAtMs"),
            status,
            decidedAt,
            precedentId,
        )
    }

    private fun readPrecedents(): List<Precedent> = readArray(KEY_PRECEDENTS) { value ->
        MomentumValidation.exactJsonKeys(
            value,
            setOf("id", "commitmentId", "description", "scope", "sourceVerdictId", "createdAtMs"),
            "precedent",
        )
        Precedent(
            MomentumValidation.jsonUuid(value, "id"),
            MomentumValidation.jsonUuid(value, "commitmentId"),
            MomentumValidation.text(
                MomentumValidation.jsonString(value, "description"),
                "description",
                500,
            ),
            MomentumValidation.jsonString(value, "scope").also {
                require(it == "commitment")
            },
            MomentumValidation.jsonUuid(value, "sourceVerdictId"),
            MomentumValidation.jsonLong(value, "createdAtMs"),
        )
    }

    private fun readVerdicts(): List<Verdict> = readArray(KEY_VERDICTS) { value ->
        MomentumValidation.exactJsonKeys(
            value,
            setOf("id", "pendingVerdictId", "commitmentId", "outcome", "decidedAtMs", "precedentId"),
            "verdict",
        )
        val outcome = MomentumValidation.jsonString(value, "outcome")
        require(outcome == "violation" || outcome == "precedent")
        val precedentId = MomentumValidation.nullableJsonUuid(value, "precedentId")
        if (outcome == "violation") require(precedentId == null)
        if (outcome == "precedent") require(precedentId != null)
        Verdict(
            MomentumValidation.jsonUuid(value, "id"),
            MomentumValidation.jsonUuid(value, "pendingVerdictId"),
            MomentumValidation.jsonUuid(value, "commitmentId"),
            outcome,
            MomentumValidation.jsonLong(value, "decidedAtMs"),
            precedentId,
        )
    }

    private fun readOperations(): List<MomentumOperation> = readArray(KEY_OPERATIONS) { value ->
        MomentumValidation.exactJsonKeys(value, setOf("operationId", "method", "arguments"), "operation")
        val method = MomentumValidation.jsonString(value, "method")
        val arguments = value.get("arguments")
        require(arguments is JSONObject)
        val canonical = when (method) {
            "createCommitment" -> MomentumRequests.create(arguments).toJson().toString()
            "raisePendingVerdict" -> MomentumRequests.raise(arguments).toJson().toString()
            "decideVerdict" -> MomentumRequests.decide(arguments).toJson().toString()
            "archiveCommitment" -> MomentumRequests.archive(arguments).toJson().toString()
            else -> throw IllegalArgumentException("unknown operation")
        }
        val operationId = MomentumValidation.jsonUuid(value, "operationId")
        require(operationId == JSONObject(canonical).getString("operationId"))
        MomentumOperation(operationId, method, canonical)
    }

    private fun rawString(key: String, default: String): String = try {
        prefs.getString(key, default) ?: default
    } catch (_: Exception) {
        throw StorageException()
    }

    private fun nonNegativeNow(): Long = nowMs().also { require(it >= 0) }

    private fun <T> readArray(key: String, parser: (JSONObject) -> T): List<T> {
        val raw = try {
            prefs.getString(key, null)
        } catch (_: Exception) {
            throw StorageException()
        } ?: return emptyList()
        return try {
            val array = JSONArray(raw)
            (0 until array.length()).map {
                val value = array.get(it)
                require(value is JSONObject)
                parser(value)
            }
        } catch (_: StorageException) {
            throw StorageException()
        } catch (_: Exception) {
            throw StorageException()
        }
    }

    private fun jsonArray(values: List<JSONObject>): JSONArray =
        JSONArray().apply { values.forEach(::put) }

    private data class MomentumState(
        val commitments: List<Commitment>,
        val pendingVerdicts: List<PendingVerdict>,
        val precedents: List<Precedent>,
        val verdicts: List<Verdict>,
        val operations: List<MomentumOperation>,
    ) {
        fun snapshot() = MomentumSnapshot(commitments, pendingVerdicts, precedents, verdicts)
    }

    class MomentumException(val code: String) : RuntimeException(code)

    class StorageException : RuntimeException("storage_error")

    companion object {
        private const val PREFS_NAME = "fufujiii_momentum_v1"
        private const val KEY_COMMITMENTS = "commitments"
        private const val KEY_PENDING = "pendingVerdicts"
        private const val KEY_PRECEDENTS = "precedents"
        private const val KEY_VERDICTS = "verdicts"
        private const val KEY_OPERATIONS = "operations"
        private const val MAX_COMMITMENTS = 50
        private const val MAX_HISTORY = 200
        private const val MAX_OPERATIONS = 100
        private val pendingWrites = WeakHashMap<SharedPreferences, Boolean>()
        internal val PROCESS_LOCK = Any()
    }
}
