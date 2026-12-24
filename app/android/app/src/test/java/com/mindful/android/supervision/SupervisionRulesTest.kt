package com.mindful.android.supervision

import org.junit.Assert.*
import org.junit.Test

class SupervisionRulesTest {
    private fun rule(
        kind: String = "task", enabled: Boolean = true, starts: Long = 100, ends: Long = 200,
        packageName: String = "", cooldown: Int = 10,
    ) = SupervisionRules.Rule("r1", "标题", kind, packageName, starts, ends, enabled, cooldown)

    @Test fun windowIsStartInclusiveAndEndExclusive() {
        val r = rule()
        assertFalse(SupervisionRules.isActive(r, 99))
        assertTrue(SupervisionRules.isActive(r, 100))
        assertTrue(SupervisionRules.isActive(r, 199))
        assertFalse(SupervisionRules.isActive(r, 200))
    }

    @Test fun disabledAndExpiredRulesNeverMatch() {
        assertFalse(SupervisionRules.isActive(rule(enabled = false), 150))
        assertFalse(SupervisionRules.isActive(rule(), 200))
    }

    @Test fun avoidAppRequiresKnownExactPackage() {
        val r = rule(kind = "avoidApp", packageName = "org.example.app")
        assertFalse(SupervisionRules.matchesAvoidApp(r, 150, null))
        assertFalse(SupervisionRules.matchesAvoidApp(r, 150, ""))
        assertFalse(SupervisionRules.matchesAvoidApp(r, 150, "unknown"))
        assertFalse(SupervisionRules.isPackageName("missing-package-name"))
        assertFalse(SupervisionRules.matchesAvoidApp(r, 150, "org.example.other"))
        assertTrue(SupervisionRules.matchesAvoidApp(r, 150, "org.example.app"))
    }

    @Test fun ruleModificationChangesDeduplicationFingerprint() {
        val original = rule(kind = "avoidApp", packageName = "org.example.app")
        assertNotEquals(original.fingerprint(), original.copy(cooldownMinutes = 11).fingerprint())
        assertNotEquals(original.fingerprint(), original.copy(title = "新标题").fingerprint())
    }

    @Test fun fingerprintLengthEncodingAvoidsSeparatorCollisions() {
        val left = rule(kind = "avoidApp", packageName = "pkg", starts = 1, ends = 2)
            .copy(title = "a\u001favoidApp")
        val right = left.copy(title = "a", packageName = "avoidApp\u001fpkg")
        assertNotEquals(left.fingerprint(), right.fingerprint())
    }

    @Test fun foregroundReducerIgnoresHistoryAndClearsOnEveryUnknownTransition() {
        val reducer = ForegroundReducer(startedAtMs = 100)
        val first = reducer.reduce(listOf(
            ForegroundReducer.Event(ForegroundReducer.Kind.RESUMED, "org.old", 99),
            ForegroundReducer.Event(ForegroundReducer.Kind.RESUMED, "org.current", 101),
        ), 110)
        assertEquals("org.current", first.packageName)
        assertEquals(101L, first.observedAtMs)

        val paused = reducer.reduce(listOf(
            ForegroundReducer.Event(ForegroundReducer.Kind.PAUSED, "org.current", 111),
        ), 112)
        assertNull(paused.packageName)
        assertNull(paused.observedAtMs)

        assertEquals("org.next", reducer.reduce(listOf(
            ForegroundReducer.Event(ForegroundReducer.Kind.RESUMED, "org.next", 113),
        ), 114).packageName)
        assertNull(reducer.reduce(listOf(
            ForegroundReducer.Event(ForegroundReducer.Kind.STOPPED, "org.next", 115),
        ), 116).packageName)

        reducer.reduce(listOf(ForegroundReducer.Event(ForegroundReducer.Kind.RESUMED, "org.locked", 117)), 118)
        assertNull(reducer.reduce(listOf(
            ForegroundReducer.Event(ForegroundReducer.Kind.KEYGUARD_SHOWN, null, 119),
        ), 120).packageName)
        reducer.reduce(listOf(ForegroundReducer.Event(ForegroundReducer.Kind.RESUMED, "org.screen", 121)), 122)
        assertNull(reducer.reduce(listOf(
            ForegroundReducer.Event(ForegroundReducer.Kind.SCREEN_NON_INTERACTIVE, null, 123),
        ), 124).packageName)

        assertEquals("org.live", reducer.reduce(listOf(
            ForegroundReducer.Event(ForegroundReducer.Kind.RESUMED, "org.live", 125),
        ), 126).packageName)
        assertNull(reducer.reduce(null, 127).packageName)
        assertNull(reducer.reduce(listOf(
            ForegroundReducer.Event(ForegroundReducer.Kind.RESUMED, "unknown", 128),
        ), 129).packageName)
        reducer.reduce(listOf(ForegroundReducer.Event(ForegroundReducer.Kind.RESUMED, "org.known", 130)), 131)
        assertNull(reducer.reduce(listOf(
            ForegroundReducer.Event(ForegroundReducer.Kind.PAUSED, null, 132),
        ), 133).packageName)
    }

