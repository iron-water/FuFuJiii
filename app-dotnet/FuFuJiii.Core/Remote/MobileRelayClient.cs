using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace FuFuJiii.Core.Remote;

public sealed record RelayCredentials(string Endpoint, string HostId, string DeviceId, string Token, string[] Scopes)
{
    public override string ToString() => "RelayCredentials { [redacted] }";
}

/// <summary>一次配对后的单条主动连接。断线后由上层新建实例并按游标续订，不重放请求。</summary>
public sealed class MobileRelayClient : IAsyncDisposable
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private const int MaxInFlight = 16;
    private const string Protocol = "fufucode.mobile.v1";
    private static readonly Dictionary<string, string> Methods = new(StringComparer.Ordinal)
    {
        ["host.overview"] = "read", ["workspace.list"] = "read",
        ["session.snapshot"] = "read", ["session.subscribe"] = "read", ["session.unsubscribe"] = "read",
        ["session.send"] = "control", ["session.stop"] = "control", ["session.respond"] = "approve",
        ["session.events"] = "export", ["session.asset"] = "export",
    };

    private static bool IsPeerMethod(string method) => method is "host.overview" or "workspace.list"
        or "session.snapshot" or "session.send" or "session.stop" or "session.events" or "session.asset" or "tool.invoke";

    private sealed class Pending(string method)
    {
        public readonly string Method = method;
        public readonly TaskCompletionSource<JsonElement> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Sending;
    }

    private sealed record Outgoing(byte[] Bytes, string? RequestId = null);
    private readonly Channel<Outgoing> _outgoing = Channel.CreateBounded<Outgoing>(
        new BoundedChannelOptions(MaxInFlight * 2) { SingleReader = true });
    private readonly ClientWebSocket _socket = new();
    private readonly HttpMessageInvoker _transport = new(CreateHandler());
    private readonly byte[] _buffer = new byte[16 * 1024];
    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private HashSet<string>? _capabilities;
    private readonly IMobilePeer? _peer;
    private readonly Dictionary<string, CancellationTokenSource> _incoming = new(StringComparer.Ordinal);
    private readonly HashSet<string> _receivedIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reverse = new(StringComparer.Ordinal);
    private string? _phoneHostId;
    private string? _deviceId;
    private bool _started, _closed;
    private Task _workers = Task.CompletedTask;

    public MobileRelayClient() : this(null) { }
    public MobileRelayClient(IMobilePeer? peer) => _peer = peer;

    public event Action<JsonElement>? EventReceived;
    public event Action? Disconnected;
    public bool IsConnected { get { lock (_gate) return _capabilities is not null; } }
    public bool Supports(string method) { lock (_gate) return _capabilities?.Contains(method) == true; }
    public bool SupportsReverse(string method) { lock (_gate) return _capabilities is not null && _reverse.Contains(method); }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    };

    private static Uri Origin(string endpoint)
    {
        // Uri 会把 127.1、整数 IPv4 和带区域标识的 IPv6 等写法规范化，必须再核对原文。
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Host.Length == 0 || uri.Port == 0
            || uri.Scheme is not ("https" or "http") || endpoint.Any(char.IsWhiteSpace)
            || endpoint.Any(char.IsControl) || endpoint.IndexOfAny(['@', '?', '#', '\\', '%']) >= 0
            || !endpoint.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请填写宿主的 HTTPS 地址或本机 HTTP 回环地址。", nameof(endpoint));

        var authority = endpoint[(uri.Scheme.Length + 3)..];
        if (authority.EndsWith('/')) authority = authority[..^1];
        if (authority.Contains('/') || (uri.Scheme == "http" &&
            (uri.Host is not ("localhost" or "127.0.0.1" or "[::1]") ||
             !authority.Equals(uri.Host, StringComparison.OrdinalIgnoreCase) &&
             !authority.Equals($"{uri.Host}:{uri.Port}", StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("端点只能包含协议、主机和端口，明文仅允许明确的本机回环地址。", nameof(endpoint));
        return uri;
    }

    public static async Task<RelayCredentials> PairAsync(string endpoint, string code, string label, CancellationToken ct)
    {
        var origin = Origin(endpoint);
        if (code is not { Length: 6 } || !code.All(char.IsAsciiDigit))
            throw new ArgumentException("配对码必须为六位数字。", nameof(code));
        ct.ThrowIfCancellationRequested();
        using var http = new HttpClient(CreateHandler()) { MaxResponseContentBufferSize = MaxBytes };
        using var content = new ByteArrayContent(Encode(new { code, label }));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        using var response = await http.PostAsync(new Uri(origin, "/api/mobile/pair"), content, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"配对失败 (HTTP {(int)response.StatusCode})。", null, response.StatusCode);
        var reply = Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        if (reply.GetProperty("ok").ValueKind != JsonValueKind.True) throw new InvalidDataException("配对失败。");
        var scopes = Strings(reply, "scopes");
        if (!scopes.Contains("read")) throw new InvalidDataException("配对缺少 read 权限。");
        return new RelayCredentials(origin.GetLeftPart(UriPartial.Authority), Text(reply, "hostId"),
            Text(reply, "deviceId"), Bearer(Text(reply, "token")), scopes);
    }

    public async Task ConnectAsync(RelayCredentials credentials, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_started || _closed) throw new InvalidOperationException("请新建移动连接实例。");
            _started = true;
        }
        try
        {
            var origin = Origin(credentials.Endpoint);
            var scopes = new HashSet<string>(credentials.Scopes, StringComparer.Ordinal);
            if (!scopes.Contains("read")) throw new InvalidDataException("凭据缺少 read 权限。");
            ct.ThrowIfCancellationRequested();
            var uri = new UriBuilder(origin) { Scheme = origin.Scheme == "https" ? "wss" : "ws", Path = "/api/mobile" };
            _socket.Options.CollectHttpResponseDetails = true;
            _socket.Options.AddSubProtocol(Protocol);
            _socket.Options.SetRequestHeader("Authorization", "Bearer " + Bearer(credentials.Token));
            _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            _socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(30);
            await _socket.ConnectAsync(uri.Uri, _transport, ct).ConfigureAwait(false);
            if (_socket.SubProtocol != Protocol) throw new InvalidDataException("宿主未确认移动子协议。");

            // 首帧在启动并发收发前独占连接，防止握手完成前分发事件或接受调用。
            var id = Guid.NewGuid().ToString("N");
            var offered = _peer?.Capabilities.Where(IsPeerMethod).Distinct(StringComparer.Ordinal).ToArray() ?? [];
            object helloArgs = new { major = 1, minor = 0, capabilities = Methods.Keys };
            if (offered.Length > 0)
            {
                _phoneHostId = _peer!.HostId;
                _deviceId = credentials.DeviceId;
                if (string.IsNullOrWhiteSpace(_phoneHostId) || _phoneHostId.Length > 128 || _phoneHostId == credentials.HostId
                    || _phoneHostId.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '/' or '\\'))
                    throw new InvalidDataException("无效的手机宿主标识。");
                helloArgs = new { major = 1, minor = 0, capabilities = Methods.Keys,
                    phoneHostId = _phoneHostId, reverseCapabilities = offered };
            }
            var hello = Request(id, "hello", helloArgs);
            await _socket.SendAsync(hello.AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            var envelope = await ReceiveAsync(ct).ConfigureAwait(false);
            if (Text(envelope, "type") != "result" || Text(envelope, "id") != id)
                throw new InvalidDataException("移动握手失败。");
            var result = envelope.GetProperty("result");
            var hostId = Text(result, "hostId");
            // 同一主版本允许宿主增加方法，仅启用双方明确协商且配对时已获授权的方法。
            if (result.GetProperty("major").GetInt64() != 1 || result.GetProperty("minor").GetInt64() < 0
                || hostId != credentials.HostId || Text(result, "deviceId") != credentials.DeviceId)
                throw new InvalidDataException("移动协议版本或配对身份不一致。");
            scopes.IntersectWith(Strings(result, "scopes"));
            if (!scopes.Contains("read")) throw new InvalidDataException("宿主未授予 read 权限。");
            var capabilities = Strings(result, "capabilities")
                .Where(m => Methods.TryGetValue(m, out var scope) && scopes.Contains(scope))
                .ToHashSet(StringComparer.Ordinal);
            // 旧宿主省略这两个字段，始终保持仅正向。正向 scopes 不能授予手机入口权限。
            if (result.TryGetProperty("phoneHostId", out _) || result.TryGetProperty("reverseCapabilities", out _))
            {
                if (_phoneHostId is null || Text(result, "phoneHostId") != _phoneHostId)
                    throw new InvalidDataException("手机宿主身份不匹配。");
                if (result.GetProperty("reverseCapabilities").GetArrayLength() > 128)
                    throw new InvalidDataException("反向方法列表过长。");
                _reverse.UnionWith(Strings(result, "reverseCapabilities").Intersect(offered, StringComparer.Ordinal));
            }
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_closed, this);
                _capabilities = capabilities;
                _workers = Task.WhenAll(Task.Run(SendLoopAsync), Task.Run(() => ReceiveLoopAsync(hostId)));
            }
        }
        catch (WebSocketException) when (_socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            Close();
            throw new UnauthorizedAccessException("宿主拒绝移动凭据，请重新配对。");
        }
        catch (Exception ex) when (ex is KeyNotFoundException or JsonException or FormatException or InvalidOperationException)
        {
            Close();
            throw new InvalidDataException("无效的移动握手响应。");
        }
        catch
        {
            Close();
            throw;
        }
    }

    public async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Supports(method)) throw new InvalidOperationException("未连接或宿主未授予该方法。");
        var id = Guid.NewGuid().ToString("N");
        var bytes = Request(id, method, parameters);
        var call = new Pending(method);
        using var registration = ct.Register(() => Cancel(id, ct));
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_closed) throw new IOException("移动连接已断开。");
            if (_pending.Count >= MaxInFlight || !_outgoing.Writer.TryWrite(new(bytes, id)))
                throw new InvalidOperationException("busy");
            _pending.Add(id, call);
        }
        return await call.Reply.Task.ConfigureAwait(false);
    }

    private void Cancel(string id, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_pending.Remove(id, out var call)) return;
            call.Reply.TrySetCanceled(ct);
            if (!call.Sending || _outgoing.Writer.TryWrite(new(Encode(new { type = "cancel", id })))) return;
        }
        Close(disconnected: true); // 发送队列已满，无法传达取消。
    }

    private async Task SendLoopAsync()
    {
        try
        {
            await foreach (var frame in _outgoing.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                lock (_gate)
                {
                    if (_closed) break;
                    if (frame.RequestId is { } id)
                    {
                        if (!_pending.TryGetValue(id, out var call)) continue;
                        call.Sending = true;
                    }
                }
                // 单次调用取消只发送 cancel。将它的 ct 传给网络写操作会中止整个 WebSocket。
                await _socket.SendAsync(frame.Bytes.AsMemory(), WebSocketMessageType.Text, true, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception) { Close(disconnected: true); }
        finally { while (_outgoing.Reader.TryRead(out _)) { } }
    }

    private async Task ReceiveLoopAsync(string hostId)
    {
        try
        {
            while (true)
            {
                var message = await ReceiveAsync(CancellationToken.None).ConfigureAwait(false);
                var type = Text(message, "type");
                if (type == "event")
                {
                    if (Text(message, "hostId") != hostId) throw new InvalidDataException("事件宿主不匹配。");
                    _ = Text(message, "sessionId");
                    _ = Text(message, "epoch");
                    _ = Text(message, "method");
                    if (message.GetProperty("seq").GetInt64() < 0) throw new InvalidDataException("无效的事件序号。");
                    _ = message.GetProperty("payload");
                    try { EventReceived?.Invoke(message); }
                    catch (Exception) { /* 上层订阅回调异常不能破坏 RPC 收包。 */ }
                    continue;
                }
                var id = Text(message, "id");
                if (id.Length > 128) throw new InvalidDataException("无效的移动请求标识。");
                if (type == "request")
                {
                    ReceivePeerRequest(id, message);
                    continue;
                }
                if (type == "cancel")
                {
                    CancellationTokenSource? source;
                    lock (_gate) _incoming.TryGetValue(id, out source);
                    if (source is not null) _ = CancelIncomingAsync(source);
                    continue;
                }
                if (type is not ("result" or "error")) throw new InvalidDataException("未知的移动消息类型。");
                var error = type == "error" ? Text(message, "error") : null;
                var result = error is null ? message.GetProperty("result") : default;
                lock (_gate)
                {
                    if (!_pending.TryGetValue(id, out var call)) continue; // 已取消的迟到回包。
                    if (error is null)
                    {
                        if (call.Method == "host.overview" && Text(result, "hostId") != hostId)
                            throw new InvalidDataException("响应宿主不匹配。");
                        call.Reply.TrySetResult(result);
                    }
                    else
                    {
                        // 仅将协议错误码传给调用方，避免把宿主返回的任意正文带入日志。
                        var code = error is "unauthorized" or "revoked" or "forbidden" or "busy" or "cancelled"
                            or "conflict" or "not_found" or "unavailable" or "too_large" or "invalid_cursor"
                            or "invalid_request" or "invalid_frame" or "duplicate_id" or "unsupported_method"
                            or "unsupported_version" or "not_negotiated" ? error : "failed";
                        call.Reply.TrySetException(new InvalidOperationException(code));
                    }
                    _pending.Remove(id);
                }
            }
        }
        catch (Exception) { Close(disconnected: true); }
    }

    private void ReceivePeerRequest(string id, JsonElement message)
    {
        // 反向 ID 与正向待答表相互独立。仅在已验证身份的原连接上调用本机 peer。
        var method = Text(message, "method");
        if (_peer is null || !_reverse.Contains(method))
        {
            PeerError(id, "unsupported_method");
            return;
        }
        if ((message.TryGetProperty("phoneHostId", out var phone) && phone.GetString() != _phoneHostId)
            || (message.TryGetProperty("deviceId", out var device) && device.GetString() != _deviceId))
        {
            PeerError(id, "forbidden");
            return;
        }
        if (!message.TryGetProperty("params", out var args) || args.ValueKind != JsonValueKind.Object
            || args.EnumerateObject().Any(p => p.Name is "deviceId" or "phoneHostId" or "hostId" or "targetDeviceId" or "targetHostId"))
        {
            PeerError(id, "invalid_request");
            return;
        }
        CancellationTokenSource source;
        lock (_gate)
        {
            if (_closed) return;
            // 同一连接内不重放已完成的副作用。达到有界去重容量后交由上层另建连接。
            if (_receivedIds.Count >= 65536 || !_receivedIds.Add(id)) throw new InvalidDataException("无效的反向请求标识。");
            if (_incoming.Count >= MaxInFlight)
            {
                PeerError(id, "busy");
                return;
            }
            _incoming.Add(id, source = new CancellationTokenSource());
        }
        _ = DispatchPeerAsync(id, method, args, source);
    }

    private async Task DispatchPeerAsync(string id, string method, JsonElement args, CancellationTokenSource source)
    {
        // 让读循环始终能处理取消和并发的正向回包。
        await Task.Yield();
        try
        {
            string? error = null;
            byte[]? reply = null;
            try
            {
                var peer = _peer!;
                if (peer.HostId != _phoneHostId || !peer.Capabilities.Contains(method, StringComparer.Ordinal))
                    throw new UnauthorizedAccessException();
                source.Token.ThrowIfCancellationRequested();
                var result = await peer.InvokeAsync(method, args, source.Token).ConfigureAwait(false);
                source.Token.ThrowIfCancellationRequested();
                reply = Encode(new { type = "result", id, result });
            }
            catch (OperationCanceledException) { error = "cancelled"; }
            catch (UnauthorizedAccessException) { error = "forbidden"; }
            catch (KeyNotFoundException) { error = "not_found"; }
            catch (InvalidDataException) { error = "too_large"; }
            catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException) { error = "invalid_request"; }
            catch (InvalidOperationException) { error = "conflict"; }
            catch (Exception) { error = "failed"; }
            lock (_gate)
            {
                if (_closed || source.IsCancellationRequested) return;
                if (error is not null) PeerError(id, error);
                else if (!_outgoing.Writer.TryWrite(new(reply!))) throw new IOException("移动发送队列已满。");
            }
        }
        catch (Exception) { Close(disconnected: true); }
        finally
        {
            lock (_gate) _incoming.Remove(id);
            source.Dispose();
        }
    }

    private void PeerError(string id, string error)
    {
        if (!_outgoing.Writer.TryWrite(new(Encode(new { type = "error", id, error }))))
            throw new IOException("移动发送队列已满。");
    }

    private static async Task CancelIncomingAsync(CancellationTokenSource source)
    {
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
    }

    private async Task<JsonElement> ReceiveAsync(CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        while (true)
        {
            var frame = await _socket.ReceiveAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
            if (frame.MessageType == WebSocketMessageType.Close) throw new IOException("宿主关闭连接。");
            if (frame.MessageType != WebSocketMessageType.Text || bytes.Length + frame.Count > MaxBytes)
                throw new InvalidDataException("移动消息必须是 8 MiB 以内的 UTF-8 文本。");
            bytes.Write(_buffer, 0, frame.Count);
            if (frame.EndOfMessage) return Parse(bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
        }
    }

    private static byte[] Request(string id, string method, object parameters) =>
        Encode(new { type = "request", id, method, @params = parameters });

    private static byte[] Encode(object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("移动消息超过 8 MiB。");
        return bytes;
    }

    private static JsonElement Parse(ReadOnlySpan<byte> bytes)
    {
        try { return JsonElement.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false }); }
        catch (JsonException) { throw new InvalidDataException("移动消息不是有效的 JSON。"); }
    }

    private static string Text(JsonElement obj, string name) =>
        obj.GetProperty(name).GetString() is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text)
            ? text : throw new InvalidDataException($"无效字段 {name}。");

    private static string[] Strings(JsonElement obj, string name) =>
        obj.GetProperty(name).EnumerateArray().Select(x => x.GetString() ?? throw new InvalidDataException()).ToArray();

    private static string Bearer(string token) =>
        !string.IsNullOrEmpty(token) && token.All(c => char.IsAsciiLetterOrDigit(c) || "-._~+/=".Contains(c))
            ? token : throw new InvalidDataException("无效的移动凭据。");

    private void Close(bool disconnected = false)
    {
        bool notify;
        CancellationTokenSource[] incoming;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            notify = _capabilities is not null && disconnected;
            _capabilities = null;
            _outgoing.Writer.TryComplete();
            foreach (var call in _pending.Values)
                call.Reply.TrySetException(new IOException("移动连接已断开。"));
            _pending.Clear();
            _receivedIds.Clear();
            incoming = [.. _incoming.Values];
            _incoming.Clear();
        }
        foreach (var source in incoming) _ = CancelIncomingAsync(source);
        _socket.Dispose();
        _transport.Dispose();
        if (notify)
        {
            try { Disconnected?.Invoke(); }
            catch (Exception) { /* 连接已关闭。 */ }
        }
    }

    public ValueTask DisposeAsync()
    {
        Close();
        return new ValueTask(_workers);
    }
}
