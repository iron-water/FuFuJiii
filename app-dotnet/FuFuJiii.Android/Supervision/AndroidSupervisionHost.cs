using Android.App;
using Android.App.Usage;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using FuFuJiii.Android.Device;
using FuFuJiii.Core.Supervision;

namespace FuFuJiii.Android.Supervision;

internal static class AndroidNotificationHelper
{
    public const string ActionSnooze = "io.fufujiii.dotnet.preview.ACTION_SUPERVISION_SNOOZE";
    public const string ActionAck = "io.fufujiii.dotnet.preview.ACTION_SUPERVISION_ACK";
    public const string ActionReply = "io.fufujiii.dotnet.preview.ACTION_SUPERVISION_REPLY";
    public const string ExtraRuleId = "rule_id";
    public const string ExtraRuleTitle = "rule_title";
    public const string ExtraPublicationId = "publication_id";
    public const string ExtraCallerPackage = "caller_package";

    public static void EnsureChannels(Context context)
    {
        var nm = context.GetSystemService(Context.NotificationService) as NotificationManager;
        if (nm is null) return;

        using var svcChannel = new NotificationChannel(
            N9NotificationPolicy.SupervisionServiceChannelId,
            "FuFuJiii 本机服务",
            NotificationImportance.Low)
        {
            Description = "保持本地对话、审批、提醒及可选的监督规则运行",
        };
        nm.CreateNotificationChannel(svcChannel);

        using var alertChannel = new NotificationChannel(
            N9NotificationPolicy.SupervisionChannelId,
            "FuFuJiii 监督提醒与快捷回复",
            NotificationImportance.High)
        {
            Description = "触发受限应用或任务提醒时发送的通知",
        };
        nm.CreateNotificationChannel(alertChannel);
    }

    public static Notification BuildServiceNotification(Context context, int activeRuleCount)
    {
        EnsureChannels(context);
        var launchIntent = new Intent(context, typeof(MainActivity));
        var pending = PendingIntent.GetActivity(context, 1, launchIntent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        return new Notification.Builder(context, N9NotificationPolicy.SupervisionServiceChannelId)
            .SetContentTitle("FuFuJiii 本机服务运行中")
            .SetContentText($"对话、审批与定时提醒 · 监督规则 {activeRuleCount} 条")
            .SetSmallIcon(global::Android.Resource.Drawable.IcDialogInfo)
            .SetOngoing(true)
            .SetContentIntent(pending)
            .Build();
    }

    public static void PostReminderAlert(Context context, SupervisionEvent ev)
    {
        EnsureChannels(context);
        var nm = context.GetSystemService(Context.NotificationService) as NotificationManager;
        if (nm is null) return;

        var pkg = context.PackageName ?? "io.fufujiii.dotnet.preview";
        var pubId = ev.Id;
        var notifId = N9NotificationPolicy.NotificationIdForRule(ev.RuleId);

        PendingIntent BuildActionIntent(string action, int reqCode, bool mutable)
        {
            var intent = new Intent(context, typeof(AndroidReminderActionReceiver)).SetAction(action);
            intent.PutExtra(ExtraRuleId, ev.RuleId);
            intent.PutExtra(ExtraRuleTitle, ev.Title);
            intent.PutExtra(ExtraPublicationId, pubId);
            intent.PutExtra(ExtraCallerPackage, pkg);
            var flags = PendingIntentFlags.UpdateCurrent;
            if (!mutable) flags |= PendingIntentFlags.Immutable;
            else if (OperatingSystem.IsAndroidVersionAtLeast(31)) flags |= PendingIntentFlags.Mutable;
            return PendingIntent.GetBroadcast(context, reqCode, intent, flags)!;
        }

        var snoozePending = BuildActionIntent(ActionSnooze, notifId * 10 + 1, mutable: false);
        var ackPending = BuildActionIntent(ActionAck, notifId * 10 + 2, mutable: false);
        var replyPending = BuildActionIntent(ActionReply, notifId * 10 + 3, mutable: true);

        using var remoteInput = new RemoteInput.Builder(N9NotificationPolicy.ReplyInputKey)
            .SetLabel("记录回复（仅存本机）")
            .Build();

        var snoozeAction = new Notification.Action.Builder(null, "稍后 15 分钟", snoozePending).Build();
        var ackAction = new Notification.Action.Builder(null, "知道了", ackPending).Build();
        var replyAction = new Notification.Action.Builder(null, "快捷回复", replyPending)
            .AddRemoteInput(remoteInput)
            .Build();

        var notification = new Notification.Builder(context, N9NotificationPolicy.SupervisionChannelId)
            .SetContentTitle($"监督提醒：{ev.Title}")
            .SetContentText(ev.Message)
            .SetSmallIcon(global::Android.Resource.Drawable.IcDialogAlert)
            .SetAutoCancel(true)
            .AddAction(snoozeAction)
            .AddAction(ackAction)
            .AddAction(replyAction)
            .Build();
        nm.Notify(notifId, notification);
    }
}

[Service(Name = "io.fufujiii.dotnet.preview.AgentHostService", Exported = false,
    ForegroundServiceType = ForegroundService.TypeSpecialUse)]
public sealed class AndroidSupervisionService : Service
{
    private CancellationTokenSource? _cts;
    private AgentNotifications? _notifications;
    private ForegroundReducer? _reducer;
    private long _lastPollMs;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var host = AndroidAppHost.Get(this);
        var snap = host.SupervisionStore.GetSnapshot();
        var notif = AndroidNotificationHelper.BuildServiceNotification(this,
            snap.Enabled ? snap.Rules.Count(static r => r.Enabled) : 0);
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
            StartForeground(N9NotificationPolicy.ServiceNotificationId, notif, ForegroundService.TypeSpecialUse);
        else
            StartForeground(N9NotificationPolicy.ServiceNotificationId, notif);

