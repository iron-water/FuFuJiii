using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuJiii.Core.Storage;

namespace FuFuJiii.Core.Agent;

public enum ProposalDecision
{
    Rejected,
    Approved,
    Expired,
}

/// <summary>
/// Bridges FUMO's PureCSharpAgentEngine tool dispatch to FuFuJiii's strict 20-tool AgentToolRunner
/// with user confirmation callbacks for Write / Permission tools.
/// </summary>
public sealed class FuFuJiiiPureToolDispatcher(
    AgentToolRunner runner,
    Func<AgentActionProposal, CancellationToken, Task<ProposalDecision>> confirmProposal,
    Action<AgentToolResult>? onResult = null,
    ProjectCodingSession? coding = null) : IPureToolDispatcher
{
    public async Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        if (coding is not null)
        {
            if (ProjectCodingSession.Handles(call.Name))
                return await coding.DispatchAsync(call, cancellationToken).ConfigureAwait(false);
            // Resume of an older tool batch cannot bypass this selection's permission mode.
            if (call.Name == "sandbox.execute") return new(call.Id, false, "请改用项目工具 run_command。");
            if (call.Name == "sandbox.install" && coding.Mode == SandboxMode.Plan)
                return new(call.Id, false, "规划模式禁止安装运行时。");
        }
        AgentToolCall parsed;
        try
        {
            parsed = runner.Registry.ParseAndValidate(call.Id, call.Name, call.ArgumentsJson);
        }
        catch (AgentProtocolException ex)
        {
            var fail = new AgentToolResult(call.Id, call.Name, false, "error", ex.Message, new Dictionary<string, object?>(), ex.Code);
            onResult?.Invoke(fail);
            return new PureToolResult(call.Id, false, fail.ToModelJson());
        }

        var outcome = await runner.StepAsync(parsed, cancellationToken).ConfigureAwait(false);
        if (outcome.Result is not null)
        {
            onResult?.Invoke(outcome.Result);
            return new PureToolResult(call.Id, outcome.Result.Ok, outcome.Result.ToModelJson());
        }

        var proposal = outcome.PendingProposal!;
        ProposalDecision decision;
        try
        {
            decision = await confirmProposal(proposal, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var cancelled = runner.Cancel(proposal.ProposalId, "对话已中止，操作取消。");
            onResult?.Invoke(cancelled);
            throw;
        }

        AgentToolResult finalResult = decision switch
        {
            ProposalDecision.Approved => await runner.ConfirmAsync(proposal.ProposalId, proposal.ConfirmationToken, cancellationToken).ConfigureAwait(false),
            ProposalDecision.Expired => runner.Cancel(proposal.ProposalId, "确认已过期，未执行。"),
            _ => runner.Cancel(proposal.ProposalId, "机主拒绝执行该操作。"),
        };
        onResult?.Invoke(finalResult);
        return new PureToolResult(call.Id, finalResult.Ok, finalResult.ToModelJson());
    }
}

/// <summary>One FUMO engine and its append-only event log, shared across turns and model changes.</summary>
public sealed class FuFuJiiiAgentSession
{
    public const string SystemPrompt =
        "你是 FuFuJiii 的本机单 Agent（纯 C#/.NET 11 原生内核）。" +
        "工具回执中的 facts 是唯一可信的本机事实，回答必须准确引用其中的数字、ID 与状态；" +
        "未知、不可用、过期和失败必须明确说明。未经机主确认不得执行写操作；" +
        "绝不能把通知正文或未列入 facts 的本地数据说成事实。用用户使用的语言简洁答复。";

    internal const string ProjectPrompt =
        "你是本机助手。以实际工具回执为准，未知或失败必须说明，禁止披露通知正文、密钥或隐私数据。" +
        "项目文件只使用 /workspace 或相对路径。run_command 只能在已安装的 Debian 环境中使用 sh 或 bash，最多 300 秒。" +
        "项目操作遵守当前沙箱授权，手机系统变更始终由机主逐次确认。用用户使用的语言简洁答复。";