    @Test fun disabledReminderChannelNeverCountsAsSuccessfulPost() {
        assertFalse(ReminderNotificationPolicy.channelEnabled(35, 0))
        assertTrue(ReminderNotificationPolicy.channelEnabled(35, 3))
        assertFalse(ReminderNotificationPolicy.channelEnabled(35, null))
        assertTrue(ReminderNotificationPolicy.channelEnabled(25, null))
        assertFalse(ReminderNotificationPolicy.wasSuccessfullyPosted(channelEnabled = false,
            notifyReturnedNormally = true))
        assertTrue(ReminderNotificationPolicy.wasSuccessfullyPosted(channelEnabled = true,
            notifyReturnedNormally = true))
        assertFalse(ReminderNotificationPolicy.wasSuccessfullyPosted(channelEnabled = true,
            notifyReturnedNormally = false))
    }

    @Test fun notificationSettingsActionRecoversOldAndroidAndPermanentDenial() {
        assertEquals(ReminderNotificationPolicy.SettingsAction.OPEN_APP_SETTINGS,
            ReminderNotificationPolicy.settingsAction(32, true, false, true, 0, false))
        assertEquals(ReminderNotificationPolicy.SettingsAction.REQUEST_PERMISSION,
            ReminderNotificationPolicy.settingsAction(35, false, false, true, 0, false))
        assertEquals(ReminderNotificationPolicy.SettingsAction.OPEN_APP_SETTINGS,
            ReminderNotificationPolicy.settingsAction(35, false, false, true, 1, false))
        assertEquals(ReminderNotificationPolicy.SettingsAction.REQUEST_PERMISSION,
            ReminderNotificationPolicy.settingsAction(35, false, false, true, 2, true))
        assertEquals(ReminderNotificationPolicy.SettingsAction.OPEN_CHANNEL_SETTINGS,
            ReminderNotificationPolicy.settingsAction(35, true, true, false, 1, false))
        assertEquals(ReminderNotificationPolicy.SettingsAction.NONE,
            ReminderNotificationPolicy.settingsAction(35, true, true, true, 1, false))
    }

    @Test fun avoidAppCooldownBlocksUntilThresholdAndRuleChangesResetIt() {
        val r = rule(kind = "avoidApp", packageName = "org.example.app", cooldown = 10,
            starts = 0, ends = Long.MAX_VALUE)
        assertFalse(SupervisionRules.shouldAlertAvoidApp(r, 699_999, "org.example.app", 100_000))
        assertTrue(SupervisionRules.shouldAlertAvoidApp(r, 700_000, "org.example.app", 100_000))
        assertFalse(SupervisionRules.shouldAlertAvoidApp(r, 700_000, "org.example.other", 100_000))
        // Wall clock moved behind the last alert; do not silence the rule
        // until real time catches up.
        assertTrue(SupervisionRules.shouldAlertAvoidApp(r, 50_000, "org.example.app", 100_000))
        assertTrue(SupervisionRules.shouldAlertAvoidApp(r.copy(cooldownMinutes = 11), 700_000,
            "org.example.app", null))
    }

    @Test fun invalidInputRejectsTheWholeList() {
        val valid = mapOf<String, Any>("id" to "one", "title" to "task", "kind" to "task",
            "packageName" to "", "startsAtMs" to 1L, "endsAtMs" to 2L, "enabled" to true,
            "cooldownMinutes" to 10)
        val invalid = valid.toMutableMap().apply { put("kind", "unknown") }
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionRules.parseRules(listOf(valid, invalid))
        }
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionRules.parseRules(listOf(valid, valid))
        }
    }

    @Test fun malformedTypesAndRangesAreRejected() {
        val base = mapOf<String, Any>("id" to "one", "title" to "task", "kind" to "task",
            "packageName" to "", "startsAtMs" to 1L, "endsAtMs" to 2L, "enabled" to true,
            "cooldownMinutes" to 10)
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionRules.parseRules(listOf(base + ("startsAtMs" to 2L)))
        }
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionRules.parseRules(listOf(base + ("title" to 9)))
        }
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionRules.parseRules(listOf(base + ("cooldownMinutes" to 1441)))
        }
        assertThrows(IllegalArgumentException::class.java) {
            SupervisionRules.parseRules(listOf(base + ("kind" to "avoidApp") + ("packageName" to "unknown")))
        }
    }
}
