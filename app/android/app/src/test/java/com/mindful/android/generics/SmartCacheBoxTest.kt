package com.mindful.android.generics

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Test

class SmartCacheBoxTest {
    @Test fun expiredEntryIsRemovedOnRead() {
        var now = 1_000L
        val cache = SmartCacheBox<String, String>(maxSize = 4, maxAgeMs = 100, clock = { now })
        cache.put("a", "value")
        assertEquals("value", cache.get("a"))

        now += 101
        assertNull(cache.get("a"))
        assertEquals(0, cache.size())
    }

    @Test fun lruOrderIsUpdatedByReads() {
        var now = 1_000L
        val cache = SmartCacheBox<String, String>(maxSize = 2, maxAgeMs = 10_000, clock = { now })
        cache.put("a", "1")
        cache.put("b", "2")
        assertEquals("1", cache.get("a"))

        now += 1
        cache.put("c", "3")

        assertNull(cache.get("b"))
        assertEquals("1", cache.get("a"))
        assertEquals("3", cache.get("c"))
    }

    @Test fun rejectsNonPositiveLimits() {
        assertThrows(IllegalArgumentException::class.java) {
            SmartCacheBox<String, String>(maxSize = 0, maxAgeMs = 100)
        }
        assertThrows(IllegalArgumentException::class.java) {
            SmartCacheBox<String, String>(maxSize = 1, maxAgeMs = 0)
        }
    }
}
