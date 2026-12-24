using FuFuJiii.Core.Momentum;
using FuFuJiii.Core.Notifications;
using FuFuJiii.Core.Sandbox;
using FuFuJiii.Core.Storage;
using FuFuJiii.Core.Supervision;

namespace FuFuJiii.Core.Agent;

public sealed record ToolStepOutcome(
    AgentActionProposal? PendingProposal,
    AgentToolResult? Result);

/// <summary>
/// Strict local execution gate for all 20 FuFuJiii agent tools:
/// - Read/Draft execute directly and return verified facts.
/// - Write/Permission require a 2-minute confirmation token, single-write lock (write_busy),
///   and canonical baseline re-verification (stale) before mutating local state.
/// - Enforces privacy boundaries: notification text never enters model facts; sandbox output
///   sent to the model is capped at 16 KiB UTF-8 safe prefix.
/// </summary>
public sealed class AgentToolRunner
{
    public const long ProposalTtlMs = 120_000;
    public const int MaxSandboxModelOutputBytes = 16 * 1024;

    private readonly AgentToolRegistry _registry;
    private readonly AgentPorts _ports;
    private readonly Func<long> _clock;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _proposalGate = new();
    private AgentActionProposal? _activeProposal;
    private string? _activeSupervisionBaseVersion;
    private bool _executing;

    public AgentToolRegistry Registry => _registry;
    public AgentProgressGuard ProgressGuard { get; } = new();

    public AgentActionProposal? ActiveProposal
    {
        get
        {
            lock (_proposalGate)
                return _activeProposal;
        }
    }

    public AgentToolRunner(AgentToolRegistry registry, AgentPorts ports, Func<long>? clock = null)
    {
        _registry = registry;
        _ports = ports;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public async Task<ToolStepOutcome> StepAsync(AgentToolCall rawCall, CancellationToken ct = default)
    {
        AgentToolCall call;
        try
        {
            call = _registry.ValidateCall(rawCall);
            ProgressGuard.RecordOrThrow(call.ToolName, call.Arguments);
        }
        catch (AgentProtocolException ex)
        {
            return new ToolStepOutcome(null, Fail(rawCall, ex.Code, ex.Message));
        }

        var def = _registry.GetDefinition(call.ToolName);
        if (def.Risk is AgentToolRisk.Read or AgentToolRisk.Draft)
        {
            var res = await ExecuteReadOrDraftAsync(call, ct).ConfigureAwait(false);
            ProgressGuard.Observe(call, res);
            return new ToolStepOutcome(null, res);
        }

        lock (_proposalGate)
        {
            if (_executing || _activeProposal is not null)
            {
                if (_activeProposal is not null && _clock() >= _activeProposal.ExpiresAtMs)
                {
                    _activeProposal = null;
                    _activeSupervisionBaseVersion = null;
                }
                else
                {
                    return new ToolStepOutcome(null, Fail(call, "write_busy", "已有写操作等待确认或正在执行。"));
                }
            }
        }

        var (baseline, supVersion) = await CaptureBaselineAsync(call.ToolName, ct).ConfigureAwait(false);
        var now = _clock();
        var proposal = new AgentActionProposal(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString("N"),
            call.ToolCallId,
            call.ToolName,
            def.Risk,
            DescribeProposal(call),
            call.Arguments,
            baseline,
            now,
            now + ProposalTtlMs);

        lock (_proposalGate)
        {
            if (_executing || _activeProposal is not null)
                return new ToolStepOutcome(null, Fail(call, "write_busy", "已有写操作等待确认或正在执行。"));
            _activeProposal = proposal;
            _activeSupervisionBaseVersion = supVersion;
        }

        return new ToolStepOutcome(proposal, null);
    }

    public async Task<AgentToolResult> ConfirmAsync(string proposalId, string confirmationToken, CancellationToken ct = default)
    {
        AgentActionProposal proposal;
        string? supVersion;
        lock (_proposalGate)
        {
            if (_activeProposal is null ||
                !string.Equals(_activeProposal.ProposalId, proposalId, StringComparison.Ordinal) ||
                !string.Equals(_activeProposal.ConfirmationToken, confirmationToken, StringComparison.Ordinal))
            {
                return new AgentToolResult(proposalId, "unknown", false, "rejected", "无效或已失效的确认令牌。", new Dictionary<string, object?>(), "invalid_token");
            }

            proposal = _activeProposal;
            supVersion = _activeSupervisionBaseVersion;
            if (_clock() >= proposal.ExpiresAtMs)
            {
                _activeProposal = null;
                _activeSupervisionBaseVersion = null;
                return new AgentToolResult(proposal.ToolCallId, proposal.ToolName, false, "expired", "操作确认已过期（超过 2 分钟），未执行。", new Dictionary<string, object?>(), "expired");
            }

            if (_executing)
                return new AgentToolResult(proposal.ToolCallId, proposal.ToolName, false, "rejected", "已有写操作正在执行。", new Dictionary<string, object?>(), "write_busy");
            _executing = true;
        }

        var acquired = false;
        try
        {
            acquired = await _writeLock.WaitAsync(0, ct).ConfigureAwait(false);
            if (!acquired)
                return new AgentToolResult(proposal.ToolCallId, proposal.ToolName, false, "rejected", "已有写操作正在执行。", new Dictionary<string, object?>(), "write_busy");
            var (currentBaseline, _) = await CaptureBaselineAsync(proposal.ToolName, ct).ConfigureAwait(false);
            if (!string.Equals(currentBaseline, proposal.BaselineFingerprint, StringComparison.Ordinal))
            {
                return new AgentToolResult(
                    proposal.ToolCallId,
                    proposal.ToolName,
                    false,
                    "stale",
                    "本机状态在确认期间发生变化，操作已中止以防覆盖。",
                    new Dictionary<string, object?>(StringComparer.Ordinal) { ["stale"] = true },
                    "stale");
            }

            return await ExecuteWriteOrPermissionAsync(proposal, supVersion, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_proposalGate)
            {
                _activeProposal = null;
                _activeSupervisionBaseVersion = null;
                _executing = false;
            }
            if (acquired) _writeLock.Release();
        }
    }

    public AgentToolResult Cancel(string proposalId, string reason = "机主取消了该操作。")
    {
        lock (_proposalGate)
        {
            if (_activeProposal is null || !string.Equals(_activeProposal.ProposalId, proposalId, StringComparison.Ordinal))
            {
                return new AgentToolResult(proposalId, "unknown", false, "cancelled", "没有待确认的匹配提案。", new Dictionary<string, object?>(), "invalid_proposal");
            }
            var proposal = _activeProposal;
            _activeProposal = null;
            _activeSupervisionBaseVersion = null;
            return new AgentToolResult(
                proposal.ToolCallId,
                proposal.ToolName,
                false,
                "cancelled",
                reason,
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["cancelled"] = true },
                "cancelled");
        }
    }

