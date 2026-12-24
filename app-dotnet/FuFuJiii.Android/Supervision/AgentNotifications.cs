using Android.App;
using Android.Content;
using FuFuJiii.Android.Device;
using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Notifications;

namespace FuFuJiii.Android.Supervision;

internal sealed class AgentNotifications(Context context, AndroidAppHost host)
{
    private const string ApprovalChannel = "agent-approvals";
    private const string ReminderChannel = "local-reminders";
    private const int ApprovalId = 41002;
    private readonly NotificationManager _manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
    private readonly object _gate = new();

    public void Start()
    {
        _manager.CreateNotificationChannel(new NotificationChannel(ApprovalChannel, "待确认的工具操作", NotificationImportance.High));
        _manager.CreateNotificationChannel(new NotificationChannel(ReminderChannel, "本地定时提醒", NotificationImportance.High));
        host.Agent.Approvals.Changed += RefreshApproval;
        host.Agent.VisibilityChanged += RefreshApproval;
        RefreshApproval();
    }

    public void Stop()
    {
        host.Agent.Approvals.Changed -= RefreshApproval;
        host.Agent.VisibilityChanged -= RefreshApproval;
        _manager.Cancel(ApprovalId);
    }

    private PendingIntent OpenChat() => PendingIntent.GetActivity(context, 42,
        new Intent(context, typeof(MainActivity)).SetAction(MainActivity.OpenChatAction)
            .AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop), PendingIntentFlags.Immutable)!;

    private Notification.Action Decision(AgentActionProposal proposal, bool approve)
    {
        var intent = new Intent(context, typeof(AgentDecisionReceiver))
            .SetAction(approve ? AgentDecisionReceiver.Approve : AgentDecisionReceiver.Reject)
            .SetData(global::Android.Net.Uri.Parse("fufujiii://approval/" + proposal.ProposalId));
        var action = PendingIntent.GetBroadcast(context, 0, intent, PendingIntentFlags.Immutable | PendingIntentFlags.OneShot);
        var builder = new Notification.Action.Builder(null, approve ? "允许一次" : "拒绝", action);
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) builder.SetAuthenticationRequired(true);
        return builder.Build();
    }

    private void RefreshApproval()
    {
        lock (_gate)
        {
            try
            {
                var proposal = host.Agent.Approvals.Pending;
                if (proposal is null || host.Agent.Foreground || !_manager.AreNotificationsEnabled())
                {
                    _manager.Cancel(ApprovalId);
                    return;
                }
                var notification = new Notification.Builder(context, ApprovalChannel)
                    .SetSmallIcon(global::Android.Resource.Drawable.IcDialogAlert)
                    .SetContentTitle("需要确认 · " + proposal.ToolName)
                    .SetContentText(proposal.Summary)
                    .SetStyle(new Notification.BigTextStyle().BigText(proposal.Summary))
                    .SetVisibility(NotificationVisibility.Secret)
                    .SetTimeoutAfter(Math.Max(1, proposal.ExpiresAtMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                    .SetContentIntent(OpenChat())
                    .AddAction(Decision(proposal, false));
                // Opening Android permission settings requires a visible activity.
                notification.AddAction(proposal.ReviewDetails is not null || proposal.Risk == AgentToolRisk.Permission
                    ? new Notification.Action.Builder(null, "打开确认", OpenChat()).Build()
                    : Decision(proposal, true));
                _manager.Notify(ApprovalId, notification.Build());
            }
            catch (Exception ex) { global::Android.Util.Log.Warn("FuFuJiii", $"Approval notification: {ex.GetType().Name}"); }
        }
    }

    public void DeliverReminders()
    {
        if (!_manager.AreNotificationsEnabled() || _manager.GetNotificationChannel(ReminderChannel)?.Importance == NotificationImportance.None)
            return;
        host.Reminders.DeliverDue(DateTimeOffset.Now, item =>
        {
            var notification = new Notification.Builder(context, ReminderChannel)
                .SetSmallIcon(global::Android.Resource.Drawable.IcDialogInfo)
                .SetContentTitle("定时提醒").SetContentText(item.Text)
                .SetStyle(new Notification.BigTextStyle().BigText(item.Text))
                .SetVisibility(NotificationVisibility.Private).SetAutoCancel(true)
                .SetOnlyAlertOnce(true).SetContentIntent(OpenChat()).Build();
            _manager.Notify("reminder-" + item.Id, item.NotificationId, notification);
            return true;
        });
    }
}

[BroadcastReceiver(Enabled = true, Exported = false)]
public sealed class AgentDecisionReceiver : BroadcastReceiver
{
    internal const string Approve = "io.fufujiii.dotnet.preview.APPROVE";
    internal const string Reject = "io.fufujiii.dotnet.preview.REJECT";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent?.Action is not (Approve or Reject) ||
            intent.Data is not { Scheme: "fufujiii", Host: "approval", LastPathSegment: { } id }) return;
        var inbox = AndroidAppHost.Get(context).Agent.Approvals;
        var proposal = inbox.Pending;
        if (proposal is null || proposal.ProposalId != id) return;
        var approve = intent.Action == Approve;
        if (approve && (proposal.ReviewDetails is not null || proposal.Risk == AgentToolRisk.Permission ||
            (context.GetSystemService(Context.KeyguardService) as KeyguardManager)?.IsDeviceLocked != false)) return;
        inbox.Decide(id, approve ? ProposalDecision.Approved : ProposalDecision.Rejected);
    }
}