        if (_cts is null)
        {
            _notifications = new AgentNotifications(this, host);
            _notifications.Start();
            _ = host.Agent.InitializeAsync();
            _lastPollMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _ = Task.Run(() => PollLoopAsync(token));
        }
        return StartCommandResult.Sticky;
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        var host = AndroidAppHost.Get(this);
        var nextReminderCheck = 0L;
        while (!ct.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (SystemClock.ElapsedRealtime() >= nextReminderCheck)
            {
                try { _notifications!.DeliverReminders(); }
                catch (Exception ex) { global::Android.Util.Log.Warn("FuFuJiii", $"Reminder delivery: {ex.GetType().Name}"); }
                nextReminderCheck = SystemClock.ElapsedRealtime() + 15_000;
            }
            try
            {
                if (!host.SupervisionStore.GetSnapshot().Enabled)
                {
                    _reducer = null;
                }
                else
                {
                    _reducer ??= new ForegroundReducer(now);
                    var state = _reducer.Reduce(QueryForegroundEvents(_lastPollMs, now), now);
                    if (state.PackageName is not null)
                    {
                        var fired = host.SupervisionStore.EvaluateForeground(state.PackageName, now);
                        foreach (var ev in fired) AndroidNotificationHelper.PostReminderAlert(this, ev);
                    }
                }
            }
            catch (Exception ex) { global::Android.Util.Log.Warn("FuFuJiii", $"Supervision: {ex.GetType().Name}"); }
            _lastPollMs = now;
            try { await Task.Delay(5000, ct).ConfigureAwait(false); }
            catch (System.OperationCanceledException) { break; }
        }
    }

