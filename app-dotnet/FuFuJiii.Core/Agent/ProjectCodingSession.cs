using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuJiii.Core.Sandbox;
using FuFuJiii.Core.Storage;

namespace FuFuJiii.Core.Agent;

public enum SandboxMode { Plan, Manual, Auto, Full }

/// <summary>One host gate shared by every selection of a project, including manual commands and history.</summary>
public sealed class ProjectWorkspace
{
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal ProjectHistory? History { get; }
    public string ProjectId { get; }
    public string Root { get; }
    public Func<string, bool>? AllowRegularFile { get; init; }

    public ProjectWorkspace(string projectId, string root, ProjectHistory? history = null)
    {
        if (!FuFuJiiiText.IsCanonicalUuid(projectId)) throw new ArgumentException("项目 ID 无效。", nameof(projectId));
        ProjectId = projectId;
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        History = history;
    }
}

/// <summary>Permission to edit this project never authorizes Android settings or other phone actions.</summary>
public sealed class ProjectCodingSession : IPureToolDispatcher, IWorkspaceTimeline
{
    private readonly ProjectWorkspace _project;
    private readonly IAgentSandboxPort _sandbox;
    private readonly CodingToolDispatcher _tools;
    private readonly Func<AgentActionProposal, CancellationToken, Task<ProposalDecision>> _confirm;
    private readonly TimeProvider _clock;
    private sealed record Policy(SandboxMode Mode);
    private volatile Policy _policy = new(SandboxMode.Manual);
    private KernelEventLog? _log;
    public SandboxMode Mode
    {
        get => _policy.Mode;
        set => _policy = Enum.IsDefined(value) ? new(value) : throw new ArgumentOutOfRangeException(nameof(value));
    }
    public string ProjectId => _project.ProjectId;
    public bool HasHistory => _project.History is not null;
    private ProjectHistory History => _project.History ?? throw new NotSupportedException("此安装包没有可用的原生 Git 检查点组件。");
    public static IReadOnlyList<PureToolDefinition> Definitions { get; } = CodingToolDispatcher.GetBuiltinToolDefinitions();
    public static bool Handles(string name) => Definitions.Any(d => d.Name == name);

    public ProjectCodingSession(ProjectWorkspace project, IAgentSandboxPort sandbox,
        Func<AgentActionProposal, CancellationToken, Task<ProposalDecision>> confirm, TimeProvider? clock = null)
    {
        _project = project;
        _sandbox = sandbox;
        if (sandbox is ManagerSandboxPort bound && (bound.ProjectId != project.ProjectId || bound.WorkspaceRoot != project.Root))
            throw new ArgumentException("会话与工作区不匹配。", nameof(sandbox));
        _confirm = confirm;
        _clock = clock ?? TimeProvider.System;
        _tools = new CodingToolDispatcher(project.Root, RunCommandAsync) { AllowRegularFile = project.AllowRegularFile };
    }

    internal void BindLog(KernelEventLog log)
    {
        if (Interlocked.CompareExchange(ref _log, log, null) is not null)
            throw new InvalidOperationException("该工作区会话已有日志。");
    }

    private void ValidateRoot()
    {
        if (!Directory.Exists(_project.Root) || (File.GetAttributes(_project.Root) & FileAttributes.ReparsePoint) != 0 ||
            (_sandbox is ManagerSandboxPort bound && bound.WorkspaceRoot != _project.Root))
            throw new SandboxException("invalid_workspace");
    }

