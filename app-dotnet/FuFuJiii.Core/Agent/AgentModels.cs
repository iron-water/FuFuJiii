using System.Text.Json;
using FuFuJiii.Core.Storage;

namespace FuFuJiii.Core.Agent;

public enum AgentToolRisk
{
    Read,
    Draft,
    Write,
    Permission,
}

public sealed class AgentProtocolException : Exception
{
    public string Code { get; }
    public AgentProtocolException(string code, string message) : base(message) => Code = code;
}

public sealed record AgentToolCall(
    string ToolCallId,
    string ToolName,
    IReadOnlyDictionary<string, object?> Arguments);

public sealed record AgentActionProposal(
    string ProposalId,
    string ConfirmationToken,
    string ToolCallId,
    string ToolName,
    AgentToolRisk Risk,
    string Summary,
    IReadOnlyDictionary<string, object?> Arguments,
    string BaselineFingerprint,
    long CreatedAtMs,
    long ExpiresAtMs)
{
    // Only the foreground review dialog can show full project arguments. Never include them in notifications.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ReviewDetails { get; init; }
    public bool RequiresConfirmation => Risk is AgentToolRisk.Write or AgentToolRisk.Permission;
}

public sealed record AgentToolResult(
    string ToolCallId,
    string ToolName,
    bool Ok,
    string Status,
    string Summary,
    IReadOnlyDictionary<string, object?> Facts,
    string? ErrorCode = null,
    IReadOnlyDictionary<string, object?>? LocalOnlyData = null)
{
    public string ToModelJson() => JsonSerializer.Serialize(new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["toolCallId"] = ToolCallId,
        ["toolName"] = ToolName,
        ["ok"] = Ok,
        ["status"] = Status,
        ["summary"] = Summary,
        ["facts"] = Facts,
        ["errorCode"] = ErrorCode,
    }, FuFuJiiiJson.Compact);
}

/// <summary>
/// Guards against degenerate tool loops (e.g. model repeatedly invoking identical calls).
/// Mirrors Dart AgentProgressGuard: RepeatLimit=3, EntryLimit=32 -> tool_loop_detected.
/// </summary>
public sealed class AgentProgressGuard
{
    public const int RepeatLimit = 3;
    public const int EntryLimit = 32;

    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly Dictionary<string, string> _receipts = new(StringComparer.Ordinal);

    private static string Signature(string toolName, IReadOnlyDictionary<string, object?> arguments) =>
        toolName + ":" + FuFuJiiiJson.Canonical(arguments);

    public void Observe(AgentToolCall call, AgentToolResult result)
    {
        var key = Signature(call.ToolName, call.Arguments);
        if (!_counts.ContainsKey(key)) return;
        // Never retain local-only material. A changed observation resets the consecutive no-progress count.
        var receipt = FuFuJiiiJson.Canonical(new { result.Ok, result.ErrorCode, result.Status, result.Facts });
        if (_receipts.TryGetValue(key, out var old) && old != receipt) _counts[key] = 1;
        _receipts[key] = receipt;
    }

    public void RecordOrThrow(string toolName, IReadOnlyDictionary<string, object?> arguments)
    {
        var sig = Signature(toolName, arguments);
        if (!_counts.TryGetValue(sig, out var count))
        {
            while (_counts.Count >= EntryLimit && _order.Count > 0)
            {
                var oldest = _order.Dequeue();
                _counts.Remove(oldest);
                _receipts.Remove(oldest);
            }
            _order.Enqueue(sig);
            _counts[sig] = 1;
            return;
        }

        count++;
        _counts[sig] = count;
        if (count >= RepeatLimit)
            throw new AgentProtocolException("tool_loop_detected", "检测到重复工具调用循环，已自动中断。");
    }

    public void Reset()
    {
        _counts.Clear();
        _receipts.Clear();
        _order.Clear();
    }
}

/// <summary>Read-only directory listing item. The journal owns all messages and attachments.</summary>
public sealed record AgentSessionSummary(
    string SessionId,
    string Title,
    long UpdatedAtMs,
    string? Error = null);
