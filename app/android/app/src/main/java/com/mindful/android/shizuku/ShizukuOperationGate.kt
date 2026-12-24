package com.mindful.android.shizuku

/** No Android dependencies. A completed, expired or superseded token can never complete twice. */
internal class ShizukuOperationGate {
    data class Token(val sequence: Long, val generation: Long, val deadline: Long)
    enum class Completion { CURRENT, EXPIRED, STALE }
    private var generation = 0L
    private var sequence = 0L
    private var closed = false
    private var active: Token? = null

    @Synchronized fun begin(now: Long, timeoutMs: Long): Token {
        if (closed) throw ShizukuPolicy.Failure("unavailable")
        if (active != null) throw ShizukuPolicy.Failure("busy")
        require(timeoutMs > 0 && now >= 0 && now <= Long.MAX_VALUE - timeoutMs)
        return Token(++sequence, generation, now + timeoutMs).also { active = it }
    }

    @Synchronized fun current(token: Token, now: Long): Boolean =
        !closed && active == token && token.generation == generation && now < token.deadline

    @Synchronized fun complete(token: Token, now: Long): Completion {
        if (closed || active != token || token.generation != generation) return Completion.STALE
        active = null
        return if (now < token.deadline) Completion.CURRENT else Completion.EXPIRED
    }

    @Synchronized fun invalidate(): Token? {
        generation++
        return active.also { active = null }
    }

    @Synchronized fun close(): Token? {
        closed = true
        return invalidate()
    }
}
