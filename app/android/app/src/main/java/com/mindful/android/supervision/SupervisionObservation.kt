package com.mindful.android.supervision

import java.util.UUID

/** A sampled state, never an inferred application switch time or usage duration. */
internal data class SupervisionObservation(
    val id: String,
    val sessionId: String,
    val atMs: Long,
    val elapsedMs: Long,
    val kind: String,
    val packageName: String?,
    val reason: String,
) {
    fun toMap(): Map<String, Any?> = mapOf(
        "id" to id, "sessionId" to sessionId, "atMs" to atMs, "elapsedMs" to elapsedMs,
        "kind" to kind, "packageName" to packageName, "reason" to reason,
    )

    fun sameState(other: SupervisionObservation): Boolean =
        sessionId == other.sessionId && kind == other.kind &&
            packageName == other.packageName && reason == other.reason
}

/** One instance per service. Commit must succeed before a lifecycle transition is accepted. */
internal class ObservationSession(private val store: SupervisionStore) {
    val sessionId: String = UUID.randomUUID().toString()
    private var started = false
    private var stopped = false

    fun start(atMs: Long, elapsedMs: Long) {
        if (!started && !stopped) {
            started = append(atMs, elapsedMs, "serviceStarted", null, "service_started")
        }
    }

    fun sample(atMs: Long, elapsedMs: Long, interactive: Boolean, locked: Boolean,
        queryAvailable: Boolean, state: ForegroundReducer.State) {
        if (!started || stopped) return
        val kind: String
        val reason: String
        val packageName: String?
        when {
            !interactive -> { kind = "screenOff"; reason = "screen_off"; packageName = null }
            locked -> { kind = "unknown"; reason = "keyguard_locked"; packageName = null }
            !queryAvailable -> { kind = "unknown"; reason = "query_unavailable"; packageName = null }
            state.packageName == null -> { kind = "unknown"; reason = "foreground_unknown"; packageName = null }
            else -> { kind = "foreground"; reason = "usage_event"; packageName = state.packageName }
        }
        append(atMs, elapsedMs, kind, packageName, reason)
    }

    fun stop(atMs: Long, elapsedMs: Long, reason: String) {
        require(reason in setOf("service_disabled", "permission_revoked", "service_destroyed"))
        if (!started || stopped) return
        append(atMs, elapsedMs, "serviceStopped", null, reason)
        stopped = true
    }

    private fun append(atMs: Long, elapsedMs: Long, kind: String, packageName: String?, reason: String) =
        store.appendObservation(SupervisionObservation(UUID.randomUUID().toString(), sessionId,
            atMs, elapsedMs, kind, packageName, reason))
}

/** Wall time may jump; never query a backwards window or retain a stale foreground across a jump. */
internal class ForegroundQueryWindow(wallMs: Long, elapsedMs: Long) {
    data class Window(val fromMs: Long, val reset: Boolean)
    private var wall = wallMs
    private var elapsed = elapsedMs

    fun next(wallMs: Long, elapsedMs: Long): Window {
        val wallDelta = wallMs - wall
        val elapsedDelta = elapsedMs - elapsed
        val reset = wallDelta < 0 || elapsedDelta < 0 ||
            kotlin.math.abs(wallDelta - elapsedDelta) > 10_000L
        val result = Window(if (reset) wallMs else wall, reset)
        wall = wallMs
        elapsed = elapsedMs
        return result
    }
}
