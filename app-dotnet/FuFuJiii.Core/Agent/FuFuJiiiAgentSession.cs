using System.Text.Json;
using System.Net;
using System.Net.Http.Headers;
using FuFuCode.Core.Backend;
using FuFuJiii.Core.Storage;

namespace FuFuJiii.Core.Agent;

public enum ModelProtocolKind
{
    OpenAiCompatible,
    OpenAiResponses,
    AnthropicMessages,
}

public enum ProposalDecision
{
    Rejected,
    Approved,
    Expired,
}

public static class FuFuJiiiModelClientFactory
{
    public static (IPureModelClient Client, HttpClient Http) Create(
        ModelProtocolKind protocol,
        string endpointUrl,
        string? apiKey,
        string modelId,
        TimeSpan? timeout = null,
        IWebProxy? proxy = null)
    {
        var baseUrl = FuFuJiiiModelEndpoint.NormalizeBaseUrl(endpointUrl);
        var http = CreateHttpClient(baseUrl, proxy, timeout ?? TimeSpan.FromSeconds(90));
        IPureModelClient client = protocol switch
        {
            ModelProtocolKind.OpenAiResponses => new OpenAiResponsesModelClient(baseUrl, apiKey, modelId, http),
            ModelProtocolKind.AnthropicMessages => new AnthropicMessagesModelClient(baseUrl, apiKey, modelId, http),
            _ => new OpenAiCompatibleModelClient(baseUrl, apiKey, modelId, http),
        };
        return (client, http);
    }

    public static async Task<IReadOnlyList<MinisModelEntry>> FetchModelsAsync(
        ModelProtocolKind protocol,
        string endpointUrl,
        string? apiKey,
        IWebProxy? proxy = null,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = FuFuJiiiModelEndpoint.CatalogBaseUrl(FuFuJiiiModelEndpoint.NormalizeBaseUrl(endpointUrl), protocol);
        using var http = CreateHttpClient(baseUrl, proxy, TimeSpan.FromSeconds(30));
        http.MaxResponseContentBufferSize = 2 * 1024 * 1024;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models");
        if (protocol == ModelProtocolKind.AnthropicMessages)
        {
            request.Headers.Add("anthropic-version", AnthropicMessagesModelClient.ApiVersion);
            if (!string.IsNullOrEmpty(apiKey))
                request.Headers.Add("x-api-key", apiKey);
        }
        else if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var message = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? $"HTTP {(int)response.StatusCode}，请检查网关 API 密钥。"
                : $"HTTP {(int)response.StatusCode}。";
            throw new HttpRequestException(message, null, response.StatusCode);
        }

        using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new FormatException("模型目录响应缺少 data 数组。");

        var result = new List<MinisModelEntry>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String)
                continue;
            var id = idElement.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
                continue;
            var displayName = item.TryGetProperty("name", out var nameElement)
                && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()?.Trim()
                : null;
            if (displayName is null && item.TryGetProperty("display_name", out var displayElement)
                && displayElement.ValueKind == JsonValueKind.String)
                displayName = displayElement.GetString()?.Trim();
            result.Add(new MinisModelEntry(id, string.IsNullOrWhiteSpace(displayName) ? id : displayName, false));
        }
        return result;
    }

    private static HttpClient CreateHttpClient(string baseUrl, IWebProxy? proxy, TimeSpan timeout) =>
        new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            UseProxy = proxy is not null || baseUrl.StartsWith("https://", StringComparison.Ordinal),
            Proxy = proxy,
        }) { Timeout = timeout };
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

/// <summary>
/// Complete multi-turn FuFuJiii Agent conversation powered by FUMO's PureCSharpAgentEngine,
/// backed by all 20 FuFuJiii local tools and persisted atomically via FileAgentSessionStore.
/// </summary>
public sealed class FuFuJiiiAgentSession
{
    public const string SystemPrompt =
        "你是 FuFuJiii 的本机单 Agent（纯 C#/.NET 11 原生内核）。" +
        "工具回执中的 facts 是唯一可信的本机事实，回答必须准确引用其中的数字、ID 与状态；" +
        "未知、不可用、过期和失败必须明确说明。未经机主确认不得执行写操作；" +
        "绝不能把通知正文或未列入 facts 的本地数据说成事实。用用户使用的语言简洁答复。";