    private async Task<AgentToolResult> ExecuteReadOrDraftAsync(AgentToolCall call, CancellationToken ct)
    {
        try
        {
            switch (call.ToolName)
            {
                case "sandbox.status":
                {
                    var status = await _ports.Sandbox.GetStatusAsync(ct).ConfigureAwait(false);
                    return Ok(call, $"沙盒状态：{status.State}（{status.Abi}）", status.ToMap());
                }
                case "device.status":
                {
                    var status = await _ports.Device.GetDeviceStatusAsync(ct).ConfigureAwait(false);
                    return Ok(call, $"设备 {status.Manufacturer} {status.Model} (API {status.SdkInt})", status.ToMap());
                }
                case "device.shizuku_status":
                case "shizuku.status":
                {
                    var snap = await _ports.Shizuku.GetStatusAsync(ct).ConfigureAwait(false);
                    return Ok(call, $"Shizuku 状态：{snap.State}", snap.ToMap());
                }
                case "supervision.snapshot":
                {
                    var snap = await _ports.Supervision.GetSnapshotAsync(ct).ConfigureAwait(false);
                    return Ok(call, $"监督{(snap.Enabled ? "已开启" : "未开启")}，共 {snap.Rules.Count} 条规则。", snap.ToMap());
                }
                case "notification.summary":
                {
                    var summary = await _ports.Notifications.GetSummaryAsync(ct).ConfigureAwait(false);
                    return Ok(call, $"通知回复共 {summary.TotalCount} 条（未审阅 {summary.UnreviewedCount} 条）。", summary.ToModelFacts());
                }
                case "usage.today":
                {
                    var usage = await _ports.Usage.GetTodayUsageAsync(ct).ConfigureAwait(false);
                    var mins = usage.TotalScreenTimeMs / 60_000;
                    return Ok(call, usage.PermissionGranted ? $"今日屏幕使用约 {mins} 分钟。" : "未授予使用情况访问权限。", usage.ToMap());
                }
                case "momentum.snapshot":
                {
                    var snap = await _ports.Momentum.GetSnapshotAsync(ct).ConfigureAwait(false);
                    var active = snap.Commitments.Count(static c => c.Status == "active");
                    var pending = snap.PendingVerdicts.Count(static p => p.Status == "pending");
                    return Ok(call, $"Momentum：活跃承诺 {active} 条，待判决 {pending} 项。", snap.ToMap());
                }
                case "supervision.prepare_rules":
                {
                    var rules = ExtractRules(call.Arguments);
                    var draft = await _ports.Supervision.PrepareRulesAsync(rules, ct).ConfigureAwait(false);
                    return Ok(call, $"草稿校验通过：新增 {draft.AddedIds.Count}，更新 {draft.UpdatedIds.Count}，移除 {draft.RemovedIds.Count}。", draft.ToMap());
                }
                default:
                    return Fail(call, "unknown_tool", "未支持的工具。");
            }
        }
        catch (Exception ex)
        {
            return MapException(call.ToolCallId, call.ToolName, ex);
        }
    }

