using FuFuJiii.Core.Momentum;
using FuFuJiii.Core.Notifications;
using FuFuJiii.Core.Sandbox;
using FuFuJiii.Core.Shizuku;
using FuFuJiii.Core.Supervision;

namespace FuFuJiii.Core.Agent;

public sealed record DeviceStatusSnapshot(
    string Model,
    string Manufacturer,
    int SdkInt,
    string PrimaryAbi,
    bool UsageAccessGranted,
    bool NotificationsGranted,
    bool OverlayGranted,
    bool ExactAlarmsGranted,
    bool AccessibilityEnabled)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["model"] = Model,
        ["manufacturer"] = Manufacturer,
        ["sdkInt"] = SdkInt,
        ["primaryAbi"] = PrimaryAbi,
        ["usageAccessGranted"] = UsageAccessGranted,
        ["notificationsGranted"] = NotificationsGranted,
        ["overlayGranted"] = OverlayGranted,
        ["exactAlarmsGranted"] = ExactAlarmsGranted,
        ["accessibilityEnabled"] = AccessibilityEnabled,
    };
}

public sealed record AppUsageEntry(string PackageName, string Label, long ScreenTimeMs);

public sealed record UsageTodaySnapshot(
    bool PermissionGranted,
    long TotalScreenTimeMs,
    IReadOnlyList<AppUsageEntry> TopApps,
    string? Error = null)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["permissionGranted"] = PermissionGranted,
        ["totalScreenTimeMs"] = TotalScreenTimeMs,
        ["topApps"] = TopApps.Select(static a => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["packageName"] = a.PackageName,
            ["label"] = a.Label,
            ["screenTimeMs"] = a.ScreenTimeMs,
        }).ToList(),
        ["error"] = Error,
    };
}

public interface IAgentSupervisionPort
{
    Task<SupervisionSnapshot> GetSnapshotAsync(CancellationToken ct = default);
    Task<SupervisionDraft> PrepareRulesAsync(IReadOnlyList<SupervisionRule> rules, CancellationToken ct = default);
    Task<SupervisionSnapshot> CommitDraftAsync(IReadOnlyList<SupervisionRule> rules, string? expectedVersion, CancellationToken ct = default);
    Task<SupervisionFeedback> ApplyFeedbackAsync(string operationId, string action, string ruleId, int? minutes, CancellationToken ct = default);
    Task<SupervisionSnapshot> SetEnabledAsync(bool enabled, CancellationToken ct = default);
}

public interface IAgentNotificationPort
{
    Task<NotificationReplySummary> GetSummaryAsync(CancellationToken ct = default);
    Task<NotificationReplyItem> MarkReviewedAsync(string id, CancellationToken ct = default);
}

public interface IAgentDevicePort
{
    Task<DeviceStatusSnapshot> GetDeviceStatusAsync(CancellationToken ct = default);
}

public interface IAgentUsagePort
{
    Task<UsageTodaySnapshot> GetTodayUsageAsync(CancellationToken ct = default);
}

public interface IAgentShizukuPort
{
    Task<ShizukuSnapshot> GetStatusAsync(CancellationToken ct = default);
}

public interface IAgentPermissionPort
{
    Task<bool> OpenCapabilitySettingsAsync(string capability, CancellationToken ct = default);
}

public interface IAgentSandboxPort
{
    Task<SandboxStatus> GetStatusAsync(CancellationToken ct = default);
    Task<SandboxStatus> InstallAsync(CancellationToken ct = default);
    Task<LedgerEntry> ExecuteAsync(string executionId, IReadOnlyList<string> argv, string cwd, long timeoutMs, CancellationToken ct = default);
    Task<LedgerEntry> CancelAsync(string executionId, CancellationToken ct = default);
}

public interface IAgentMomentumPort
{
    Task<MomentumSnapshot> GetSnapshotAsync(CancellationToken ct = default);
    Task<Commitment> CreateCommitmentAsync(string operationId, string title, string ruleText, string verification, IReadOnlyList<string> linkedRuleIds, CancellationToken ct = default);
    Task<PendingVerdict> RaiseVerdictAsync(string operationId, string commitmentId, string source, IReadOnlyList<string> evidenceIds, CancellationToken ct = default);
    Task<Verdict> DecideVerdictAsync(string operationId, string pendingVerdictId, string outcome, string? precedentId, string? precedentDescription, CancellationToken ct = default);
    Task<Commitment> ArchiveCommitmentAsync(string operationId, string commitmentId, CancellationToken ct = default);
}

public interface ISecretStore
{
    string? ReadApiKey();
    bool HasApiKey();
    void RememberApiKey(string apiKey);
    void ForgetApiKey();
}

