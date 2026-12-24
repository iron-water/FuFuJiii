package com.mindful.android.supervision

import android.app.KeyguardManager
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

class NotificationReplyReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context?, intent: Intent?) {
        if (context == null || intent == null) return
        try {
            val source = NotificationReplyActions.source(context, intent) ?: return
            val keyguard = context.getSystemService(Context.KEYGUARD_SERVICE) as? KeyguardManager ?: return
            NotificationReplyTransactions.handle(context.packageName, source, NotificationReplyActions.replyText(intent),
                locked = { keyguard.isKeyguardLocked || keyguard.isDeviceLocked },
                port = NotificationReplyActions.port(context, NotificationReplyStore(context)))
        } catch (_: Exception) {
            // Untrusted parcels and platform/storage failures are not receipt success.
            // No raw reply, notification body, or exception text is logged.
        }
    }
}
