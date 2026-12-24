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
    Action<AgentToolResult>? onResult = null) : IPureToolDispatcher
{
    public async Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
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

    private readonly PureCSharpAgentEngine _engine;
    private readonly AgentToolRunner _runner;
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
        Func<string?, CancellationToken, Task<long?>>? contextLengthResolver = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        SessionId = FileAgentSessionStore.ValidateSessionId(
            sessionId ?? Path.GetFileNameWithoutExtension(eventLogPath) ?? Guid.NewGuid().ToString("N"));
        _runner = runner;
        _modelId = modelId;
        OnToolResult = onToolResult;
        var dispatcher = new FuFuJiiiPureToolDispatcher(runner, confirmProposal, result => OnToolResult?.Invoke(result));
        _engine = new PureCSharpAgentEngine(dispatcher, model, maxIterations: maxIterations)
        {
            ContextLengthResolver = contextLengthResolver,
        };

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
                : [new(PureAgentRole.System, SystemPrompt), user];
            var request = new PureModelRequest(input, _runner.Registry.ToolNames, _modelId, _runner.Registry.PureDefinitions);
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
            if (last.Content.Contains("\"sandbox.status\"", StringComparison.Ordinal))
            {
                if (last.Content.Contains("\"state\":\"ready\"", StringComparison.Ordinal))
                {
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
            return "当前为离线验证模式（已接入全部 20 个 C# 本机工具）。你可以直接点上方示例测试监督规则、Linux/Python 沙盒或设备状态，或在设置页连接 OpenAI、Anthropic 或 Gemini 模型。";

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

    private static IEnumerable<string> SplitChunks(string text, int size)
    {
        for (var i = 0; i < text.Length; i += size)
            yield return text.Substring(i, Math.Min(size, text.Length - i));
    }
}
