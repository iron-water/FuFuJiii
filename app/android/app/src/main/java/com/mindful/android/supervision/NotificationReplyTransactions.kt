package com.mindful.android.supervision

/** Same lock as N9; no reply can overwrite a replacement/retired feedback notification. */
internal object NotificationReplyTransactions {
    data class Current(val source: NotificationReplyPolicy.Source, val identity: String)
    enum class Outcome { IGNORED, SAVED, FAILED }
    interface Port {
        fun current(ruleId: String): Current?
        fun save(source: NotificationReplyPolicy.Source, text: String)
        fun receipt(source: NotificationReplyPolicy.Source, saved: Boolean)
    }
    // Bounded reply metadata only, not unlimited replay protection or rule state.
    // N9 feedback remains actionable. All accesses occur under N9's serial lock.
    const val INTERACTION_LIMIT = 200
    private val consumed = object : LinkedHashMap<String, String>(INTERACTION_LIMIT, 0.75f, true) {
        override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, String>?): Boolean = size > INTERACTION_LIMIT
    }

    fun handle(owner: String, source: NotificationReplyPolicy.Source, text: String?,
               locked: () -> Boolean, port: Port): Outcome = N9NotificationTransactions.serialized {
        fun matches(): Boolean {
            if (consumed[source.ruleId] == source.id ||
                !N9NotificationTransactions.permitsCurrentPublication(source.ruleId, source.publicationId)) return false
            val current = port.current(source.ruleId) ?: return false
            return current.source == source && current.identity == NotificationReplyPolicy.identity(owner, source)
        }
        try {
            NotificationReplyPolicy.validateSource(source)
            if (locked() || !matches() || locked()) return@serialized Outcome.IGNORED
            val saved = try {
                if (text == null) throw NotificationReplyPolicy.Failure("invalid_argument")
                port.save(source, NotificationReplyPolicy.text(text))
                true
            } catch (_: Exception) { false }
            val stillCurrent = runCatching { matches() }.getOrDefault(false)
            consumed[source.ruleId] = source.id
            if (stillCurrent) port.receipt(source, saved)
            if (saved) Outcome.SAVED else Outcome.FAILED
        } catch (_: Exception) { Outcome.FAILED }
    }
}
