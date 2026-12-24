package com.mindful.android.supervision

import java.util.Collections

/**
 * Strict parse/render for the debug `screenUsage` command.
 *
 * Pure Kotlin only: no Android API, provider, CLI, or shared-entry changes here.
 * The controller wires parse -> permission -> UsageStatsManager ->
 * ScreenUsageHelper.fetchUsageForInterval -> render.
 */
internal object DebugControlUsage {
    const val MAX_SPAN_MS = 86_400_000L // 24h
    private const val MAX_PACKAGES = 20
    private val ARG_KEYS = setOf("startMs", "endMs", "packageNames")

    /** Defensive immutable copy; callers cannot mutate the parsed list afterwards. */
    class Query(
        val startMs: Long,
        val endMs: Long,
        packageNames: List<String>,
    ) {
        val packageNames: List<String> =
            Collections.unmodifiableList(ArrayList(packageNames))
    }

    fun parse(args: Map<String, Any?>, nowMs: Long): Query {
        DebugControlProtocol.exactKeys(args, ARG_KEYS)
        val startMs = integer(args["startMs"])
        val endMs = integer(args["endMs"])

        // Bounds checked before subtraction so Long overflow cannot occur.
        if (startMs < 0 || startMs >= endMs || endMs > nowMs) {
            throw DebugControlProtocol.Failure("invalid_argument")
        }
        if (endMs - startMs > MAX_SPAN_MS) {
            throw DebugControlProtocol.Failure("invalid_argument")
        }

        val rawPackages = args["packageNames"] as? List<*>
            ?: throw DebugControlProtocol.Failure("invalid_argument")
        if (rawPackages.isEmpty() || rawPackages.size > MAX_PACKAGES) {
            throw DebugControlProtocol.Failure("invalid_argument")
        }
        val packages = rawPackages.map { item ->
            val name = item as? String ?: throw DebugControlProtocol.Failure("invalid_argument")
            if (!SupervisionRules.isPackageName(name)) {
                throw DebugControlProtocol.Failure("invalid_argument")
            }
            name
        }
        if (packages.toSet().size != packages.size) {
            throw DebugControlProtocol.Failure("invalid_argument")
        }
        return Query(startMs, endMs, packages)
    }

    /**
     * Renders only the explicitly requested packages that produced a positive
     * duration. Missing packages are never filled with zero, and unrequested
     * packages from the underlying map never leak into the result.
     */
    fun render(query: Query, usages: Map<String, Long>): Map<String, Any> {
        val durations = sortedMapOf<String, Long>()
        for (name in query.packageNames) {
            val seconds = usages[name]
            if (seconds != null && seconds > 0) durations[name] = seconds
        }
        return Collections.unmodifiableMap(linkedMapOf(
            "schemaVersion" to 1,
            "source" to "android_usage_events",
            "unit" to "seconds",
            "startMs" to query.startMs,
            "endMs" to query.endMs,
            "packageNames" to Collections.unmodifiableList(ArrayList(query.packageNames)),
            "durationsSeconds" to Collections.unmodifiableMap(durations),
            // ScreenUsageHelper wraps queryEvents in runCatching; a missing/empty
            // result cannot prove the underlying query succeeded or the app was unused.
            "coverageLimited" to true,
            "isExact" to false,
            "absenceMeansUnused" to false,
            "rawQueryOutcomeAvailable" to false,
        ))
    }

    private fun integer(value: Any?): Long = when (value) {
        is Byte -> value.toLong()
        is Short -> value.toLong()
        is Int -> value.toLong()
        is Long -> value
        else -> throw DebugControlProtocol.Failure("invalid_argument")
    }
}
