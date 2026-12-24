package com.mindful.android.supervision

import android.app.KeyguardManager
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.Build

/** Explicit, non-exported receiver; no Activity trampoline, network, or permission changes. */
class ReminderActionReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context?, intent: Intent?) {
        if (context == null) return
        try {
            val action = NotificationActions.parse(context, intent) ?: return
            val keyguard = context.getSystemService(Context.KEYGUARD_SERVICE) as? KeyguardManager ?: return
            N9NotificationTransactions.handle(context.packageName, action, Build.VERSION.SDK_INT,
                locked = { keyguard.isKeyguardLocked || keyguard.isDeviceLocked },
                port = NotificationActions.port(context, SupervisionStore(context)))
        } catch (_: Exception) {
            // Malformed parcels, unavailable services and storage errors never become success.
            // Do not log incoming data, titles, or exception text.
        }
    }
}