    private readonly PureCSharpAgentEngine _engine;
    private readonly AgentToolRunner _runner;
    private readonly IReadOnlyList<PureToolDefinition> _definitions;
    private readonly string[] _names;
    private readonly string _prompt;
    // Keep request construction and model replacement in the same critical section as the turn.
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private string _modelId;
    private bool _hasMessages;

    public string SessionId { get; }
    public string? RecoveryNotice => _engine.Events.RecoveryNotice;
    public event Action<AgentToolResult>? OnToolResult;

    // A generation may replace the model's context after compaction. The UI still shows the original messages.
    public IReadOnlyList<PureAgentMessage> Messages => ContextRenderer.Transcript(_engine.Events.Read());
    public string Title => FileAgentSessionStore.TitleFrom(_engine.Events.Read().FirstOrDefault(e =>
        e.Kind == "message" && e.Message is { Role: PureAgentRole.User, Origin: null })?.Message?.Content);

    public FuFuJiiiAgentSession(
        IPureModelClient model,
        string modelId,
        AgentToolRunner runner,
        Func<AgentActionProposal, CancellationToken, Task<ProposalDecision>> confirmProposal,
        Action<AgentToolResult>? onToolResult = null,
        string? sessionId = null,
        int maxIterations = 6,
        string? eventLogPath = null,
        Func<string?, CancellationToken, Task<long?>>? contextLengthResolver = null,
        ProjectCodingSession? coding = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        SessionId = FileAgentSessionStore.ValidateSessionId(
            sessionId ?? Path.GetFileNameWithoutExtension(eventLogPath) ?? Guid.NewGuid().ToString("N"));
        _runner = runner;
        _modelId = modelId;
        OnToolResult = onToolResult;
        _definitions = coding is null ? runner.Registry.PureDefinitions : runner.Registry.PureDefinitions
            .Where(d => d.Name != "sandbox.execute").Concat(ProjectCodingSession.Definitions).ToArray();
        _names = _definitions.Select(d => d.Name).ToArray();
        _prompt = coding is null ? SystemPrompt : ProjectPrompt;
        var dispatcher = new FuFuJiiiPureToolDispatcher(runner, confirmProposal, result => OnToolResult?.Invoke(result), coding);
        _engine = new PureCSharpAgentEngine(dispatcher, model, maxIterations: maxIterations)
        {
            ContextLengthResolver = contextLengthResolver,
            Workspace = coding?.HasHistory == true ? coding : null,
        };
        coding?.BindLog(_engine.Events);

        if (eventLogPath is not null)
        {
            if (Path.GetFileName(eventLogPath) != SessionId + ".jsonl")
                throw new ArgumentException("日志文件名与会话 ID 不匹配。", nameof(eventLogPath));
            _engine.Events.Bind(FileAgentSessionStore.CheckLogPath(Path.GetFullPath(eventLogPath)));
            _engine.RefreshView();
            FileAgentSessionStore.CheckAttachments(Messages);
        }
    }

    public Task UpdateModelClientAsync(IPureModelClient model, string modelId, CancellationToken ct = default) =>
        UpdateModelClientAsync(model, modelId, contextLengthResolver: null, ct);

    public async Task UpdateModelClientAsync(IPureModelClient model, string modelId,
        Func<string?, CancellationToken, Task<long?>>? contextLengthResolver, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        await _turnGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _engine.UpdateModelClientAsync(model, ct).ConfigureAwait(false);
            _modelId = modelId;
            _engine.ContextLengthResolver = contextLengthResolver;
        }
        finally { _turnGate.Release(); }
    }

    public async Task<PureAgentTurnResult> SendAsync(
        string text,
        NativeAgentCallbacks callbacks,
        CancellationToken cancellationToken = default)
    {
        var clean = text.Trim();
        if (clean.Length is 0 or > 8000)
            throw new AgentProtocolException("invalid_input", "输入为空或超出 8000 字符限制。");

        ArgumentNullException.ThrowIfNull(callbacks);
        await _turnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _runner.ProgressGuard.Reset();
            // A crash can leave only a frame or turn-started marker before the first system message.
            var user = new PureAgentMessage(PureAgentRole.User, clean);
            // Once seeded, avoid copying the full context via GetState on every send.
            if (!_hasMessages) _hasMessages = _engine.GetState().MessageCount > 0;
            IReadOnlyList<PureAgentMessage> input = _hasMessages
                ? [user]
                : [new(PureAgentRole.System, _prompt), user];
            var request = new PureModelRequest(input, _names, _modelId, _definitions);
            // The kernel closes an interrupted tool batch from journal receipts before appending this input.
            return await _engine.RunObservedTurnAsync(request, callbacks, cancellationToken).ConfigureAwait(false);
        }
        finally { _turnGate.Release(); }
    }
}

