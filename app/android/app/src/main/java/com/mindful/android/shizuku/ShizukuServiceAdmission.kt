package com.mindful.android.shizuku

import java.util.UUID

/** Each binding is single-use, including cancellation before an asynchronous grant arrives. */
internal class ShizukuServiceAdmission {
    private var used = false

    @Synchronized fun admit(id: String?, now: Long, deadline: Long): Boolean {
        if (used || !validId(id) || now < 0 || deadline <= now ||
            deadline - now > ShizukuPolicy.GRANT_TIMEOUT_MS) return false
        used = true
        return true
    }

    @Synchronized fun cancel(id: String?) { if (validId(id)) used = true }

    companion object {
        fun validId(id: String?): Boolean = try {
            id != null && id.length == 36 && UUID.fromString(id).toString() == id
        } catch (_: IllegalArgumentException) { false }
    }
}