    private async Task<AgentToolResult> ExecuteWriteOrPermissionAsync(
        AgentActionProposal proposal,
        string? expectedSupervisionVersion,
        CancellationToken ct)
    {
        var call = new AgentToolCall(proposal.ToolCallId, proposal.ToolName, proposal.Arguments);
        try
        {
            switch (proposal.ToolName)
            {
                case "sandbox.install":
                {
                    var status = await _ports.Sandbox.InstallAsync(ct).ConfigureAwait(false);
                    return Ok(call, $"沙盒运行时已就绪：{status.RuntimeVersion}", status.ToMap());
                }
                case "sandbox.execute":
                {
                    var argv = ((IEnumerable<object?>)proposal.Arguments["argv"]!).Cast<string>().ToList();
                    var cwd = (string)proposal.Arguments["cwd"]!;
                    var timeoutMs = Convert.ToInt64(proposal.Arguments["timeoutMs"]!);
                    var execId = proposal.ProposalId;
                    var entry = await _ports.Sandbox.ExecuteAsync(execId, argv, cwd, timeoutMs, ct).ConfigureAwait(false);
                    var modelOutput = FuFuJiiiText.Utf8Prefix(entry.Output.Text, MaxSandboxModelOutputBytes);
                    var modelTruncated = entry.Output.Truncated || modelOutput.Length < entry.Output.Text.Length;
                    var facts = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["executionId"] = entry.Key.ExecutionId,
                        ["state"] = entry.State,
                        ["exitCode"] = entry.ExitCode,
                        ["output"] = modelOutput,
                        ["truncated"] = modelTruncated,
                        ["droppedBytes"] = entry.Output.DroppedBytes,
                        ["cleanup"] = entry.Cleanup,
                        ["error"] = entry.Error,
                    };
                    var localOnly = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["fullOutput"] = entry.Output.Text,
                    };
                    var ok = entry.State == "exited" && entry.ExitCode == 0 && entry.Error is null;
                    var summary = ok
                        ? "沙盒命令执行完成（退出码 0）。"
                        : $"沙盒命令结束：状态={entry.State}，退出码={entry.ExitCode?.ToString() ?? "无"}。";
                    return new AgentToolResult(call.ToolCallId, call.ToolName, ok, entry.State, summary, facts, entry.Error, localOnly);
                }
                case "supervision.commit_draft":
                {
                    var rules = ExtractRules(proposal.Arguments);
                    var snap = await _ports.Supervision.CommitDraftAsync(rules, expectedSupervisionVersion, ct).ConfigureAwait(false);
                    return Ok(call, $"已提交 {snap.Rules.Count} 条监督规则（版本 {snap.RulesVersion}）。", snap.ToMap());
                }
                case "supervision.apply_feedback":
                {
                    var action = (string)proposal.Arguments["action"]!;
                    var ruleId = (string)proposal.Arguments["ruleId"]!;
                    int? minutes = proposal.Arguments.TryGetValue("minutes", out var mObj) && mObj is not null
                        ? Convert.ToInt32(mObj) : null;
                    var fb = await _ports.Supervision.ApplyFeedbackAsync(proposal.ProposalId, action, ruleId, minutes, ct).ConfigureAwait(false);
                    return Ok(call, $"已对规则 {ruleId} 应用反馈 {action}。", fb.ToMap());
                }
                case "supervision.set_enabled":
                {
                    var enabled = (bool)proposal.Arguments["enabled"]!;
                    var snap = await _ports.Supervision.SetEnabledAsync(enabled, ct).ConfigureAwait(false);
                    return Ok(call, enabled ? "已开启本机监督。" : "已关闭本机监督。", snap.ToMap());
                }
                case "notification.mark_reviewed":
                {
                    var id = (string)proposal.Arguments["id"]!;
                    var item = await _ports.Notifications.MarkReviewedAsync(id, ct).ConfigureAwait(false);
                    return Ok(call, $"已将通知回复 {item.Id} 标记为已审阅。", item.ToMetadataMap(), item.ToLocalMap());
                }
                case "momentum.create_commitment":
                {
                    var title = (string)proposal.Arguments["title"]!;
                    var ruleText = (string)proposal.Arguments["ruleText"]!;
                    var verification = (string)proposal.Arguments["verification"]!;
                    var linked = ((IEnumerable<object?>)proposal.Arguments["linkedRuleIds"]!).Cast<string>().ToList();
                    var item = await _ports.Momentum.CreateCommitmentAsync(proposal.ProposalId, title, ruleText, verification, linked, ct).ConfigureAwait(false);
                    return Ok(call, $"已创建承诺「{item.Title}」。", item.ToMap());
                }
                case "momentum.raise_verdict":
                {
                    var commitmentId = (string)proposal.Arguments["commitmentId"]!;
                    var source = (string)proposal.Arguments["source"]!;
                    var evidence = ((IEnumerable<object?>)proposal.Arguments["evidenceIds"]!).Cast<string>().ToList();
                    var pv = await _ports.Momentum.RaiseVerdictAsync(proposal.ProposalId, commitmentId, source, evidence, ct).ConfigureAwait(false);
                    return Ok(call, $"已发起待判决项 {pv.Id}。", pv.ToMap());
                }
                case "momentum.decide_verdict":
                {
                    var pendingId = (string)proposal.Arguments["pendingVerdictId"]!;
                    var outcome = (string)proposal.Arguments["outcome"]!;
                    var precId = proposal.Arguments.TryGetValue("precedentId", out var pid) ? pid as string : null;
                    var precDesc = proposal.Arguments.TryGetValue("precedentDescription", out var pd) ? pd as string : null;
                    var verdict = await _ports.Momentum.DecideVerdictAsync(proposal.ProposalId, pendingId, outcome, precId, precDesc, ct).ConfigureAwait(false);
                    return Ok(call, outcome == "violation" ? "已裁决为违规并归档承诺。" : "已确立永久判例并保留承诺。", verdict.ToMap());
                }
                case "momentum.archive_commitment":
                {
                    var commitmentId = (string)proposal.Arguments["commitmentId"]!;
                    var item = await _ports.Momentum.ArchiveCommitmentAsync(proposal.ProposalId, commitmentId, ct).ConfigureAwait(false);
                    return Ok(call, $"已归档承诺「{item.Title}」。", item.ToMap());
                }
                case "permission.open":
                {
                    var capability = (string)proposal.Arguments["capability"]!;
                    var opened = await _ports.Permissions.OpenCapabilitySettingsAsync(capability, ct).ConfigureAwait(false);
                    return new AgentToolResult(
                        call.ToolCallId,
                        call.ToolName,
                        opened,
                        opened ? "opened" : "failed",
                        opened ? $"已打开 {capability} 权限设置页。" : $"无法打开 {capability} 权限设置页。",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["capability"] = capability,
                            ["opened"] = opened,
                        },
                        opened ? null : "open_settings_failed");
                }
                default:
                    return Fail(call, "unknown_tool", "未支持的工具。");
            }
        }
        catch (Exception ex)
        {
            return MapException(call.ToolCallId, call.ToolName, ex);
        }
    }

    private async Task<(string Fingerprint, string? SupervisionVersion)> CaptureBaselineAsync(string toolName, CancellationToken ct)
    {
        if (toolName.StartsWith("supervision.", StringComparison.Ordinal))
        {
            var snap = await _ports.Supervision.GetSnapshotAsync(ct).ConfigureAwait(false);
            return (FuFuJiiiJson.Canonical(new { snap.Enabled, snap.RulesVersion, snoozed = snap.SnoozedUntilMs }), snap.RulesVersion);
        }
        if (toolName.StartsWith("momentum.", StringComparison.Ordinal))
        {
            var snap = await _ports.Momentum.GetSnapshotAsync(ct).ConfigureAwait(false);
            return (FuFuJiiiJson.Canonical(snap.ToMap()), null);
        }
        if (toolName.StartsWith("notification.", StringComparison.Ordinal))
        {
            var sum = await _ports.Notifications.GetSummaryAsync(ct).ConfigureAwait(false);
            return (FuFuJiiiJson.Canonical(sum.ToModelFacts()), null);
        }
        if (toolName.StartsWith("sandbox.", StringComparison.Ordinal))
        {
            var st = await _ports.Sandbox.GetStatusAsync(ct).ConfigureAwait(false);
            return (FuFuJiiiJson.Canonical(new { st.State, st.RuntimeVersion }), null);
        }
        return ("static", null);
    }

    private static IReadOnlyList<SupervisionRule> ExtractRules(IReadOnlyDictionary<string, object?> args)
    {
        var rawList = (IEnumerable<object?>)args["rules"]!;
        return rawList.Cast<IReadOnlyDictionary<string, object?>>().Select(static m => new SupervisionRule(
            (string)m["id"]!,
            (string)m["title"]!,
            (string)m["kind"]!,
            (string)(m["packageName"] ?? ""),
            Convert.ToInt64(m["startsAtMs"]!),
            Convert.ToInt64(m["endsAtMs"]!),
            (bool)m["enabled"]!,
            Convert.ToInt32(m["cooldownMinutes"]!))).ToList();
    }

    private static string DescribeProposal(AgentToolCall call) => call.ToolName switch
    {
        "sandbox.install" => "下载并校验本机 Debian ARM64 运行时。下载量约 136 MiB，安装还需要额外可用空间。",
        "sandbox.execute" => $"在沙盒执行命令：{string.Join(' ', ((IEnumerable<object?>)call.Arguments["argv"]!).Cast<string>())}",
        "supervision.commit_draft" => $"保存 {((IEnumerable<object?>)call.Arguments["rules"]!).Count()} 条监督规则到本机",
        "supervision.apply_feedback" => $"对规则 {call.Arguments["ruleId"]} 执行 {call.Arguments["action"]}",
        "supervision.set_enabled" => (bool)call.Arguments["enabled"]! ? "开启本机监督服务" : "关闭本机监督服务",
        "notification.mark_reviewed" => $"将通知回复 {call.Arguments["id"]} 标记为已审阅",
        "momentum.create_commitment" => $"创建 Momentum 承诺「{call.Arguments["title"]}」",
        "momentum.raise_verdict" => $"对承诺 {call.Arguments["commitmentId"]} 发起待判决项",
        "momentum.decide_verdict" => $"裁决待判决项 {call.Arguments["pendingVerdictId"]} 为 {call.Arguments["outcome"]}",
        "momentum.archive_commitment" => $"归档承诺 {call.Arguments["commitmentId"]}",
        "permission.open" => $"打开系统权限设置：{call.Arguments["capability"]}",
        _ => $"执行工具 {call.ToolName}",
    };

    private static AgentToolResult Ok(
        AgentToolCall call,
        string summary,
        IReadOnlyDictionary<string, object?> facts,
        IReadOnlyDictionary<string, object?>? localOnly = null) =>
        new(call.ToolCallId, call.ToolName, true, "ok", summary, facts, null, localOnly);

    private static AgentToolResult Fail(AgentToolCall call, string code, string summary) =>
        new(call.ToolCallId, call.ToolName, false, "error", summary, new Dictionary<string, object?>(), code);

    private static AgentToolResult MapException(string callId, string toolName, Exception ex)
    {
        var code = ex switch
        {
            SupervisionException se => se.Code,
            NotificationReplyException ne => ne.Code,
            MomentumException me => me.Code,
            SandboxException sbe => sbe.Code,
            AgentProtocolException ape => ape.Code,
            _ => "execution_error",
        };
        return new AgentToolResult(callId, toolName, false, "error", ex.Message, new Dictionary<string, object?>(), code);
    }
}
