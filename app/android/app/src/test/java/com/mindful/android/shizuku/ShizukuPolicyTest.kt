package com.mindful.android.shizuku

import org.junit.Assert.*
import org.junit.Test

class ShizukuPolicyTest {
    private val pkg = "com.mindful.android.fufujiii.debug"
    private val self = ShizukuPolicy.Identity.fromTrustedContext(pkg, pkg, pkg, 1_010_123)

    private fun invalid(code: String, block: () -> Unit) {
        try { block(); fail("expected $code") }
        catch (error: ShizukuPolicy.Failure) { assertEquals(code, error.code) }
    }

    @Test fun rejectsCommandAndTargetInjection() {
        listOf(
            mapOf("capability" to "usageAccess", "packageName" to "com.other"),
            mapOf("capability" to "overlay", "user" to 0),
            mapOf("capability" to "notifications", "command" to "pm grant ..."),
            mapOf("capability" to "usageAccess; reboot"),
            mapOf("capability" to listOf("usageAccess")),
            mapOf("capability" to " usageAccess"),
            mapOf("capability" to null)
        ).forEach { args -> invalid("invalid_argument") { ShizukuPolicy.capability(args) } }
    }

    @Test fun onlyNullOrEmptyMapForReadAndRequest() {
        ShizukuPolicy.noArguments(null)
        ShizukuPolicy.noArguments(emptyMap<String, Any>())
        listOf("", emptyList<String>(), false, mapOf("user" to 0)).forEach { args ->
            invalid("invalid_argument") { ShizukuPolicy.noArguments(args) }
        }
    }

    @Test fun rejectsUntrustedContextOrBuildIdentity() {
        invalid("unavailable") { ShizukuPolicy.Identity.fromTrustedContext(pkg, "com.other", pkg, 10_123) }
        invalid("unavailable") { ShizukuPolicy.Identity.fromTrustedContext(pkg, pkg, "com.other", 10_123) }
        invalid("unavailable") { ShizukuPolicy.Identity.fromTrustedContext("$pkg;id", "$pkg;id", "$pkg;id", 10_123) }
    }

    @Test fun refusesUnknownOrPrivilegedOrIsolatedApplicationUid() {
        listOf(-1, 0, 2000, 9999, 20_000, 90_123).forEach { uid ->
            invalid("unavailable") { ShizukuPolicy.Identity.fromTrustedContext(pkg, pkg, pkg, uid) }
        }
    }

    @Test fun selfCallerRequiresExactInstallationUserAndRealBackend() {
        assertTrue(ShizukuPolicy.selfCaller(self, 1_010_123, 2000))
        assertTrue(ShizukuPolicy.selfCaller(self, 1_010_123, 0))
        assertFalse(ShizukuPolicy.selfCaller(self, 10_123, 2000)) // Same app in user 0 is not user 10.
        assertFalse(ShizukuPolicy.selfCaller(self, 1_010_124, 0))
        assertFalse(ShizukuPolicy.selfCaller(self, 1_010_123, 10_123))
    }

    @Test fun commandUsesActualUserAndDebugApplicationId() {
        assertEquals(10, self.userId)
        assertEquals(listOf("/system/bin/pm", "grant", "--user", "10", pkg,
            "android.permission.POST_NOTIFICATIONS"), ShizukuPolicy.command("notifications", 33, self))
        assertEquals(listOf("/system/bin/appops", "set", "--user", "10", pkg,
            "GET_USAGE_STATS", "allow"), ShizukuPolicy.command("usageAccess", 24, self))
    }

    @Test fun eachFixedOperationHasNoShellOrCallerProvidedArguments() {
        val ops = mapOf("overlay" to "SYSTEM_ALERT_WINDOW", "exactAlarms" to "SCHEDULE_EXACT_ALARM")
        ops.forEach { (cap, op) ->
            assertEquals(listOf("/system/bin/appops", "set", "--user", "10", pkg, op, "allow"),
                ShizukuPolicy.command(cap, 35, self))
        }
        invalid("invalid_argument") { ShizukuPolicy.command("batteryOptimization", 35, self) }
        invalid("invalid_argument") { ShizukuPolicy.command("/system/bin/id", 35, self) }
    }

    @Test fun unavailableSdkCapabilitiesNeverGenerateCommands() {
        assertNull(ShizukuPolicy.command("notifications", 32, self))
        assertNull(ShizukuPolicy.command("exactAlarms", 30, self))
        assertFalse(ShizukuPolicy.supported("unknown", 99))
    }

    @Test fun suiBinderDoesNotRequireOfficialManagerInstallation() {
        assertEquals("ready", ShizukuPolicy.state(true, false, 13, 0, true))
        assertEquals("ready", ShizukuPolicy.state(true, false, 13, 2000, true))
        assertEquals("notInstalled", ShizukuPolicy.state(false, false, null, null, null))
        assertEquals("notRunning", ShizukuPolicy.state(false, true, null, null, null))
    }

    @Test fun oldBackendCannotUseContextService() {
        assertEquals("unsupported", ShizukuPolicy.state(true, true, 12, 2000, true))
        assertEquals("unsupported", ShizukuPolicy.state(true, false, 13, 10_000, true))
    }

    @Test fun deniedAndQueryFailureRemainDistinctFromReady() {
        assertEquals("permissionRequired", ShizukuPolicy.state(true, true, 13, 2000, false))
        assertEquals("error", ShizukuPolicy.state(true, true, 13, 2000, null))
        assertEquals("error", ShizukuPolicy.state(true, true, null, 2000, true))
        assertEquals("error", ShizukuPolicy.state(true, true, 13, null, true))
    }

    @Test fun exitZeroWithoutReadbackIsNeverGranted() {
        assertEquals("unconfirmed", ShizukuPolicy.outcome(ShizukuPolicy.Permission(true, null), GrantStatus.OK))
        assertEquals("unconfirmed", ShizukuPolicy.outcome(ShizukuPolicy.Permission(true, false), GrantStatus.OK))
        assertEquals("failed", ShizukuPolicy.outcome(ShizukuPolicy.Permission(true, null), GrantStatus.FAILED))
    }

    @Test fun actualReadbackWinsOverCommandExitStatus() {
        assertEquals("granted", ShizukuPolicy.outcome(ShizukuPolicy.Permission(true, true), GrantStatus.OK))
        assertEquals("granted", ShizukuPolicy.outcome(ShizukuPolicy.Permission(true, true), GrantStatus.FAILED))
        assertEquals("unsupported", ShizukuPolicy.outcome(ShizukuPolicy.Permission(false, true), GrantStatus.OK))
    }

    @Test fun permissionUnknownIsPreservedInExactMap() {
        assertEquals(mapOf("supported" to true, "granted" to null), ShizukuPolicy.Permission(true, null).toMap())
    }
}
