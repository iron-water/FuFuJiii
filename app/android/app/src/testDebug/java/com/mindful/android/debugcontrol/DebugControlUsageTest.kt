package com.mindful.android.supervision

import org.junit.Assert.*
import org.junit.Test

/** Debug-only: release variants do not contain DebugControlUsage. */
class DebugControlUsageTest {
    private val now = 100_000_000L

    private fun parse(startMs: Any = now - 60_000, endMs: Any = now,
        packages: Any = listOf("org.example.app")) =
        DebugControlUsage.parse(
            mapOf("startMs" to startMs, "endMs" to endMs, "packageNames" to packages), now)

    private fun rejected(args: Map<String, Any?>, now: Long = this.now) {
        try {
            DebugControlUsage.parse(args, now)
            fail("arguments accepted")
        } catch (e: DebugControlProtocol.Failure) {
            assertEquals("invalid_argument", e.code)
        }
    }

    @Test fun validArgumentsParseToBoundsAndPackageList() {
        val query = parse()
        assertEquals(now - 60_000, query.startMs)
        assertEquals(now, query.endMs)
        assertEquals(listOf("org.example.app"), query.packageNames)
        // Int values are valid JSON integers.
        val small = parse(0, 1000, listOf("a.b"))
        assertEquals(0L, small.startMs)
        assertEquals(1000L, small.endMs)
    }

    @Test fun rejectsUnknownMissingAndWrongTypedFields() {
        rejected(mapOf("startMs" to 0L, "endMs" to 1L, "packageNames" to listOf("a.b"),
            "apiKey" to "SECRET"))
        rejected(mapOf("startMs" to 0L, "endMs" to 1L))
        rejected(mapOf("startMs" to "0", "endMs" to 1L, "packageNames" to listOf("a.b")))
        rejected(mapOf("startMs" to 0.0, "endMs" to 1L, "packageNames" to listOf("a.b")))
        rejected(mapOf("startMs" to false, "endMs" to 1L, "packageNames" to listOf("a.b")))
        rejected(mapOf("startMs" to null, "endMs" to 1L, "packageNames" to listOf("a.b")))
        rejected(mapOf("startMs" to 0L, "endMs" to 1L, "packageNames" to "a.b"))
        rejected(mapOf("startMs" to 0L, "endMs" to 1L, "packageNames" to mapOf("a" to 1)))
    }

    @Test fun rejectsNegativeFutureReversedAndOverSpanWindows() {
        rejected(mapOf("startMs" to -1L, "endMs" to 1L, "packageNames" to listOf("a.b")))
        rejected(mapOf("startMs" to 0L, "endMs" to now + 1, "packageNames" to listOf("a.b")))
        rejected(mapOf("startMs" to 0L, "endMs" to now, "packageNames" to listOf("a.b")),
            now = now - 1) // endMs equals a shifted-now window edge
        rejected(mapOf("startMs" to 100L, "endMs" to 100L, "packageNames" to listOf("a.b")))
        rejected(mapOf("startMs" to 200L, "endMs" to 100L, "packageNames" to listOf("a.b")))
        rejected(mapOf("startMs" to 0L,
            "endMs" to DebugControlUsage.MAX_SPAN_MS + 1, "packageNames" to listOf("a.b")))
        // Exactly 24h and endMs == nowMs are allowed.
        val edge = parse(0L, DebugControlUsage.MAX_SPAN_MS)
        assertEquals(DebugControlUsage.MAX_SPAN_MS, edge.endMs - edge.startMs)
        // endMs == nowMs boundary accepted.
        assertEquals(now, parse(now - 1, now).endMs)
    }

    @Test fun rejectsOverflowingTimestampsBeforeSubtraction() {
        rejected(mapOf("startMs" to Long.MIN_VALUE, "endMs" to 0L,
            "packageNames" to listOf("a.b")))
        rejected(mapOf("startMs" to -1L, "endMs" to Long.MAX_VALUE,
            "packageNames" to listOf("a.b")))
        rejected(mapOf("startMs" to 0L, "endMs" to Long.MAX_VALUE,
            "packageNames" to listOf("a.b")), now = Long.MAX_VALUE)
    }

