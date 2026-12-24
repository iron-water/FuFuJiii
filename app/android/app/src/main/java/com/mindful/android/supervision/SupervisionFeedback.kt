package com.mindful.android.supervision

/** Pure M2a state transitions, shared by persistence and local JVM tests. */
internal object SupervisionFeedback {
    data class State(val completed: Boolean = false, val suppressedUntilMs: Long? = null, val taskSent: Boolean = false)

    fun transition(rule: SupervisionRules.Rule, action: String, minutes: Int?, nowMs: Long, current: State): State =
        when (action) {
            "complete" -> {
                require(rule.kind == "task") { "complete only accepts task rules" }
                State(completed = true, taskSent = true)
            }
            "snooze" -> {
                require(rule.kind == "task") { "snooze only accepts task rules" }
                val duration = requireMinutes(minutes)
                State(completed = false, suppressedUntilMs = minOf(nowMs + duration, rule.endsAtMs), taskSent = false)
            }
            "allow" -> {
                require(rule.kind == "avoidApp") { "allow only accepts avoidApp rules" }
                val duration = requireMinutes(minutes)
                State(completed = false, suppressedUntilMs = minOf(nowMs + duration, rule.endsAtMs), taskSent = current.taskSent)
            }
            "resume" -> State(completed = false, taskSent = if (rule.kind == "task") false else current.taskSent)
            else -> throw IllegalArgumentException("action is invalid")
        }

    fun isSuppressed(state: State, nowMs: Long): Boolean =
        state.completed || (state.suppressedUntilMs?.let { nowMs < it } == true)

    fun clearExpired(state: State, nowMs: Long): State =
        if (state.suppressedUntilMs != null && nowMs >= state.suppressedUntilMs) {
            state.copy(suppressedUntilMs = null)
        } else state

    private fun requireMinutes(minutes: Int?): Long {
        require(minutes != null && minutes in 1..1440) { "minutes is invalid" }
        return minutes * 60_000L
    }
}