    public async Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        ct.ThrowIfCancellationRequested();
        if (!Handles(call.Name)) return new(call.Id, false, "未注册的项目工具。");
        if (call.ArgumentsJson.Length > 512 * 1024) return new(call.Id, false, "工具参数过长。");
        var policy = _policy;
        var mutating = call.Name is "write_file" or "edit_file" or "run_command";
        if (mutating && policy.Mode == SandboxMode.Plan) return new(call.Id, false, "规划模式仅允许读取项目。");
        await _project.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ValidateRoot();
            if (mutating && (policy.Mode == SandboxMode.Manual || (policy.Mode == SandboxMode.Auto && call.Name == "run_command")))
            {
                var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
                using var parsed = JsonDocument.Parse(call.ArgumentsJson);
                if (parsed.RootElement.ValueKind != JsonValueKind.Object) return new(call.Id, false, "调用参数必须为对象。");
                var args = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var prop in parsed.RootElement.EnumerateObject())
                    if (!args.TryAdd(prop.Name, prop.Value.Clone())) return new(call.Id, false, "工具参数含重复字段。");
                var summary = call.Name == "run_command"
                    ? "在本机项目中运行命令。沙箱与应用共享 UID 和网络，输出会发送给模型。"
                    : "允许模型修改本机项目文件。请核对路径和内容。";
                var proposal = new AgentActionProposal(Guid.NewGuid().ToString(), Guid.NewGuid().ToString("N"), call.Id,
                    call.Name, AgentToolRisk.Write, summary, args, ProjectId, now, now + AgentToolRunner.ProposalTtlMs)
                    { ReviewDetails = call.ArgumentsJson };
                var decision = await _confirm(proposal, ct).ConfigureAwait(false);
                if (decision == ProposalDecision.Expired || _clock.GetUtcNow().ToUnixTimeMilliseconds() >= proposal.ExpiresAtMs)
                    return new(call.Id, false, "项目操作确认已过期。");
                if (decision != ProposalDecision.Approved) return new(call.Id, false, "机主拒绝了本次项目操作。");
            }
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(policy, _policy)) return new(call.Id, false, "沙箱权限已改变，请重新确认。");
            ValidateRoot();
            return await _tools.DispatchAsync(call, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (SandboxException ex) { return new(call.Id, false, $"项目操作未完成（{ex.Code}）。"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException or NotSupportedException)
        { return new(call.Id, false, $"项目操作失败（{ex.GetType().Name}）。"); }
        finally { _project.Gate.Release(); }
    }

    private async Task<PureToolResult> RunCommandAsync(CodingCommand request, CancellationToken ct)
    {
        var shell = request.Shell switch
        {
            null or "" or "sh" or "/bin/sh" => "/bin/sh",
            "bash" or "/bin/bash" => "/bin/bash",
            _ => null
        };
        if (shell is null) return new(request.Id, false, "手机运行时只支持 sh 或 bash。");
        var cwd = request.Cwd == "/workspace" ? "." : request.Cwd.StartsWith("/workspace/", StringComparison.Ordinal)
            ? ExecutionRequest.NormalizeCwd(request.Cwd[11..]) : throw new SandboxException("invalid_cwd");
        if (request.TimeoutSeconds is < 1 or > 300) return new(request.Id, false, "命令超时应为 1 至 300 秒。");
        var entry = await _sandbox.ExecuteAsync(Guid.NewGuid().ToString(), [shell, "-c", request.Command], cwd,
            request.TimeoutSeconds * 1000L, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var output = FuFuJiiiText.Utf8Prefix(entry.Output.Text, AgentToolRunner.MaxSandboxModelOutputBytes);
        var truncated = entry.Output.Truncated || output.Length != entry.Output.Text.Length;
        var header = $"state={entry.State}, exit={entry.ExitCode?.ToString() ?? "unknown"}, truncated={truncated}, cleanup={entry.Cleanup}";
        if (entry.Error is not null) header += $", error={entry.Error}";
        return new(request.Id, entry.State == "exited" && entry.ExitCode == 0 && entry.Error is null, header + "\n" + output)
            { ExitCode = entry.ExitCode, Cancelled = entry.State == "cancelled" };
    }

    private async Task<T> ExclusiveAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        if (!await _project.Gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException("当前项目正忙。");
        try { ValidateRoot(); return await action().ConfigureAwait(false); }
        finally { _project.Gate.Release(); }
    }

    public Task<LedgerEntry> RunManualAsync(string command, CancellationToken ct) => ExclusiveAsync(async () =>
    {
        if (Mode == SandboxMode.Plan) throw new InvalidOperationException("规划模式禁止运行命令。");
        if (HasHistory) await History.CheckpointAsync(ct).ConfigureAwait(false);
        var entry = await _sandbox.ExecuteAsync(Guid.NewGuid().ToString(), ["/bin/sh", "-c", command], ".", 20_000, ct).ConfigureAwait(false);
        if (HasHistory) await History.CheckpointAsync(ct).ConfigureAwait(false);
        return entry;
    }, ct);

    public Task<string> CheckpointAsync(CancellationToken ct) => ExclusiveAsync(() => History.CheckpointAsync(ct), ct);
    public Task<IReadOnlyList<string>> ListCheckpointsAsync(CancellationToken ct) => ExclusiveAsync(() => History.ListCheckpointsAsync(ct), ct);
    public Task<string> DiffAsync(string from, string to, CancellationToken ct) => ExclusiveAsync(() => History.DiffAsync(from, to, ct), ct);
    public Task RestoreAsync(string id, CancellationToken ct) => ExclusiveAsync(async () =>
    {
        if (Mode == SandboxMode.Plan) throw new InvalidOperationException("规划模式禁止还原文件。");
        await History.RestoreAsync(id, ct).ConfigureAwait(false);
        _log?.Append(new("restore", Detail: "已还原项目文件，对话记录保留。") { Checkpoint = id });
        return true;
    }, ct);

    Task IWorkspaceTimeline.EnsureBaseline(CancellationToken ct) => RecordCheckpointAsync("baseline", ct);
    Task IWorkspaceTimeline.EndRound(CancellationToken ct) => RecordCheckpointAsync("round-checkpoint", ct);
    private async Task RecordCheckpointAsync(string kind, CancellationToken ct)
    {
        if (!HasHistory || _log is null) return;
        string id;
        try { id = await CheckpointAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            _log.Append(new("checkpoint-skipped", Detail: $"本次检查点未保存（{ex.GetType().Name}）。"));
            return;
        }
        if (_log.CurrentCheckpoint != id) _log.Append(new(kind) { Checkpoint = id });
    }
}
