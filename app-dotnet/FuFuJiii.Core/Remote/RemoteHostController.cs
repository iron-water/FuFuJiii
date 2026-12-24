using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuJiii.Core.Remote;

public interface IRemoteCredentialStore
{
    IEnumerable<(string HostId, string? Label, RelayCredentials? Credentials)> ReadAll();
    void Save(string label, RelayCredentials credentials);
    void Forget(string hostId);
}

// Reference identity distinguishes re-opening the same conversation and re-connecting a new transport.
public sealed class RemoteTarget(string hostId, string sessionId)
{
    public string HostId { get; } = hostId;
    public string SessionId { get; } = sessionId;
}

public sealed record RemoteHostView(string HostId, string Label, string Endpoint, string Status,
    bool Online, JsonElement? Workspace, JsonElement? Overview)
{
    internal Guid Pairing { get; } = Guid.NewGuid();
}

/// <summary>Process-owned connections. Only explicit read-only mirrors and credentials survive a restart.</summary>
public sealed partial class RemoteHostController(IRemoteCredentialStore store, Func<long> elapsedMilliseconds,
    SessionMirrorStore? mirrors = null) : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private const long GraceMs = 5 * 60 * 1000;
    private readonly object _sync = new();
    private readonly Dictionary<string, Host> _hosts = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _navigation = new(1, 1);
    private Task? _startup;
    private volatile Selection? _selected;

    // Network operations on different hosts proceed independently. Their gates never nest.
    private sealed class Host(string id, string label, RelayCredentials? credentials)
    {
        public readonly RelayCredentials? Credentials = credentials;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public volatile CancellationTokenSource Transfers = new();
        public readonly CancellationTokenSource Lifetime = new();
        public volatile RemoteHostView View = new(id, label, credentials?.Endpoint ?? "",
            credentials is null ? "凭据不可用，请重新配对" : "正在连接", false, null, null);
        public volatile MobileRelayClient? Client;
        public volatile PhoneSessionPeer? Peer;
        public bool Blocked = credentials is null;
        public long RetryDeadline;
        public int Failures;
        public object? PendingRetry;
    }

    // A new object even for A -> B -> A so a delayed callback cannot target a subsequent visit.
    private sealed class Selection(Host host, string id)
    {
        public readonly Host Host = host;
        public readonly string Id = id;
        public volatile RemoteTarget Target = new(host.View.HostId, id);
        public MobileRelayClient? Subscription;
        public volatile Frame? Current;
        public int Dirty;
        public int Pumping;
    }

    // Publish the cursor atomically with its snapshot. Only a scoped snapshot can advance this watermark.
    private sealed record Frame(JsonElement Snapshot, string Epoch, long Sequence);
    private sealed class ActionError(string message) : InvalidOperationException(message);

    public event Action? Changed;
    public IReadOnlyList<RemoteHostView> Hosts
    {
        get { lock (_sync) return _hosts.Values.Select(host => host.View).ToArray(); }
    }
    public RemoteTarget? Target => _selected?.Target;
    public JsonElement? SnapshotFor(RemoteTarget target) =>
        _selected is { } selected && selected.Target == target && selected.Host.Client is { IsConnected: true }
            ? selected.Current?.Snapshot : null;

    public bool Supports(string method) => _selected is { Current: not null } selected &&
        selected.Host.View.Online && selected.Host.Client is { IsConnected: true } client && client.Supports(method);

    public Task InitializeAsync()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_shutdown.IsCancellationRequested, this);
            return _startup ??= Task.Run(Restore);
        }
    }

    private void Restore()
    {
        var restored = store.ReadAll().Select(item => new Host(item.HostId,
            item.Label ?? "配对不可用", item.Credentials)).ToArray();
        lock (_sync)
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            foreach (var host in restored) _hosts.Add(host.View.HostId, host);
        }
        Changed?.Invoke();
        // A sleeping desktop must not hold up the host list or the local chat at startup.
        foreach (var host in restored.Where(h => !h.Blocked))
            _ = RunAsync(host, () => RefreshLockedAsync(host), background: true);
    }

    public async Task PairAsync(string endpoint, string code, string label)
    {
        await InitializeAsync().ConfigureAwait(false);
        label = label.Trim();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        request.CancelAfter(RequestTimeout);
        RelayCredentials credentials;
        try
        {
            // Pairing codes are single-use. A failed pair is never put on the reconnect queue.
            credentials = await MobileRelayClient.PairAsync(endpoint.Trim(), code.Trim(), label, request.Token).ConfigureAwait(false);
        }
        catch (Exception) { throw new ActionError("配对失败，请检查宿主地址、网络和一次性配对码。"); }

        if (label.Length == 0) label = new Uri(credentials.Endpoint).Host;
        var next = new Host(credentials.HostId, label, credentials);
        await _navigation.WaitAsync(_shutdown.Token).ConfigureAwait(false);
        try
        {
            try { await Task.Run(() => store.Save(label, credentials), _shutdown.Token).ConfigureAwait(false); }
            catch (Exception) { throw new ActionError("配对凭据未能安全保存，请检查设备密钥库并重新配对。"); }
            Host? previous;
            lock (_sync)
            {
                _shutdown.Token.ThrowIfCancellationRequested();
                _hosts.TryGetValue(credentials.HostId, out previous);
                _hosts[credentials.HostId] = next;
            }
            if (previous is not null) Retire(previous);
        }
        finally { _navigation.Release(); }
        Changed?.Invoke();
        // A connection failure after durable pairing is represented by this host's status.
        await RunAsync(next, () => RefreshLockedAsync(next), background: true).ConfigureAwait(false);
    }

    public async Task ForgetAsync(string hostId)
    {
        await InitializeAsync().ConfigureAwait(false);
        await _navigation.WaitAsync(_shutdown.Token).ConfigureAwait(false);
        try
        {
            var host = Find(hostId);
            host.Peer?.Revoke();
            // The mirror store invalidates in-flight pulls before deleting published data.
            host.Transfers.Cancel();
            try
            {
                await Task.Run(() =>
                {
                    mirrors?.ForgetHost(hostId);
                    store.Forget(hostId);
                }, _shutdown.Token).ConfigureAwait(false);
                lock (_sync) _hosts.Remove(hostId);
                Retire(host);
            }
            catch (Exception)
            {
                host.Transfers = new CancellationTokenSource();
                throw new ActionError("无法移除配对信息，请重试。");
            }
        }
        finally { _navigation.Release(); }
        Changed?.Invoke();
    }

    private Host Find(string id)
    {
        lock (_sync) return _hosts.TryGetValue(id, out var host) ? host : throw new ActionError("找不到该配对宿主。");
    }

    public async Task RefreshAsync(string hostId)
    {
        await InitializeAsync().ConfigureAwait(false);
        var host = Find(hostId);
        await RunAsync(host, () => RefreshLockedAsync(host)).ConfigureAwait(false);
    }

    public async Task SelectAsync(string hostId, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await InitializeAsync().ConfigureAwait(false);
        await _navigation.WaitAsync(_shutdown.Token).ConfigureAwait(false);
        try
        {
            var host = Find(hostId);
            if (_selected is { } current && current.Host == host && current.Id == sessionId)
            {
                await RunAsync(host, () => RefreshLockedAsync(host)).ConfigureAwait(false);
                return;
            }
            var previous = _selected;
            var selection = new Selection(host, sessionId);
            await RunAsync(host, async () =>
            {
                if (!host.View.Online || host.Client is not { IsConnected: true })
                    await RefreshLockedAsync(host).ConfigureAwait(false);
                var client = host.Client ?? throw new IOException();
                // Keep the old target visible until the destination is usable. A subscription on the same
                // socket replaces the previous one on the server. Never unsubscribe its replacement.
                var frame = await ReadFrameAsync(selection, client).ConfigureAwait(false);
                selection.Current = frame;
                await SubscribeAsync(selection, client, frame).ConfigureAwait(false);
                lock (_sync)
                {
                    _shutdown.Token.ThrowIfCancellationRequested();
                    _selected = selection;
                }
                // Events during the handover were addressed to the old selection. Close that gap once.
                if (selection.Subscription is not null) RequestSnapshot(selection, client);
            }, selecting: true).ConfigureAwait(false);
            if (previous is not null && previous.Host != host) _ = UnsubscribeAsync(previous);
        }
        finally { _navigation.Release(); Changed?.Invoke(); }
    }

    public async Task LeaveAsync()
    {
        await _navigation.WaitAsync(_shutdown.Token).ConfigureAwait(false);
        try
        {
            var old = _selected;
            if (old is null) return;
            _selected = null;
            _ = UnsubscribeAsync(old);
            Changed?.Invoke();
        }
        finally { _navigation.Release(); }
    }

    private async Task UnsubscribeAsync(Selection old)
    {
        var host = old.Host;
        await RunAsync(host, async () =>
        {
            if (old.Subscription is not { } client || client != host.Client || _selected?.Host == host) return;
            try
            {
                var ack = await CallAsync(host, client, "session.unsubscribe", new { sessionId = old.Id }).ConfigureAwait(false);
                if (ack.GetProperty("ok").ValueKind != JsonValueKind.True) throw new InvalidDataException();
            }
            catch (Exception error)
            {
                // No acknowledgement means the old subscription may still be live. Closing the socket removes it.
                await DropLockedAsync(host, IsAuthError(error)).ConfigureAwait(false);
            }
        }, background: true).ConfigureAwait(false);
    }

    public Task SendAsync(RemoteTarget target, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return CommandAsync(target, "session.send", sessionId => new { sessionId, text });
    }

    public Task StopAsync(RemoteTarget target) => CommandAsync(target, "session.stop", sessionId => new { sessionId });

    public Task RespondAsync(RemoteTarget target, string requestId, string decision, string? value = null, bool cancelled = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        if (decision is not ("approve" or "deny" or "value" or "cancel") ||
            (decision == "value" && value is null) || (cancelled && decision != "cancel"))
            throw new ActionError("无效的单次交互响应。");
        return CommandAsync(target, "session.respond", sessionId => new
        {
            sessionId, requestId, decision, value = decision == "value" ? value : null, cancelled = decision == "cancel"
        });
    }

    private Task CommandAsync(RemoteTarget target, string method, Func<string, object> parameters)
    {
        var selection = _selected ?? throw new ActionError("请先选择远程会话。");
        if (selection.Target != target) throw new ActionError("会话已切换，请重新确认操作。");
        var host = selection.Host;
        var client = host.Client;
        if (client is null || !Supports(method)) throw new ActionError("宿主离线或未授权此操作。");
        return RunAsync(host, async () =>
        {
            // Pin the exact selection and transport the operator saw. A queued command never follows a reconnect.
            if (selection != _selected || selection.Target != target || client != host.Client || !Supports(method))
                throw new ActionError("连接或会话已切换，请重新确认操作。");
            var result = await CallAsync(host, client, method, parameters(selection.Id)).ConfigureAwait(false);
            if (!result.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True ||
                (method == "session.respond" && (!result.TryGetProperty("accepted", out var accepted) || accepted.ValueKind != JsonValueKind.True)))
            {
                RequestSnapshot(selection, client);
                throw new ActionError("宿主未接受此操作，交互可能已由其他客户端处理。");
            }
            if (selection.Subscription != client) RequestSnapshot(selection, client);
        }, command: true);
    }

    private async Task RefreshLockedAsync(Host host)
    {
        if (host.Blocked || host.Credentials is null) throw new ActionError("凭据不可用，请重新配对。");
        host.PendingRetry = null;
        if (host.Client is not { IsConnected: true } client)
        {
            if (host.Client is { } previous) await previous.DisposeAsync().ConfigureAwait(false);
            host.View = host.View with { Online = false, Workspace = null, Overview = null };
            if (_selected is { } old && old.Host == host)
            {
                old.Current = null;
                old.Subscription = null;
                old.Target = new RemoteTarget(host.View.HostId, old.Id);
            }
            client = new MobileRelayClient(host.Peer is { Active: true } grant ? grant : null);
            host.Client = client;
            client.Disconnected += () => _ = RunAsync(host, () => host.Client == client
                ? DropLockedAsync(host, blocked: false) : Task.CompletedTask, background: true);
            client.EventReceived += envelope =>
            {
                var selection = _selected;
                if (selection?.Host == host && selection.Id == envelope.GetProperty("sessionId").GetString() &&
                    envelope.GetProperty("hostId").GetString() == host.View.HostId)
                    RequestSnapshot(selection, client);
            };
            using var timeout = TimeoutFor(host);
            await client.ConnectAsync(host.Credentials, timeout.Token).ConfigureAwait(false);
        }

        JsonElement? overview = client.Supports("host.overview")
            ? await CallAsync(host, client, "host.overview", new { }).ConfigureAwait(false) : null;
        JsonElement? workspace = client.Supports("workspace.list")
            ? await CallAsync(host, client, "workspace.list", new { }).ConfigureAwait(false) : null;
        host.Lifetime.Token.ThrowIfCancellationRequested();
        if (!client.IsConnected) throw new IOException();
        host.View = host.View with { Online = true, Status = "已连接", Workspace = workspace, Overview = overview };
        if (_selected is { } selected && selected.Host == host)
            await LoadSessionAsync(selected, client).ConfigureAwait(false);
        host.RetryDeadline = 0;
        host.Failures = 0;
    }

    private async Task LoadSessionAsync(Selection selected, MobileRelayClient client)
    {
        await SnapshotAsync(selected, client).ConfigureAwait(false);
        if (selected != _selected || selected.Current is not { } frame || selected.Subscription == client) return;
        await SubscribeAsync(selected, client, frame).ConfigureAwait(false);
    }

    private async Task SubscribeAsync(Selection selected, MobileRelayClient client, Frame frame)
    {
        if (!client.Supports("session.subscribe") || !client.Supports("session.unsubscribe")) return;

        // The receiver is already installed. Replay the interval between this read and the server's subscribe
        // operation. Its ack.seq is the server's watermark and never substitutes for the displayed cursor.
        var ack = await CallAsync(selected.Host, client, "session.subscribe",
            new { sessionId = selected.Id, epoch = frame.Epoch, after = frame.Sequence }).ConfigureAwait(false);
        selected.Subscription = client;
        if (ack.GetProperty("resync").GetBoolean() || ack.GetProperty("epoch").GetString() != frame.Epoch)
            RequestSnapshot(selected, client);
    }

    private async Task<Frame> ReadFrameAsync(Selection selected, MobileRelayClient client)
    {
        if (!client.Supports("session.snapshot")) throw new ActionError("此宿主未授予会话读取权限。");
        var snapshot = await CallAsync(selected.Host, client, "session.snapshot", new { sessionId = selected.Id })
            .ConfigureAwait(false);
        if (client != selected.Host.Client || !client.IsConnected) throw new IOException();
        if (snapshot.GetProperty("session").GetProperty("id").GetString() != selected.Id ||
            snapshot.GetProperty("epoch").GetString() is not { Length: > 0 } epoch ||
            !snapshot.GetProperty("seq").TryGetInt64(out var seq) || seq < 0)
            throw new InvalidDataException();
        if (!client.Supports("session.respond") && snapshot.TryGetProperty("pendingUi", out var pending) &&
            (pending.ValueKind != JsonValueKind.Array || pending.GetArrayLength() != 0))
            throw new InvalidDataException();
        return new Frame(snapshot, epoch, seq);
    }

    private async Task SnapshotAsync(Selection selected, MobileRelayClient client)
    {
        var frame = await ReadFrameAsync(selected, client).ConfigureAwait(false);
        if (selected != _selected) return;
        if (selected.Current is { } previous && frame.Epoch == previous.Epoch && frame.Sequence < previous.Sequence) return;
        selected.Current = frame;
    }

    private void RequestSnapshot(Selection selected, MobileRelayClient client)
    {
        if (_selected != selected || selected.Host.Client != client) return;
        Interlocked.Exchange(ref selected.Dirty, 1);
        if (Interlocked.CompareExchange(ref selected.Pumping, 1, 0) == 0) _ = PumpAsync(selected);
    }

    private async Task PumpAsync(Selection selected)
    {
        var host = selected.Host;
        try
        {
            while (_selected == selected && Volatile.Read(ref selected.Dirty) != 0)
            {
                // Coalesce token bursts, but keep the trailing invalidation even when it arrives mid-read.
                await Task.Delay(180, host.Lifetime.Token).ConfigureAwait(false);
                await RunAsync(host, () =>
                {
                    // Keep the flag set while waiting for subscribe so early events and resync share one read.
                    Interlocked.Exchange(ref selected.Dirty, 0);
                    return selected == _selected && host.Client is { IsConnected: true } current
                        ? SnapshotAsync(selected, current) : Task.CompletedTask;
                }, background: true).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (host.Lifetime.IsCancellationRequested) { }
        finally
        {
            Interlocked.Exchange(ref selected.Pumping, 0);
            if (Volatile.Read(ref selected.Dirty) != 0 && host.Client is { IsConnected: true } client)
                RequestSnapshot(selected, client);
        }
    }

    private static CancellationTokenSource TimeoutFor(Host host)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(host.Lifetime.Token);
        timeout.CancelAfter(RequestTimeout);
        return timeout;
    }

    private static async Task<JsonElement> CallAsync(Host host, MobileRelayClient client, string method, object parameters)
    {
        using var timeout = TimeoutFor(host);
        return await client.CallAsync(method, parameters, timeout.Token).ConfigureAwait(false);
    }

    private static bool IsAuthError(Exception error) => error is UnauthorizedAccessException or
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden } or
        InvalidOperationException { Message: "unauthorized" or "revoked" or "expired" or "token_expired" };

    private async Task RunAsync(Host host, Func<Task> operation, bool background = false, bool command = false, bool selecting = false)
    {
        await host.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (host.Lifetime.IsCancellationRequested) throw new ActionError("配对已移除。");
            await operation().ConfigureAwait(false);
        }
        catch (ActionError error)
        {
            if (!background) throw;
            host.View = host.View with { Status = error.Message };
        }
        catch (Exception error)
        {
            if (host.Lifetime.IsCancellationRequested)
            {
                if (!background) throw new ActionError("配对已移除。");
                return;
            }
            var blocked = IsAuthError(error) || (!host.View.Online && error is InvalidDataException or ArgumentException);
            if (blocked || host.Client is not { IsConnected: true } || error is OperationCanceledException or IOException)
                await DropLockedAsync(host, blocked).ConfigureAwait(false);
            else
            {
                if (!command && !selecting && _selected is { } current && current.Host == host) current.Current = null;
                host.View = host.View with { Status = "宿主未完成请求，请刷新检查" };
            }
            if (!background)
                throw new ActionError(blocked ? "宿主未通过身份验证，请重新配对。" : command
                    ? "无法确认操作结果，未自动重发，请刷新检查。" : "无法读取远程宿主或会话，请刷新检查。");
        }
        finally
        {
            host.Gate.Release();
            if (!host.Lifetime.IsCancellationRequested) Changed?.Invoke();
        }
    }

    private async Task DropLockedAsync(Host host, bool blocked)
    {
        var client = host.Client;
        host.Client = null;
        host.Blocked |= blocked;
        if (host.Blocked) host.Peer?.Revoke();
        if (_selected is { } selected && selected.Host == host)
        {
            // Never keep stale approvals. Reconnect obtains a fresh snapshot before subscribing.
            selected.Subscription = null;
            selected.Current = null;
        }
        host.View = host.View with
        {
            Online = false, Workspace = null, Overview = null,
            Status = host.Blocked ? "身份验证失败，请重新配对" : "已断线，正在重连"
        };
        if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
        if (host.Blocked || host.Lifetime.IsCancellationRequested || host.PendingRetry is not null) return;
        var now = elapsedMilliseconds();
        if (host.RetryDeadline == 0) host.RetryDeadline = now + GraceMs;
        var remaining = host.RetryDeadline - now;
        if (remaining <= 0)
        {
            EndRecovery(host);
            return;
        }
        var backoff = Math.Min(20_000, 1_000 << Math.Min(host.Failures++, 5));
        var waitMs = (int)Math.Min(backoff, remaining > 1_000 ? remaining - 1_000 : remaining);
        host.PendingRetry = new object();
        _ = RetryAsync(host, host.PendingRetry, waitMs);
    }

    private static void EndRecovery(Host host)
    {
        host.View = host.View with { Status = "自动重连已停止，请手动刷新" };
        host.PendingRetry = null;
        host.RetryDeadline = 0;
        host.Failures = 0;
    }

    private async Task RetryAsync(Host host, object ticket, int waitMs)
    {
        try { await Task.Delay(waitMs, host.Lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        await RunAsync(host, async () =>
        {
            if (ticket != host.PendingRetry || host.Blocked) return;
            if (elapsedMilliseconds() >= host.RetryDeadline) EndRecovery(host);
            else await RefreshLockedAsync(host).ConfigureAwait(false);
        }, background: true).ConfigureAwait(false);
    }

    private void Retire(Host host)
    {
        if (_selected?.Host == host) _selected = null;
        host.Peer?.Revoke();
        host.Lifetime.Cancel();
        _ = CloseAsync(host);
    }

    private static async Task CloseAsync(Host host)
    {
        await host.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var client = host.Client;
            host.Client = null;
            if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
        }
        finally { host.Gate.Release(); }
    }

    public void Dispose()
    {
        Host[] hosts;
        lock (_sync)
        {
            if (_shutdown.IsCancellationRequested) return;
            _shutdown.Cancel();
            Changed = null;
            _selected = null;
            hosts = _hosts.Values.ToArray();
            _hosts.Clear();
        }
        foreach (var host in hosts) Retire(host);
    }
}
