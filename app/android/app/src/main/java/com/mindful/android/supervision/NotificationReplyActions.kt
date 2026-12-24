package com.mindful.android.supervision

import android.app.Notification
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.RemoteInput
import android.content.ClipDescription
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import com.mindful.android.MainActivity
import com.mindful.android.R
import java.util.UUID

internal object NotificationReplyActions {
    private const val IDENTITY = "fufujiii.n10.replyIdentity"
    private const val PUBLICATION = "fufujiii.n9.publicationId"
    private const val VERSION = "fufujiii.n9.ruleVersion"
    private const val N9_ACTIONS = "fufujiii.n9.actionIdentities"
    private const val TAG = "fufujiii_supervision_"

    fun addReplyAction(context: Context, builder: Notification.Builder, ruleId: String,
                       ruleVersion: String, publicationId: String) = N9NotificationTransactions.serialized {
        val source = NotificationReplyPolicy.Source(UUID.randomUUID().toString(), ruleId, ruleVersion, publicationId)
        val identity = NotificationReplyPolicy.identity(context.packageName, source)
        val intent = Intent(context, NotificationReplyReceiver::class.java)
            .setPackage(context.packageName).setAction(NotificationReplyPolicy.ACTION).setData(Uri.parse(identity))
        // Only this explicit, fully-bound RemoteInput PendingIntent is mutable.
        val flags = PendingIntent.FLAG_UPDATE_CURRENT or if (Build.VERSION.SDK_INT >= 31) PendingIntent.FLAG_MUTABLE else 0
        val pending = PendingIntent.getBroadcast(context, 0, intent, flags)
        val input = RemoteInput.Builder(NotificationReplyPolicy.RESULT_KEY)
            .setLabel("填写说明（仅本机）").setAllowFreeFormInput(true).build()
        val action = Notification.Action.Builder(R.drawable.ic_mindful_notification, "回复说明", pending)
            .addRemoteInput(input).setAllowGeneratedReplies(false)
            .addExtras(Bundle().apply { putString(IDENTITY, identity) })
        if (Build.VERSION.SDK_INT >= 31) action.setAuthenticationRequired(true)
        builder.addExtras(Bundle().apply { putString(IDENTITY, identity) })
        builder.addAction(action.build())
        Unit
    }

    fun source(context: Context, intent: Intent?): NotificationReplyPolicy.Source? {
        if (intent == null || intent.action != NotificationReplyPolicy.ACTION ||
            intent.component != ComponentName(context, NotificationReplyReceiver::class.java) ||
            intent.`package` != context.packageName || intent.selector != null || intent.type != null ||
            !intent.categories.isNullOrEmpty()) return null
        return NotificationReplyPolicy.parse(context.packageName, intent.dataString)
    }

    /** The only accepted ClipData is the platform RemoteInput text-results container. */
    fun replyText(intent: Intent): String? = runCatching {
        val clip = intent.clipData ?: return null
        if (clip.itemCount != 1 || clip.description.label?.toString() != "android.remoteinput.results" ||
            !clip.description.hasMimeType(ClipDescription.MIMETYPE_TEXT_INTENT)) return null
        val item = clip.getItemAt(0)
        if (item.uri != null || item.text != null || item.htmlText != null) return null
        val nested = item.intent ?: return null
        if (nested.data != null || nested.type != null || nested.selector != null || nested.clipData != null ||
            nested.component != null || nested.`package` != null || nested.action != null ||
            !nested.categories.isNullOrEmpty()) return null
        val keys = nested.extras?.keySet() ?: return null
        if (keys.any { it !in setOf("android.remoteinput.resultsData", "android.remoteinput.resultsSource") }) return null
        if (Build.VERSION.SDK_INT >= 26 &&
            !RemoteInput.getDataResultsFromIntent(intent, NotificationReplyPolicy.RESULT_KEY).isNullOrEmpty()) return null
        val results = RemoteInput.getResultsFromIntent(intent) ?: return null
        if (results.keySet() != setOf(NotificationReplyPolicy.RESULT_KEY)) return null
        (results.get(NotificationReplyPolicy.RESULT_KEY) as? CharSequence)?.toString()
    }.getOrNull()

