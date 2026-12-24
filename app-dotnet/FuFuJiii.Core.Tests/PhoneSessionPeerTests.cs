using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Remote;
using Xunit;

namespace FuFuJiii.Core.Tests;

public sealed class PhoneSessionPeerTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("phone-peer-");
    private readonly string _host = Guid.NewGuid().ToString("N");
    private readonly string _id = Guid.NewGuid().ToString("N");
    private readonly List<string?> _commands = [];
    private readonly StatusPort _device = new();
    private bool _selected = true;
    private readonly FileAgentSessionStore _store;
    private readonly FuFuJiiiAgentSession _session;
    private readonly SessionMirrorStore _mirrors;

    public PhoneSessionPeerTests()
    {
        _store = new(Path.Combine(_temp.FullName, "sessions"));
        _session = AgentCoreTests.CreateSession(new AgentCoreTests.RecordingModel(true), _id, _store.CreateLog(_id));
        _mirrors = new(Path.Combine(_temp.FullName, "mirror"));
    }

    public void Dispose() => _temp.Delete(true);
    private PhoneSessionPeer Share(PhoneShareOptions options) => new(_host, options, _session,
        new SessionProject(Guid.NewGuid().ToString("D"), "One"), _store, _device, () => _selected, () => false,
        (text, ct) => { ct.ThrowIfCancellationRequested(); _commands.Add(text); return Task.CompletedTask; });
    private static async Task<JsonElement> Call(PhoneSessionPeer peer, string method, object args, CancellationToken token = default) =>
        JsonSerializer.SerializeToElement(await peer.InvokeAsync(method, JsonSerializer.SerializeToElement(args), token));

    [Fact]
    public async Task ReadOnlyScopeIsBoundToOneLiveSelectionAndDoesNotExposeToolsOrSystem()
    {
        var peer = Share(new());
        await _session.SendAsync("hello", new NativeAgentCallbacks());
        var list = await Call(peer, "workspace.list", new { });
        Assert.Equal(_id, list.GetProperty("projects")[0].GetProperty("sessions")[0].GetProperty("id").GetString());
        var snapshot = await Call(peer, "session.snapshot", new { sessionId = _id });
        Assert.Contains("hello", snapshot.ToString());
        Assert.DoesNotContain("device.status", snapshot.ToString());
        Assert.DoesNotContain("system", snapshot.ToString());
        foreach (var method in new[] { "session.stop", "session.send", "session.events", "session.asset", "tool.invoke", "session.approve" })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Call(peer, method, new { sessionId = _id }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Call(peer, "session.snapshot", new { sessionId = "other" }));
        _selected = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Call(peer, "host.overview", new { }));
        Assert.Empty(_commands);
        Assert.Equal(0, _device.Reads);
    }

    [Fact]
    public async Task ControlAndStatusAreExplicitAndRevocable_NoOtherToolsOrLocalCommands()
    {
        var peer = Share(new(Control: true, DeviceStatus: true));
        await Call(peer, "session.send", new { sessionId = _id, text = "  answer me  " });
        await Call(peer, "session.stop", new { sessionId = _id });
        Assert.Equal(new string?[] { "answer me", null }, _commands);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Call(peer, "session.send", new { sessionId = _id, text = "  /remind secret" }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Call(peer, "tool.invoke", new { sessionId = _id, name = "run_command" }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Call(peer, "tool.invoke", new { sessionId = _id, name = "device.status", args = "x" }));
        var response = await Call(peer, "tool.invoke", new { sessionId = _id, name = "device.status" });
        Assert.True(response.GetProperty("success").GetBoolean());
        Assert.True(response.TryGetProperty("images", out _));
        Assert.True(response.TryGetProperty("exitCode", out _));
        Assert.False(response.GetProperty("cancelled").GetBoolean());
        peer.Revoke();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Call(peer, "session.stop", new { sessionId = _id }));
        Assert.Equal(1, _device.Reads);
        Assert.Equal(2, _commands.Count);
    }

    [Fact]
    public async Task RealJournalToMirrorAndFreshProject_PreservesTurnAndRebuildsFrame()
    {
        var peer = Share(new(Export: true));
        Task<JsonElement> Read(string method, object args, CancellationToken ct) => Call(peer, method, args, ct);
        await _session.SendAsync("first question", new NativeAgentCallbacks());
        var first = await _mirrors.PullAsync(_host, _id, Read, default);
        await _session.SendAsync("next question", new NativeAgentCallbacks());
        var current = await _mirrors.PullAsync(_host, _id, Read, default);
        Assert.True(current.Cursor > first.Cursor);
        Assert.Equal([_id], _mirrors.ListSessions(_host));
        Assert.Empty(_mirrors.ListSessions(Guid.NewGuid().ToString("N")));
        peer.Revoke();
        var offline = Assert.IsType<SessionMirror>(_mirrors.Read(_host, _id));
        var sourceBytes = File.ReadAllBytes(_store.GetLogPath(_id));
        Assert.Throws<UnauthorizedAccessException>(() => _store.ForkIntoNewProject(offline, false));
        Assert.Throws<OperationCanceledException>(() => _store.ForkIntoNewProject(offline, true, new CancellationToken(true)));
        Assert.Single(_store.ListSessions());
        var fresh = _store.ForkIntoNewProject(offline, true);
        Assert.NotEqual(_id, fresh);
        var path = _store.GetLogPath(fresh);
        var log = new KernelEventLog();
        log.Bind(path);
        Assert.Null(log.Frame);
        var model = new AgentCoreTests.RecordingModel();
        var fork = AgentCoreTests.CreateSession(model, fresh, path);
        await fork.SendAsync("local first turn", new NativeAgentCallbacks());
        var request = Assert.Single(model.Requests);
        Assert.Equal(PureAgentRole.System, request[0].Role);
        Assert.Single(request, m => m.Role == PureAgentRole.System);
        Assert.Contains("/workspace", request[0].Content);
        Assert.Contains(request, m => m.Content == "first question");
        Assert.Contains(request, m => m.Content == "next question");
        Assert.Contains(request, m => m.Role == PureAgentRole.Tool && m.ToolCallId == "call-device");
        Assert.Single(request, m => m.Origin == PureAgentMessage.OriginKernelNote);
        Assert.Equal("local first turn", request[^1].Content);
        var restarted = new KernelEventLog();
        restarted.Bind(path);
        Assert.NotNull(restarted.Frame);
        Assert.Equal(sourceBytes, File.ReadAllBytes(_store.GetLogPath(_id)));
        _mirrors.ForgetHost(_host);
        Assert.Null(_mirrors.Read(_host, _id));
        Assert.Equal(2, _store.ListSessions().Count);
    }

    private sealed class StatusPort : IAgentDevicePort
    {
        public int Reads;
        public Task<DeviceStatusSnapshot> GetDeviceStatusAsync(CancellationToken ct = default)
        {
            Reads++;
            return Task.FromResult(new DeviceStatusSnapshot("test", "offline", 36, "16", true, false, false, false, true));
        }
    }
}