    @Test fun rejectsEmptyTooManyDuplicateAndInvalidPackages() {
        rejected(mapOf("startMs" to 0L, "endMs" to 1L, "packageNames" to emptyList<String>()))
        rejected(mapOf("startMs" to 0L, "endMs" to 1L,
            "packageNames" to (1..21).map { "pkg$it.x" }))
        rejected(mapOf("startMs" to 0L, "endMs" to 1L,
            "packageNames" to listOf("org.example.app", "org.example.app")))
        listOf("", " ", "nodots", ".a.b", "a..b", "a.b-", "a.b c", "a.b/c",
            null, 7, listOf("a.b")).forEach { bad ->
            rejected(mapOf("startMs" to 0L, "endMs" to 1L, "packageNames" to listOf(bad)))
        }
        // Underscores in segments are legal package names and must be accepted.
        assertEquals(listOf("a.b_b", "a._c"), parse(0L, 1L, listOf("a.b_b", "a._c")).packageNames)
        // 20 unique valid packages is the allowed ceiling.
        assertEquals(20, parse(0L, 1L, (1..20).map { "pkg$it.x" }).packageNames.size)
    }

    @Test fun queryAndRenderResultsAreImmutableDeepCopies() {
        val mutablePackages = mutableListOf("org.example.app")
        val query = DebugControlUsage.parse(
            mapOf("startMs" to 0L, "endMs" to 10L, "packageNames" to mutablePackages), now)
        mutablePackages.add("org.evil.injected")
        assertEquals(listOf("org.example.app"), query.packageNames)

        val usages = mutableMapOf("org.example.app" to 42L)
        val result = DebugControlUsage.render(query, usages)
        usages["org.example.app"] = 99L
        usages["org.evil.injected"] = 1L
        @Suppress("UNCHECKED_CAST")
        val durations = result["durationsSeconds"] as Map<String, Long>
        assertEquals(42L, durations["org.example.app"])
        assertFalse(durations.containsKey("org.evil.injected"))

        // Returned collections do not expose mutation paths.
        @Suppress("UNCHECKED_CAST")
        val names = result["packageNames"] as List<String>
        assertThrows(UnsupportedOperationException::class.java) {
            (names as MutableList<String>).add("x.y")
        }
        assertThrows(UnsupportedOperationException::class.java) {
            (query.packageNames as MutableList<String>).add("x.y")
        }
        assertThrows(UnsupportedOperationException::class.java) {
            (durations as MutableMap<String, Long>)["org.example.app"] = 1L
        }
        assertThrows(UnsupportedOperationException::class.java) {
            (result as MutableMap<String, Any>)["schemaVersion"] = 2
        }
    }

    @Test fun renderOnlyReturnsRequestedPositivePackagesSortedAndTruthfulMetadata() {
        val query = parse(0L, 10L, listOf("org.zz.last", "org.aa.first", "org.mm.missing"))
        val result = DebugControlUsage.render(query, mapOf(
            "org.zz.last" to 5L,
            "org.aa.first" to 7L,          // requested in reverse order; sorts keys
            "org.mm.missing" to null,      // absent is not zero-filled
            "org.unrequested.leak" to 999L // never requested, must not leak
        ).filterValues { it != null }.mapValues { it.value!! })

        assertEquals(1, result["schemaVersion"])
        assertEquals("android_usage_events", result["source"])
        assertEquals("seconds", result["unit"])
        assertEquals(0L, result["startMs"])
        assertEquals(10L, result["endMs"])
        assertEquals(listOf("org.zz.last", "org.aa.first", "org.mm.missing"),
            result["packageNames"])
        @Suppress("UNCHECKED_CAST")
        val durations = result["durationsSeconds"] as Map<String, Long>
        assertEquals(listOf("org.aa.first", "org.zz.last"), durations.keys.toList())
        assertEquals(7L, durations["org.aa.first"])
        assertEquals(5L, durations["org.zz.last"])

        assertEquals(true, result["coverageLimited"])
        assertEquals(false, result["isExact"])
        assertEquals(false, result["absenceMeansUnused"])
        assertEquals(false, result["rawQueryOutcomeAvailable"])
    }
}