    private List<ForegroundEvent>? QueryForegroundEvents(long startMs, long endMs)
    {
        if (endMs <= startMs)
            return [];
        var usm = GetSystemService(Context.UsageStatsService) as UsageStatsManager;
        if (usm is null)
            return null;
        var usageEvents = usm.QueryEvents(startMs, endMs);
        if (usageEvents is null)
            return null;

        var list = new List<ForegroundEvent>();
        var ev = new UsageEvents.Event();
        while (usageEvents.HasNextEvent)
        {
            usageEvents.GetNextEvent(ev);
            ForegroundEventKind? kind = null;
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                kind = ev.EventType switch
                {
                    UsageEventType.ActivityResumed => ForegroundEventKind.Resumed,
                    UsageEventType.ActivityPaused => ForegroundEventKind.Paused,
                    UsageEventType.ActivityStopped => ForegroundEventKind.Stopped,
                    _ => null,
                };
            }
            else if (ev.EventType == UsageEventType.MoveToForeground) kind = ForegroundEventKind.Resumed;
            else if (ev.EventType == UsageEventType.MoveToBackground) kind = ForegroundEventKind.Paused;
            if (OperatingSystem.IsAndroidVersionAtLeast(28))
            {
                if (ev.EventType == UsageEventType.ScreenNonInteractive) kind = ForegroundEventKind.ScreenNonInteractive;
                if (ev.EventType == UsageEventType.KeyguardShown) kind = ForegroundEventKind.KeyguardShown;
            }
            if (kind is not null)
                list.Add(new ForegroundEvent(kind.Value, ev.PackageName, ev.TimeStamp));
        }
        return list;
    }

    public override void OnDestroy()
    {
        _notifications?.Stop();
        AndroidAppHost.Get(this).ReleaseNetworkNode();
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        base.OnDestroy();
    }

    // The supervision switch controls polling only. Chat and reminders must remain available.
    public static bool SyncServiceState(Context context, bool enabled)
    {
        try
        {
            return context.StartForegroundService(new Intent(context, typeof(AndroidSupervisionService))) is not null;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("FuFuJiii", $"Foreground service start: {ex.GetType().Name}");
            return false;
        }
    }
}

[BroadcastReceiver(Enabled = true, Exported = false)]
[IntentFilter([Intent.ActionBootCompleted])]
public sealed class AndroidSupervisionBootReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent?.Action != Intent.ActionBootCompleted)
            return;
        var host = AndroidAppHost.Get(context);
        try
        {
            var enabled = host.SupervisionStore.GetSnapshot().Enabled;
            if (enabled || host.Reminders.ListAll().Count > 0)
                AndroidSupervisionService.SyncServiceState(context, enabled);
        }
        catch (Exception ex) { global::Android.Util.Log.Warn("FuFuJiii", $"Boot restore: {ex.GetType().Name}"); }
    }
}

[BroadcastReceiver(Enabled = true, Exported = false)]
public sealed class AndroidReminderActionReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null)
            return;
        var ruleId = intent.GetStringExtra(AndroidNotificationHelper.ExtraRuleId);
        var ruleTitle = intent.GetStringExtra(AndroidNotificationHelper.ExtraRuleTitle) ?? "";
        var pubId = intent.GetStringExtra(AndroidNotificationHelper.ExtraPublicationId);
        var caller = intent.GetStringExtra(AndroidNotificationHelper.ExtraCallerPackage);
        if (!N9NotificationPolicy.ValidateActionIdentity(context.PackageName ?? "", caller, ruleId, pubId))
            return;

        var host = AndroidAppHost.Get(context);
        var nm = context.GetSystemService(Context.NotificationService) as NotificationManager;
        try
        {
            switch (intent.Action)
            {
                case AndroidNotificationHelper.ActionSnooze:
                    host.SupervisionStore.ApplyFeedback(Guid.NewGuid().ToString(), "snooze", ruleId!, 15);
                    nm?.Cancel(N9NotificationPolicy.NotificationIdForRule(ruleId!));
                    break;
                case AndroidNotificationHelper.ActionAck:
                    host.SupervisionStore.ApplyFeedback(Guid.NewGuid().ToString(), "acknowledge", ruleId!, null);
                    nm?.Cancel(N9NotificationPolicy.NotificationIdForRule(ruleId!));
                    break;
                case AndroidNotificationHelper.ActionReply:
                    var bundle = RemoteInput.GetResultsFromIntent(intent);
                    var text = bundle?.GetCharSequence(N9NotificationPolicy.ReplyInputKey);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        host.NotificationReplyStore.RecordReply(pubId!, ruleId!, ruleTitle, text);
                        nm?.Cancel(N9NotificationPolicy.NotificationIdForRule(ruleId!));
                    }
                    break;
            }
        }
        catch
        {
        }
    }
}