    fun port(context: Context, store: NotificationReplyStore): NotificationReplyTransactions.Port =
        object : NotificationReplyTransactions.Port {
            override fun current(ruleId: String): NotificationReplyTransactions.Current? {
                val notification = active(context, ruleId) ?: return null
                val identity = notification.extras.getString(IDENTITY) ?: return null
                val source = NotificationReplyPolicy.parse(context.packageName, identity) ?: return null
                if (source.ruleId != ruleId || notification.extras.getString(PUBLICATION) != source.publicationId ||
                    notification.extras.getString(VERSION) != source.ruleVersion) return null
                val actions = notification.actions.orEmpty().filter { it.extras.getString(IDENTITY) == identity }
                if (actions.size != 1 || actions.single().actionIntent?.creatorPackage != context.packageName) return null
                return NotificationReplyTransactions.Current(source, identity)
            }

            override fun save(source: NotificationReplyPolicy.Source, text: String) {
                store.append(source, text, System.currentTimeMillis())
            }

            override fun receipt(source: NotificationReplyPolicy.Source, saved: Boolean) {
                // Recheck even here; never rebuild a receipt from another notification's text.
                if (!N9NotificationTransactions.permitsCurrentPublication(source.ruleId, source.publicationId)) return
                val original = active(context, source.ruleId) ?: return
                val identity = NotificationReplyPolicy.identity(context.packageName, source)
                if (original.extras.getString(IDENTITY) != identity ||
                    original.extras.getString(PUBLICATION) != source.publicationId ||
                    original.extras.getString(VERSION) != source.ruleVersion) return
                val remaining = original.actions.orEmpty().filter { action ->
                    if (action.extras.getString(IDENTITY) != identity) true else {
                        runCatching { action.actionIntent?.cancel() }
                        false
                    }
                }
                val message = if (saved) "已保存回复，仅保存在本机，尚未调整规则或发送AI"
                    else "回复未确认保存，打开应用核对"
                val extras = Bundle().apply {
                    putString(PUBLICATION, source.publicationId)
                    putString(VERSION, source.ruleVersion)
                    putStringArray(N9_ACTIONS, original.extras.getStringArray(N9_ACTIONS))
                }
                val receipt = builder(context)
                    .setSmallIcon(R.drawable.ic_mindful_notification)
                    .setContentTitle(if (saved) "本地说明已收下" else "回复未确认保存")
                    .setContentText(message).setStyle(Notification.BigTextStyle().bigText(message))
                    .addExtras(extras).setWhen(original.`when`)
                    .setAutoCancel(true).setOnlyAlertOnce(true)
                    .setSound(null).setVibrate(null).setDefaults(0)
                    .setContentIntent(openInbox(context))
                    .setVisibility(Notification.VISIBILITY_PRIVATE)
                    .setPublicVersion(builder(context).setSmallIcon(R.drawable.ic_mindful_notification)
                        .setContentTitle("FuFuJiii 本地说明").setContentText("打开应用查看本地收件")
                        .setContentIntent(openInbox(context)).setVisibility(Notification.VISIBILITY_PUBLIC).build())
                remaining.forEach { receipt.addAction(it) }
                manager(context).notify("$TAG${source.ruleId}", source.ruleId.hashCode(), receipt.build())
            }
        }

    private fun openInbox(context: Context): PendingIntent {
        val intent = Intent(context, MainActivity::class.java).setAction(Intent.ACTION_VIEW)
            .setData(Uri.parse("com.mindful.android://open/notificationReplies")).setPackage(context.packageName)
            .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
        return PendingIntent.getActivity(context, 0, intent, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
    }
    private fun manager(context: Context) = context.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
    private fun active(context: Context, ruleId: String): Notification? = manager(context).activeNotifications
        .firstOrNull { it.tag == "$TAG$ruleId" && it.id == ruleId.hashCode() }?.notification
    @Suppress("DEPRECATION")
    private fun builder(context: Context) = if (Build.VERSION.SDK_INT >= 26)
        Notification.Builder(context, SupervisionService.REMINDER_CHANNEL_ID) else Notification.Builder(context)
}
