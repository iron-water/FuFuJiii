package com.mindful.android.helpers.usages

import org.junit.Assert.*
import org.junit.Test

/**
 * Boundary tests for the [start, end) clipping shared by the closed-segment and
 * still-running branches of [ScreenUsageHelper.fetchUsageForInterval].
 *
 * UsageEvents cannot be faked in local JVM tests (android.jar is fully stubbed),
 * so these tests call the shared pure function with the exact arguments the
 * production branches pass: clipToInterval(resume, pause|end, start, end).
 * They do not represent UsageStatsManager integration coverage.
 */
class ScreenUsageIntervalTest {

    private val start = 3_600_000L // 1h
    private val end = 3_700_000L   // 1h + 100s

    @Test fun resumeBeforeStartStillRunningCountsOnlyInsideInterval() {
        // Still-running branch: resume 1h before start (within the 3h lookback),
        // no pause before end. Old code added `end - resume` = 3_700_000 ms.
        assertEquals(100_000L, ScreenUsageHelper.clipToInterval(0L, end, start, end))
    }

    @Test fun resumeBeforeStartPauseInsideCountsOnlyInsidePart() {
        // Closed branch: resume before start, pause 10s after start.
        assertEquals(10_000L, ScreenUsageHelper.clipToInterval(0L, start + 10_000, start, end))
    }

    @Test fun fullyInsideSegmentIsUnchanged() {
        assertEquals(30_000L,
            ScreenUsageHelper.clipToInterval(start + 20_000, start + 50_000, start, end))
    }

    @Test fun exactIntervalEdgesAreStartInclusiveEndExclusive() {
        assertEquals(100_000L, ScreenUsageHelper.clipToInterval(start, end, start, end))
        assertEquals(0L, ScreenUsageHelper.clipToInterval(start - 5_000, start, start, end))
        assertEquals(0L, ScreenUsageHelper.clipToInterval(end, end + 5_000, start, end))
    }

    @Test fun fullyOutsideSegmentsContributeNothing() {
        assertEquals(0L, ScreenUsageHelper.clipToInterval(0L, 100_000L, start, end))
        assertEquals(0L, ScreenUsageHelper.clipToInterval(end + 1, end + 10_000, start, end))
    }

    @Test fun reversedZeroAndEmptyInputsNeverReturnNegative() {
        assertEquals(0L, ScreenUsageHelper.clipToInterval(200L, 100L, 0L, 300L))
        assertEquals(0L, ScreenUsageHelper.clipToInterval(100L, 100L, 0L, 300L))
        assertEquals(0L, ScreenUsageHelper.clipToInterval(0L, end, end, end))    // zero interval
        assertEquals(0L, ScreenUsageHelper.clipToInterval(0L, end, end, start)) // reversed interval
        // Deep-history resume at the 3h lookback edge never exceeds the interval.
        assertEquals(100_000L,
            ScreenUsageHelper.clipToInterval(start - 3 * 60 * 60 * 1000, end, start, end))
    }
}
