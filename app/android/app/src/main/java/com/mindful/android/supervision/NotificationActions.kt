package com.mindful.android.supervision

import android.app.Notification
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import com.mindful.android.MainActivity
import com.mindful.android.R

internal object NotificationActions {
    private const val PUBLICATION = "fufujiii.n9.publicationId"
    private const val VERSION = "fufujiii.n9.ruleVersion"
    private const val IDENTITIES = "fufujiii.n9.actionIdentities"
    private const val TAG_PREFIX = "fufujiii_supervision_"

    fun openSupervision(context: Context): PendingIntent {
        val intent = Intent(context, MainActivity::class.java)
            .setAction(Intent.ACTION_VIEW)
            .setData(Uri.parse("com.mindful.android://open/supervision"))
            .setPackage(context.packageName)
            .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
        return PendingIntent.getActivity(context, 0, intent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
    }

    fun publicSummary(context: Context, channel: String, ongoing: Boolean = false): Notification =
        builder(context, channel)
            .setSmallIcon(R.drawable.ic_mindful_notification)
            .setContentTitle("FuFuJiii 监督提醒")
            .setContentText(if (ongoing) "监督服务正在运行" else "打开应用查看提醒")
            .setContentIntent(openSupervision(context))
            .setVisibility(Notification.VISIBILITY_PUBLIC)
            .build()

    /** Called only after the existing notification permission/channel gates succeeded. */
    fun publish(context: Context, store: SupervisionStore, rule: SupervisionRules.Rule,
                event: SupervisionRules.Event): Boolean = N9NotificationTransactions.serialized {
        // Keep the actual rule snapshot/version pair; never bind an old event to a new rule.
        if (event.ruleId != rule.id || !store.enabled() ||
            store.rules().firstOrNull { it.id == rule.id } != rule) return@serialized false
        val version = store.ruleStates(event.atMs).firstOrNull { it.ruleId == rule.id }?.ruleVersion
            ?: return@serialized false
        val currentRules = store.rules()
        if (currentRules.firstOrNull { it.id == rule.id } != rule) return@serialized false
        val actions = N9NotificationPolicy.actions(rule.id, rule.kind, version, event.id)
        val identities = actions.map { N9NotificationPolicy.identity(context.packageName, it) }
        val notification = builder(context, SupervisionService.REMINDER_CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_mindful_notification)
            .setContentTitle(event.title)
            .setContentText(event.message)
            .setStyle(Notification.BigTextStyle().bigText(event.message))
            .setContentIntent(openSupervision(context))
            .setVisibility(Notification.VISIBILITY_PRIVATE)
            .setPublicVersion(publicSummary(context, SupervisionService.REMINDER_CHANNEL_ID))
            .setAutoCancel(true)
            .setPriority(Notification.PRIORITY_HIGH)
            .addExtras(Bundle().apply {
                putString(PUBLICATION, event.id)
                putString(VERSION, version)
                putStringArray(IDENTITIES, identities.toTypedArray())
            })
        if (N9NotificationPolicy.mutatesDirectly(Build.VERSION.SDK_INT)) {
            actions.forEachIndexed { index, action ->
                val intent = Intent(context, ReminderActionReceiver::class.java)
                    .setPackage(context.packageName)
                    .setAction(N9NotificationPolicy.ACTION)
                    .setData(Uri.parse(identities[index]))
                val pending = PendingIntent.getBroadcast(context, 0, intent,
                    PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
                val actionBuilder = Notification.Action.Builder(R.drawable.ic_mindful_notification, action.label, pending)
                if (Build.VERSION.SDK_INT >= 31) actionBuilder.setAuthenticationRequired(true)
                notification.addAction(actionBuilder.build())
            }
        } else {
            notification.addAction(Notification.Action.Builder(R.drawable.ic_mindful_notification,
                "进入应用确认", openSupervision(context)).build())
        }
        // A reply affordance must not prevent the existing reminder from being posted.
        runCatching { NotificationReplyActions.addReplyAction(context, notification, rule.id, version, event.id) }
        manager(context).notify(tag(rule.id), rule.id.hashCode(), notification.build())
        N9NotificationTransactions.published(rule.id, event.id, currentRules.map { it.id }.toSet())
        true
    }

    fun parse(context: Context, intent: Intent?): N9NotificationPolicy.Action? {
        if (intent == null || intent.action != N9NotificationPolicy.ACTION ||
            intent.component != ComponentName(context, ReminderActionReceiver::class.java) ||
            intent.`package` != context.packageName || intent.selector != null || intent.clipData != null ||
            intent.type != null || !intent.categories.isNullOrEmpty() ||
            intent.extras?.isEmpty == false) return null
        return N9NotificationPolicy.parse(context.packageName, intent.dataString)
    }

    fun port(context: Context, store: SupervisionStore): N9NotificationTransactions.Port = object : N9NotificationTransactions.Port {
        override fun current(ruleId: String): N9NotificationTransactions.Current? {
            val notification = active(context, ruleId) ?: return null
            val extras = notification.extras ?: return null
            return N9NotificationTransactions.Current(extras.getString(PUBLICATION) ?: return null,
                extras.getString(VERSION) ?: return null,
                extras.getStringArray(IDENTITIES)?.toSet() ?: emptySet())
        }

        override fun apply(request: SupervisionStore.FeedbackRequest) {
            store.applyFeedback(request, System.currentTimeMillis())
        }

        override fun cancel(ruleId: String) { manager(context).cancel(tag(ruleId), ruleId.hashCode()) }

        override fun failure(ruleId: String) {
            val original = active(context, ruleId) ?: return
            // Retain the same publication and app entry, but fail closed on further broadcasts.
            // Don't retry a possibly memory-only Store success via the notification action.
            original.actions?.forEach { action -> runCatching { action.actionIntent?.cancel() } }
            val extras = Bundle().apply {
                putString(PUBLICATION, original.extras.getString(PUBLICATION))
                putString(VERSION, original.extras.getString(VERSION))
                putStringArray(IDENTITIES, emptyArray<String>())
            }
            val failed = builder(context, SupervisionService.REMINDER_CHANNEL_ID)
                .setSmallIcon(R.drawable.ic_mindful_notification)
                .setContentTitle("操作结果未核实")
                .setContentText("请打开监督页核对当前状态；通知操作未确认成功。")
                .setStyle(Notification.BigTextStyle().bigText("请打开监督页核对当前状态；通知操作未确认成功。"))
                .addExtras(extras)
                .setWhen(original.`when`)
                .setAutoCancel(true)
                .setContentIntent(openSupervision(context))
                .setVisibility(Notification.VISIBILITY_PRIVATE)
                .setPublicVersion(publicSummary(context, SupervisionService.REMINDER_CHANNEL_ID))
                .setOnlyAlertOnce(true)
                .setSound(null).setVibrate(null).setDefaults(0)
                .build()
            manager(context).notify(tag(ruleId), ruleId.hashCode(), failed)
        }
    }

    fun cancelAll(context: Context) = N9NotificationTransactions.serialized {
        val manager = manager(context)
        manager.activeNotifications.filter { it.tag?.startsWith(TAG_PREFIX) == true }
            .forEach {
                val ruleId = it.tag!!.removePrefix(TAG_PREFIX)
                it.notification.extras?.getString(PUBLICATION)?.let { publication ->
                    N9NotificationTransactions.retired(ruleId, publication)
                }
                manager.cancel(it.tag, it.id)
            }
    }

    private fun active(context: Context, ruleId: String): Notification? = manager(context).activeNotifications
        .firstOrNull { it.tag == tag(ruleId) && it.id == ruleId.hashCode() }?.notification
    private fun tag(ruleId: String) = "$TAG_PREFIX$ruleId"
    private fun manager(context: Context) = context.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
    @Suppress("DEPRECATION")
    private fun builder(context: Context, channel: String) =
        if (Build.VERSION.SDK_INT >= 26) Notification.Builder(context, channel) else Notification.Builder(context)
}