/// <summary>
/// Offline verification model capable of exercising real read/write FuFuJiii tools end-to-end
/// without needing external API keys (Supervision, Sandbox, Momentum, Device/Shizuku, Usage, Notifications).
/// </summary>
public sealed class FuFuJiiiOfflineDemoModel : IPureModelClient, IStreamingModelClient
{
    public const string DemoSupervisionPrompt = "帮我把「明早读书」设为监督规则";
    public const string DemoProjectPrompt = "在当前项目中新建一个示例文本文件并回读";
    public const string DemoSandboxPrompt = "检查本机沙盒状态并用 Python 算 6*7";
    public const string DemoDevicePrompt = "查看设备状态、今日屏幕使用与 Momentum 承诺";

    public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default) =>
        GenerateStreamingAsync(request, null, cancellationToken);

    public async Task<PureModelResponse> GenerateStreamingAsync(
        PureModelRequest request,
        ModelStreamCallbacks? callbacks = null,
        CancellationToken cancellationToken = default)
    {
        var last = request.Messages[^1];
        if (last.Role == PureAgentRole.User)
        {
            var text = last.Content;
            if (text.Contains("读书", StringComparison.Ordinal) || text.Contains("监督规则", StringComparison.Ordinal))
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var args = JsonSerializer.Serialize(new
                {
                    rules = new[]
                    {
                        new
                        {
                            id = "morning-reading",
                            title = "明早读书",
                            kind = "task",
                            packageName = "",
                            startsAtMs = now,
                            endsAtMs = now + 24L * 3600 * 1000,
                            enabled = true,
                            cooldownMinutes = 15,
                        },
                    },
                }, FuFuJiiiJson.Compact);
                return PureModelResponse.FromToolCalls([new(Guid.NewGuid().ToString("N"), "supervision.commit_draft", args)]);
            }

            if (text == DemoProjectPrompt && request.ToolNames.Contains("write_file"))
            {
                var path = "demo-" + Guid.NewGuid().ToString("N")[..12] + ".txt";
                return PureModelResponse.FromToolCalls([new(Guid.NewGuid().ToString("N"), "write_file",
                    JsonSerializer.Serialize(new { path, content = "Hello from the workspace!" }))]);
            }

            if (text.Contains("沙盒", StringComparison.Ordinal) || text.Contains("Python", StringComparison.OrdinalIgnoreCase))
            {
                return PureModelResponse.FromToolCalls([new(Guid.NewGuid().ToString("N"), "sandbox.status", "{}")]);
            }

            if (text.Contains("设备", StringComparison.Ordinal) || text.Contains("状态", StringComparison.Ordinal) || text.Contains("Momentum", StringComparison.OrdinalIgnoreCase))
            {
                return PureModelResponse.FromToolCalls(
                [
                    new(Guid.NewGuid().ToString("N"), "device.status", "{}"),
                    new(Guid.NewGuid().ToString("N"), "usage.today", "{}"),
                    new(Guid.NewGuid().ToString("N"), "momentum.snapshot", "{}"),
                    new(Guid.NewGuid().ToString("N"), "shizuku.status", "{}"),
                ]);
            }
        }
        else if (last.Role == PureAgentRole.Tool)
        {
            if (request.Messages.LastOrDefault(m => m.Role == PureAgentRole.User)?.Content == DemoProjectPrompt &&
                request.Messages.LastOrDefault(m => m.Role == PureAgentRole.Assistant)?.ToolCalls is [var previous] &&
                previous.Id == last.ToolCallId && previous.Name is "write_file" or "read_file")
            {
                if (last.ToolIsError == true) return PureModelResponse.FromText("项目操作未完成，请查看工具回执。");
                using var args = JsonDocument.Parse(previous.ArgumentsJson);
                var path = args.RootElement.GetProperty("path").GetString();
                if (previous.Name == "write_file")
                    return PureModelResponse.FromToolCalls([new(Guid.NewGuid().ToString("N"), "read_file", JsonSerializer.Serialize(new { path }))]);
                return PureModelResponse.FromText(last.Content.Contains("Hello from the workspace!", StringComparison.Ordinal)
                    ? $"已写入并回读 {path}，文件内容一致。" : "回读内容与示例不符，请查看工具回执。");
            }
            if (last.Content.Contains("\"sandbox.status\"", StringComparison.Ordinal))
            {
                if (last.Content.Contains("\"state\":\"ready\"", StringComparison.Ordinal))
                {
                    if (request.ToolNames.Contains("run_command")) return DemoCodingCommand();
                    var execArgs = JsonSerializer.Serialize(new
                    {
                        argv = new[] { "/usr/bin/python3", "-c", "print(6*7)" },
                        cwd = ".",
                        timeoutMs = 15000,
                    }, FuFuJiiiJson.Compact);
                    return PureModelResponse.FromToolCalls([new(Guid.NewGuid().ToString("N"), "sandbox.execute", execArgs)]);
                }
                if (last.Content.Contains("\"supported\":true", StringComparison.Ordinal))
                {
                    return PureModelResponse.FromToolCalls([new(Guid.NewGuid().ToString("N"), "sandbox.install", "{}")]);
                }
            }
            if (last.Content.Contains("\"sandbox.install\"", StringComparison.Ordinal) &&
                last.Content.Contains("\"ok\":true", StringComparison.Ordinal))
            {
                if (request.ToolNames.Contains("run_command")) return DemoCodingCommand();
                var execArgs = JsonSerializer.Serialize(new
                {
                    argv = new[] { "/usr/bin/python3", "-c", "print(6*7)" },
                    cwd = ".",
                    timeoutMs = 15000,
                }, FuFuJiiiJson.Compact);
                return PureModelResponse.FromToolCalls([new(Guid.NewGuid().ToString("N"), "sandbox.execute", execArgs)]);
            }
        }

        var reply = BuildSummaryReply(request.Messages);
        foreach (var chunk in SplitChunks(reply, 24))
        {
            await Task.Delay(35, cancellationToken).ConfigureAwait(false);
            callbacks?.OnTextDelta?.Invoke(chunk);
        }
        callbacks?.OnCompleted?.Invoke();
        return PureModelResponse.FromText(reply);
    }

    private static string BuildSummaryReply(IReadOnlyList<PureAgentMessage> messages)
    {
        var toolMessages = messages.Reverse().TakeWhile(static m => m.Role == PureAgentRole.Tool).Reverse().ToList();
        if (toolMessages.Count == 0)
            return "当前为离线验证模式。可用首页示例测试项目文件、监督规则、Linux 沙盒和设备状态，也可在设置页连接模型。";

        var lines = new List<string> { "已完成本机工具回执汇总：" };
        foreach (var msg in toolMessages)
        {
            try
            {
                using var doc = JsonDocument.Parse(msg.Content);
                var root = doc.RootElement;
                var tool = root.GetProperty("toolName").GetString();
                var summary = root.GetProperty("summary").GetString();
                lines.Add($"• {tool}：{summary}");
                if (tool == "sandbox.execute" && root.TryGetProperty("facts", out var facts) &&
                    facts.TryGetProperty("output", out var outEl) && outEl.ValueKind == JsonValueKind.String)
                {
                    var outText = outEl.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(outText))
                        lines.Add($"  输出：{outText}");
                }
            }
            catch
            {
                lines.Add($"• {msg.Content}");
            }
        }
        return string.Join('\n', lines);
    }

    private static PureModelResponse DemoCodingCommand() => PureModelResponse.FromToolCalls([
        new(Guid.NewGuid().ToString("N"), "run_command", """{"command":"python3 -c 'print(6*7)'","timeout_seconds":15}""")]);

    private static IEnumerable<string> SplitChunks(string text, int size)
    {
        for (var i = 0; i < text.Length; i += size)
            yield return text.Substring(i, Math.Min(size, text.Length - i));
    }
}