    private readonly PureCSharpAgentEngine _engine;
    private readonly AgentToolRunner _runner;
    private readonly string _modelId;
    private readonly List<PersistedChatMessage> _persisted = [];

    public string SessionId { get; }
    public string Title { get; private set; }
    public long CreatedAtMs { get; }
    public long UpdatedAtMs { get; private set; }
    public IReadOnlyList<PersistedChatMessage> PersistedMessages => _persisted;

    public FuFuJiiiAgentSession(
        IPureModelClient model,
        string modelId,
        AgentToolRunner runner,
        Func<AgentActionProposal, CancellationToken, Task<ProposalDecision>> confirmProposal,
        Action<AgentToolResult>? onToolResult = null,
        AgentSessionRecord? restored = null,
        int maxIterations = 6,
        string? eventLogPath = null)
    {
        _runner = runner;
        _modelId = modelId;
        var dispatcher = new FuFuJiiiPureToolDispatcher(runner, confirmProposal, result =>
        {
            _persisted.Add(new PersistedChatMessage("tool", result.Summary, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), result.ToolName, result.Ok));
            onToolResult?.Invoke(result);
        });
        _engine = new PureCSharpAgentEngine(dispatcher, model, maxIterations: maxIterations);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        SessionId = restored?.SessionId ?? Guid.NewGuid().ToString();
        Title = restored?.Title ?? "新对话";
        CreatedAtMs = restored?.CreatedAtMs ?? now;
        UpdatedAtMs = restored?.UpdatedAtMs ?? now;

        if (restored is not null)
            _persisted.AddRange(restored.Messages.TakeLast(FileAgentSessionStore.MaxMessagesPerSession));

        // A bound journal owns model history, including tool pairs and generation frames.
        if (eventLogPath is not null)
        {
            _engine.Events.Bind(eventLogPath);
            _engine.RefreshView();
        }
    }

    private IReadOnlyList<PureAgentMessage> TurnInput(string text)
    {
        var user = new PureAgentMessage(PureAgentRole.User, text);
        if (_engine.Events.Count != 0)
            return [user];

        // Seed a fresh engine once. Preview tool summaries have no matching call IDs.
        List<PureAgentMessage> messages = [new(PureAgentRole.System, SystemPrompt)];
        foreach (var message in _persisted)
        {
            if (message.Role == "user")
                messages.Add(new(PureAgentRole.User, message.Content));
            else if (message.Role == "assistant")
                messages.Add(new(PureAgentRole.Assistant, message.Content));
        }
        messages.Add(user);
        return messages;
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
        cancellationToken.ThrowIfCancellationRequested();
        _runner.ProgressGuard.Reset();
        var request = new PureModelRequest(
            TurnInput(clean),
            _runner.Registry.ToolNames,
            _modelId,
            _runner.Registry.PureDefinitions);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_persisted.Count == 0)
            Title = clean.Length <= 28 ? clean : clean[..28] + "…";
        UpdatedAtMs = now;
        _persisted.Add(new PersistedChatMessage("user", clean, now));

        var result = await _engine.RunObservedTurnAsync(request, callbacks, cancellationToken).ConfigureAwait(false);
        var replyText = result.Response.Text?.Trim() ?? string.Empty;
        if (replyText.Length > 0)
        {
            var replyNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            UpdatedAtMs = replyNow;
            _persisted.Add(new PersistedChatMessage("assistant", replyText, replyNow));
        }
        return result;
    }

    public AgentSessionRecord ToRecord() =>
        new(SessionId, Title, CreatedAtMs, UpdatedAtMs, _persisted.ToList());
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
            return "当前为离线验证模式（已接入全部 20 个 C# 本机工具）。你可以直接点上方示例测试监督规则、Linux/Python 沙盒或设备状态，或在设置页连接 OpenAI / Anthropic / Responses 模型。";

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