public sealed record AgentPorts(
    IAgentSupervisionPort Supervision,
    IAgentNotificationPort Notifications,
    IAgentDevicePort Device,
    IAgentUsagePort Usage,
    IAgentShizukuPort Shizuku,
    IAgentPermissionPort Permissions,
    IAgentSandboxPort Sandbox,
    IAgentMomentumPort Momentum);

/// <summary>Default in-process adapters connecting pure stores directly to AgentPorts.</summary>
public sealed class StoreSupervisionPort(SupervisionStore store, Action<bool>? onEnabledChanged = null) : IAgentSupervisionPort
{
    public Task<SupervisionSnapshot> GetSnapshotAsync(CancellationToken ct = default) => Task.FromResult(store.GetSnapshot());
    public Task<SupervisionDraft> PrepareRulesAsync(IReadOnlyList<SupervisionRule> rules, CancellationToken ct = default) => Task.FromResult(store.PrepareDraft(rules));
    public Task<SupervisionSnapshot> CommitDraftAsync(IReadOnlyList<SupervisionRule> rules, string? expectedVersion, CancellationToken ct = default) => Task.FromResult(store.CommitDraft(rules, expectedVersion));
    public Task<SupervisionFeedback> ApplyFeedbackAsync(string operationId, string action, string ruleId, int? minutes, CancellationToken ct = default) => Task.FromResult(store.ApplyFeedback(operationId, action, ruleId, minutes));
    public Task<SupervisionSnapshot> SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        var snap = store.SetEnabled(enabled);
        onEnabledChanged?.Invoke(enabled);
        return Task.FromResult(snap);
    }
}

public sealed class StoreNotificationPort(NotificationReplyStore store) : IAgentNotificationPort
{
    public Task<NotificationReplySummary> GetSummaryAsync(CancellationToken ct = default) => Task.FromResult(store.GetSummary());
    public Task<NotificationReplyItem> MarkReviewedAsync(string id, CancellationToken ct = default) => Task.FromResult(store.MarkReviewed(id));
}

public sealed class StoreMomentumPort(MomentumStore store) : IAgentMomentumPort
{
    public Task<MomentumSnapshot> GetSnapshotAsync(CancellationToken ct = default) => Task.FromResult(store.GetSnapshot());
    public Task<Commitment> CreateCommitmentAsync(string operationId, string title, string ruleText, string verification, IReadOnlyList<string> linkedRuleIds, CancellationToken ct = default) =>
        Task.FromResult(store.CreateCommitment(operationId, title, ruleText, verification, linkedRuleIds));
    public Task<PendingVerdict> RaiseVerdictAsync(string operationId, string commitmentId, string source, IReadOnlyList<string> evidenceIds, CancellationToken ct = default) =>
        Task.FromResult(store.RaiseVerdict(operationId, commitmentId, source, evidenceIds));
    public Task<Verdict> DecideVerdictAsync(string operationId, string pendingVerdictId, string outcome, string? precedentId, string? precedentDescription, CancellationToken ct = default) =>
        Task.FromResult(store.DecideVerdict(operationId, pendingVerdictId, outcome, precedentId, precedentDescription));
    public Task<Commitment> ArchiveCommitmentAsync(string operationId, string commitmentId, CancellationToken ct = default) =>
        Task.FromResult(store.ArchiveCommitment(operationId, commitmentId));
}

public sealed class ManagerSandboxPort : IAgentSandboxPort
{
    private readonly SandboxManagerCore _manager;
    public string SessionId { get; }

    public string ProjectId { get; }

    public ManagerSandboxPort(SandboxManagerCore manager, string sessionId, string projectId)
    {
        _manager = manager;
        SessionId = sessionId;
        ProjectId = projectId;
    }

    public Task<SandboxStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(_manager.GetStatus());
    public string WorkspaceRoot => _manager.GetWorkspaceRoot(ProjectId);
    public Task<SandboxStatus> InstallAsync(CancellationToken ct = default) => Task.Run(() => _manager.InstallRuntime(ct), ct);

    public async Task<LedgerEntry> ExecuteAsync(string executionId, IReadOnlyList<string> argv, string cwd, long timeoutMs, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var entry = _manager.StartExecution(SessionId, executionId, argv, cwd, timeoutMs, ProjectId);
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs + 65_000);
        while (!entry.IsTerminal)
        {
            if (ct.IsCancellationRequested || DateTimeOffset.UtcNow > deadline)
                return await CancelAsync(executionId, CancellationToken.None).ConfigureAwait(false);
            // Cancellation must reach the process supervisor even if it arrives during the wait.
            await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
            entry = _manager.GetExecution(SessionId, executionId);
        }
        return entry;
    }

    public async Task<LedgerEntry> CancelAsync(string executionId, CancellationToken ct = default)
    {
        var entry = _manager.CancelExecution(SessionId, executionId);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(4);
        while (!entry.IsTerminal && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
            entry = _manager.GetExecution(SessionId, executionId);
        }
        return entry;
    }
}
