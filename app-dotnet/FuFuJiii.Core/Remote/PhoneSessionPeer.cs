using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuJiii.Core.Agent;

namespace FuFuJiii.Core.Remote;

/// <summary>One explicit, process-local grant to one desktop for one selected phone session.</summary>
public sealed record PhoneShareOptions(bool Control = false, bool Export = false, bool DeviceStatus = false);

public sealed class PhoneSessionPeer : IMobilePeer
{
    private readonly CancellationTokenSource _revoked = new();
    private readonly Func<bool> _current;
    private readonly Func<bool> _running;
    private readonly Func<string?, CancellationToken, Task> _command;
    private readonly IAgentDevicePort _device;
    private readonly FuFuJiiiAgentSession _session;
    private readonly SessionProject _project;
    private readonly FileAgentSessionStore _store;
    public string HostId { get; }
    public string SessionId => _session.SessionId;
    public IReadOnlyList<string> Capabilities { get; }
    public bool Active => !_revoked.IsCancellationRequested && _current();
    public void Revoke() => _ = _revoked.CancelAsync();

    public PhoneSessionPeer(string hostId, PhoneShareOptions options, FuFuJiiiAgentSession session,
        SessionProject project, FileAgentSessionStore store, IAgentDevicePort device, Func<bool> current,
        Func<bool> running, Func<string?, CancellationToken, Task> command)
    {
        if (!Guid.TryParseExact(hostId, "N", out var id) || id == Guid.Empty) throw new ArgumentException(nameof(hostId));
        HostId = hostId;
        _session = session;
        _project = project;
        _store = store;
        _device = device;
        _current = current;
        _running = running;
        _command = command;
        var methods = new List<string> { "host.overview", "workspace.list", "session.snapshot" };
        if (options.Control) methods.AddRange(["session.send", "session.stop"]);
        if (options.Export) methods.AddRange(["session.events", "session.asset"]);
        if (options.DeviceStatus) methods.Add("tool.invoke");
        Capabilities = methods.AsReadOnly();
    }

    public async Task<object> InvokeAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        if (!Active || !Capabilities.Contains(method, StringComparer.Ordinal)) throw new UnauthorizedAccessException();
        if (parameters.ValueKind != JsonValueKind.Object) throw new ArgumentException(nameof(parameters));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _revoked.Token);
        var token = lifetime.Token;
        token.ThrowIfCancellationRequested();
        if (method is not ("host.overview" or "workspace.list") && Text(parameters, "sessionId", 32) != SessionId)
            throw new UnauthorizedAccessException();
        object result;
        switch (method)
        {
            case "host.overview":
                result = new { hostId = HostId, platform = "Android", name = "手机", tools = Capabilities.Contains("tool.invoke") ? new[] { "device.status" } : Array.Empty<string>() };
                break;
            case "workspace.list":
                var summary = new { id = SessionId, name = _session.Title, activity = _running() ? "Running" : "Idle" };
                result = new { projects = new[] { new { id = _project.Id, name = _project.Name, sessions = new[] { summary } } } };
                break;
            case "session.snapshot":
                // Keep raw tool parameters, system prompts, private reasoning and asset references out of a read grant.
                var visible = _session.Messages.Where(m => m.Role is PureAgentRole.User or PureAgentRole.Assistant &&
                    m.Origin is null && !string.IsNullOrWhiteSpace(m.Content)).TakeLast(64).ToArray();
                result = new { hostId = HostId, sessionId = SessionId, running = _running(),
                    messages = visible.Select(m => new { role = m.Role.ToString().ToLowerInvariant(), text = Clip(m.Content) }).ToArray() };
                break;
            case "session.send":
            case "session.stop":
                var input = method == "session.send" ? Text(parameters, "text", 8000).Trim() : null;
                // Local chat shortcuts can mutate reminders outside a model turn. Do not delegate them.
                if (input?.StartsWith('/') == true) throw new UnauthorizedAccessException();
                await _command(input, token).ConfigureAwait(false);
                result = new { ok = true };
                break;
            case "tool.invoke":
                if (Text(parameters, "name", 64) != "device.status" ||
                    parameters.EnumerateObject().Any(p => p.Name is not ("sessionId" or "name")))
                    throw new UnauthorizedAccessException();
                var status = await _device.GetDeviceStatusAsync(token).ConfigureAwait(false);
                result = new { success = true, output = JsonSerializer.Serialize(status.ToMap()), images = Array.Empty<object>(), exitCode = (int?)null, cancelled = false };
                break;
            case "session.events":
            case "session.asset":
                var path = _store.GetLogPath(SessionId);
                var root = Path.GetDirectoryName(path)!;
                var json = method == "session.events"
                    ? SessionExport.EventsJson(root, path, null, Number(parameters, "after", 0), checked((int)Number(parameters, "limit", 64)), token)
                    : SessionExport.AssetJson(root, path, null, Text(parameters, "name", 255), Number(parameters, "offset", 0),
                        checked((int)Number(parameters, "count", 65536)), token);
                result = JsonSerializer.Deserialize<JsonElement>(json);
                break;
            default: throw new UnauthorizedAccessException();
        }
        token.ThrowIfCancellationRequested();
        if (!Active) throw new UnauthorizedAccessException();
        return result;
    }

    private static string Clip(string text) => text.Length <= 8000 ? text :
        text[..(char.IsHighSurrogate(text[7999]) ? 7999 : 8000)] + "…";
    private static string Text(JsonElement args, string key, int max) =>
        args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) && text.Length <= max && !text.Contains('\0')
            ? text : throw new ArgumentException(key);
    private static long Number(JsonElement args, string key, long fallback) => !args.TryGetProperty(key, out var item)
        ? fallback : item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var n) && n >= 0 ? n : throw new ArgumentException(key);
}
