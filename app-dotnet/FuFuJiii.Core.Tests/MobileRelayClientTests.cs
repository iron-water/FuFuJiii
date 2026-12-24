using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuJiii.Core.Remote;
using Xunit;

namespace FuFuJiii.Core.Tests;

public sealed class MobileRelayClientTests
{
    private const string Protocol = "fufucode.mobile.v1";
    private static readonly string[] Methods = ["host.overview", "workspace.list", "session.snapshot", "session.subscribe",
        "session.unsubscribe", "session.send", "session.stop", "session.respond", "session.events", "session.asset"];

    [Theory]
    [InlineData("http://192.168.0.1:8192")]
    [InlineData("http://localhost.example.test")]
    [InlineData("http://localhost.")]
    [InlineData("http://127.1")]
    [InlineData("http://0x7f000001")]
    [InlineData("http://2130706433")]
    [InlineData("http://127.0.0.2")]
    [InlineData("http://[0:0:0:0:0:0:0:1]")]
    [InlineData("http://[::1%255]:1234")]
    [InlineData("http://[::ffff:127.0.0.1]")]
    [InlineData("https://user@relay.example.test")]
    [InlineData("https://relay.example.test/?q=v")]
    [InlineData("https://relay.example.test/#fragment")]
    [InlineData("https://relay.example.test/api/mobile")]
    [InlineData("wss://relay.example.test")]
    public async Task PairAndConnectRejectUnsafeEndpointsBeforeIo(string endpoint)
    {
        var ct = new CancellationToken(true);
        await Assert.ThrowsAsync<ArgumentException>(() => MobileRelayClient.PairAsync(endpoint, "001234", "test", ct));
        await using var client = new MobileRelayClient();
        await Assert.ThrowsAsync<ArgumentException>(() => client.ConnectAsync(Credentials(endpoint), ct));
    }

    [Theory]
    [InlineData("https://relay.example.test:443")]
    [InlineData("http://localhost")]
    [InlineData("http://127.0.0.1:80/")]
    [InlineData("http://[::1]:8080")]
    public async Task ApprovedOriginsReachCancellationCheck(string endpoint)
    {
        var ct = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MobileRelayClient.PairAsync(endpoint, "001234", "test", ct));
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("１２３４５６")]
    [InlineData("1234567")]
    [InlineData("123a56")]
    public async Task OnlySixAsciiDigitsCanPair(string code) =>
        await Assert.ThrowsAsync<ArgumentException>(() =>
            MobileRelayClient.PairAsync("http://localhost", code, "test", new CancellationToken(true)));

    [Fact]
    public async Task PairPostsOnlyCodeAndLabelAndRedactsCredentials()
    {
        using var server = new Loopback();
        var pairing = MobileRelayClient.PairAsync(server.Endpoint + "/", "001234", "test", server.Ct);
        using var tcp = await server.AcceptAsync("POST /api/mobile/pair HTTP/1.1");
        Assert.False(server.Headers.ContainsKey("Authorization"));
        Assert.False(server.Headers.ContainsKey("Cookie"));
        Assert.False(server.Headers.ContainsKey("Origin"));
        Assert.False(server.Headers.ContainsKey("Transfer-Encoding"));
        Assert.Equal(Encoding.UTF8.GetByteCount(server.Body.GetRawText()), int.Parse(server.Headers["Content-Length"]));
        Assert.Equal("001234", server.Body.GetProperty("code").GetString());
        Assert.Equal("test", server.Body.GetProperty("label").GetString());
        Assert.Equal(2, server.Body.EnumerateObject().Count());
        const string json = """{"ok":true,"hostId":"pc","deviceId":"test-device","token":"test-token","scopes":["read"]}""";
        await server.ReplyAsync(tcp, $"200 OK\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\n\r\n{json}");
        var credentials = await pairing;
        Assert.Equal(server.Endpoint, credentials.Endpoint);
        Assert.Equal("pc", credentials.HostId);
        Assert.Equal("test-device", credentials.DeviceId);
        Assert.Equal("test-token", credentials.Token);
        Assert.Equal("read", Assert.Single(credentials.Scopes));
        Assert.DoesNotContain(credentials.Token, credentials.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DoesNotFollowPairOrUpgradeRedirects(bool upgrade)
    {
        using var server = new Loopback();
        using var redirect = new Loopback();
        await using var client = new MobileRelayClient();
        Task attempt = upgrade ? client.ConnectAsync(Credentials(server.Endpoint), server.Ct)
            : MobileRelayClient.PairAsync(server.Endpoint, "123456", "test", server.Ct);
        using var tcp = await server.AcceptAsync(upgrade ? "GET /api/mobile HTTP/1.1" : "POST /api/mobile/pair HTTP/1.1");
        await server.ReplyAsync(tcp, $"307 Temporary Redirect\r\nLocation: {redirect.Endpoint}/next\r\nContent-Length: 0\r\n\r\n");
        var error = await Record.ExceptionAsync(() => attempt.WaitAsync(server.Ct));
        Assert.False(redirect.Pending);
        if (upgrade) Assert.IsAssignableFrom<WebSocketException>(error);
        else Assert.Equal(HttpStatusCode.TemporaryRedirect, Assert.IsType<HttpRequestException>(error).StatusCode);
    }

    [Theory]
    [InlineData("401 Unauthorized")]
    [InlineData("403 Forbidden")]
    public async Task RejectedTokenStopsAutomaticReconnection(string status)
    {
        using var server = new Loopback();
        await using var client = new MobileRelayClient();
        var connecting = client.ConnectAsync(Credentials(server.Endpoint), server.Ct);
        using var tcp = await server.AcceptAsync("GET /api/mobile HTTP/1.1");
        await server.ReplyAsync(tcp, $"{status}\r\nContent-Length: 0\r\n\r\n");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connecting);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task WebSocketWithoutSelectedSubprotocolCannotStartHello()
    {
        using var server = new Loopback();
        await using var client = new MobileRelayClient();
        var connecting = client.ConnectAsync(Credentials(server.Endpoint), server.Ct);
        using var ws = await server.UpgradeAsync(selectProtocol: false);
        await Assert.ThrowsAsync<InvalidDataException>(() => connecting);
        Assert.False(client.IsConnected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public async Task MethodsRequireBothNegotiatedCapabilityAndPairedScope(int minor)
    {
        using var server = new Loopback();
        await using var client = new MobileRelayClient();
        var paired = Credentials(server.Endpoint) with { Scopes = ["read", "control", "export"] };
        var connecting = client.ConnectAsync(paired, server.Ct);
        using var ws = await server.UpgradeAsync();
        var hello = await server.ReadAsync(ws);
        await server.SendAsync(ws, new { type = "result", id = Id(hello), result = new { major = 1, minor,
            hostId = "pc", deviceId = "test-device", scopes = new[] { "read", "control", "approve" },
            capabilities = new[] { "workspace.list", "session.send", "session.asset", "session.respond", "future.method" } } });
        await connecting;
        Assert.True(client.Supports("workspace.list"));
        Assert.True(client.Supports("session.send"));
        Assert.False(client.Supports("session.stop"));
        Assert.False(client.Supports("session.asset"));
        Assert.False(client.Supports("session.respond"));
        Assert.False(client.Supports("future.method"));
    }

    [Theory]
    [InlineData("major")]
    [InlineData("minor")]
    [InlineData("hostId")]
    [InlineData("deviceId")]
    [InlineData("scopes")]
    [InlineData("capabilities")]
    [InlineData("negativeMinor")]
    [InlineData("nullMinor")]
    public async Task RequiresExplicitHelloFieldsAndNonnegativeMinor(string invalid)
    {
        using var server = new Loopback();
        await using var client = new MobileRelayClient();
        var connecting = client.ConnectAsync(Credentials(server.Endpoint), server.Ct);
        using var ws = await server.UpgradeAsync();
        var hello = await server.ReadAsync(ws);
        var result = new Dictionary<string, object?>
        {
            ["major"] = 1, ["minor"] = 0, ["hostId"] = "pc", ["deviceId"] = "test-device",
            ["scopes"] = new[] { "read" }, ["capabilities"] = Methods,
        };
        if (invalid == "negativeMinor") result["minor"] = -1;
        else if (invalid == "nullMinor") result["minor"] = null;
        else Assert.True(result.Remove(invalid));
        await server.SendAsync(ws, new { type = "result", id = Id(hello), result });
        await Assert.ThrowsAsync<InvalidDataException>(() => connecting);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task CancellingHelloClosesTheSingleUseClient()
    {
        using var server = new Loopback();
        await using var client = new MobileRelayClient();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(server.Ct);
        var connecting = client.ConnectAsync(Credentials(server.Endpoint), cancel.Token);
        using var ws = await server.UpgradeAsync();
        await server.ReadAsync(ws);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.False(client.IsConnected);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(Credentials(server.Endpoint), server.Ct));
    }

    [Fact]
    public async Task MultiplexesOutOfOrderResultsFragmentedEventsAndReverseRejection()
    {
        using var server = new Loopback();
        await using var client = new MobileRelayClient();
        var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.EventReceived += message => received.TrySetResult(message);
        using var ws = await server.ConnectAsync(client);
        Assert.True(client.IsConnected);
        Assert.True(client.Supports("workspace.list"));
        Assert.False(client.Supports("session.send"));
        Assert.False(client.Supports("session.respond"));
        Assert.False(client.Supports("session.asset"));
        Assert.False(client.Supports("future.method"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CallAsync("session.send", new { }, server.Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(Credentials(server.Endpoint), server.Ct));

        var first = client.CallAsync("host.overview", new { }, server.Ct);
        var second = client.CallAsync("session.snapshot", new { sessionId = "s" }, server.Ct);
        var a = await server.ReadAsync(ws);
        var b = await server.ReadAsync(ws);
        Assert.Equal("host.overview", a.GetProperty("method").GetString());
        Assert.Equal("s", b.GetProperty("params").GetProperty("sessionId").GetString());
        Assert.NotEqual(Id(a), Id(b));
        await server.SendAsync(ws, new { type = "request", id = Id(a), method = "session.send", @params = new { } });
        var rejection = await server.ReadAsync(ws);
        Assert.Equal("error", rejection.GetProperty("type").GetString());
        Assert.Equal(Id(a), Id(rejection));
        Assert.Equal("unsupported_method", rejection.GetProperty("error").GetString());
        await server.SendAsync(ws, new { type = "result", id = Id(b), result = new { snapshot = 2 } });
        Assert.Equal(2, (await second).GetProperty("snapshot").GetInt32());
        Assert.False(first.IsCompleted);
        await server.SendAsync(ws, new { type = "event", hostId = "pc", sessionId = "s", epoch = "e", seq = 8,
            method = "session.changed", payload = new { text = "变更" } }, fragment: true);
        var evt = await received.Task.WaitAsync(server.Ct);
        Assert.Equal(8, evt.GetProperty("seq").GetInt32());
        Assert.Equal("变更", evt.GetProperty("payload").GetProperty("text").GetString());
        await server.SendAsync(ws, new { type = "result", id = Id(a), result = new { hostId = "pc" } });
        Assert.Equal("pc", (await first).GetProperty("hostId").GetString());
        Assert.Equal("s", evt.GetProperty("sessionId").GetString());
        Assert.False(server.Pending);
    }

    [Fact]
    public async Task ConcurrentCallsKeepTheirIdsAndEnforceTheHostLimit()
    {
        using var server = new Loopback();
        await using var client = new MobileRelayClient();
        using var ws = await server.ConnectAsync(client);
        var calls = Enumerable.Range(0, 16).Select(index => Task.Run(() =>
            client.CallAsync("session.snapshot", new { sessionId = $"s{index}" }, server.Ct))).ToArray();
        var requests = new List<JsonElement>();
        for (var i = 0; i < calls.Length; i++) requests.Add(await server.ReadAsync(ws));
        var busy = await Assert.ThrowsAsync<InvalidOperationException>(() => client.CallAsync("workspace.list", new { }, server.Ct));
        Assert.Equal("busy", busy.Message);
        foreach (var request in requests.AsEnumerable().Reverse())
            await server.SendAsync(ws, new { type = "result", id = Id(request), result = request.GetProperty("params") });
        var results = await Task.WhenAll(calls);
        for (var i = 0; i < results.Length; i++) Assert.Equal($"s{i}", results[i].GetProperty("sessionId").GetString());
    }

    [Fact]
    public async Task CancelIsPerRequestAndLateRepliesDoNotAffectOtherCalls()
    {
        using var server = new Loopback();
        await using var client = new MobileRelayClient();
        using var ws = await server.ConnectAsync(client);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(server.Ct);
        var call = client.CallAsync("host.overview", new { }, cancel.Token);
        var request = await server.ReadAsync(ws);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        var cancellation = await server.ReadAsync(ws);
        Assert.Equal("cancel", cancellation.GetProperty("type").GetString());
        Assert.Equal(Id(request), Id(cancellation));
        await server.SendAsync(ws, new { type = "result", id = Id(request), result = new { } });
        var other = client.CallAsync("workspace.list", new { }, server.Ct);
        var next = await server.ReadAsync(ws);
        await server.SendAsync(ws, new { type = "error", id = Id(next), error = "forbidden" });
        Assert.Equal("forbidden", (await Assert.ThrowsAsync<InvalidOperationException>(() => other)).Message);
        Assert.True(client.IsConnected);
    }

    [Theory]
    [InlineData("unauthorized", "unauthorized")]
    [InlineData("revoked", "revoked")]
    [InlineData("internal_private_details", "failed")]
    [InlineData("Authorization: Bearer test-token", "failed")]
    public async Task OnlyKnownErrorCodesReachCallers(string error, string expected)
    {
        using var server = new Loopback();
        await using var client = new MobileRelayClient();
        using var ws = await server.ConnectAsync(client);
        var call = client.CallAsync("workspace.list", new { }, server.Ct);
        var next = await server.ReadAsync(ws);
        await server.SendAsync(ws, new { type = "error", id = Id(next), error });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => call);
        Assert.Equal(expected, failure.Message);
        Assert.Null(failure.InnerException);
    }

    [Theory]
    [InlineData("wrong", "test-device", "read", 1)]
    [InlineData("pc", "wrong", "read", 1)]
    [InlineData("pc", "test-device", "control", 1)]
    [InlineData("pc", "test-device", "read", 2)]
    public async Task InvalidHelloNeverPublishesCapabilities(string hostId, string deviceId, string scope, int major)
    {
        using var server = new Loopback();
        await using var client = new MobileRelayClient();
        var connecting = client.ConnectAsync(Credentials(server.Endpoint), server.Ct);
        using var ws = await server.UpgradeAsync();
        var hello = await server.ReadAsync(ws);
        Assert.False(client.IsConnected);
        await server.SendAsync(ws, new { type = "result", id = Id(hello),
            result = new { major, minor = 0, hostId, deviceId, scopes = new[] { scope }, capabilities = Methods } });
        await Assert.ThrowsAsync<InvalidDataException>(() => connecting);
        Assert.False(client.Supports("host.overview"));
    }

    [Theory]
    [InlineData("dropped")]
    [InlineData("binary")]
    [InlineData("wrongHost")]
    [InlineData("foreignOverview")]
    [InlineData("tooLarge")]
    public async Task BadConnectionFailsAllPendingCallsOnce(string failure)
    {
        using var server = new Loopback();
        await using var client = new MobileRelayClient();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int notifications = 0, events = 0;
        client.Disconnected += () => { Interlocked.Increment(ref notifications); stopped.TrySetResult(); };
        client.EventReceived += _ => Interlocked.Increment(ref events);
        using var ws = await server.ConnectAsync(client);
        var a = client.CallAsync("host.overview", new { }, server.Ct);
        var b = client.CallAsync("workspace.list", new { }, server.Ct);
        var overview = await server.ReadAsync(ws);
        await server.ReadAsync(ws);
        switch (failure)
        {
            case "dropped": ws.Abort(); break;
            case "binary": await ws.SendAsync(new byte[] { 1 }, WebSocketMessageType.Binary, true, server.Ct); break;
            case "foreignOverview":
                await server.SendAsync(ws, new { type = "result", id = Id(overview), result = new { hostId = "other" } });
                break;
            case "wrongHost":
                await server.SendAsync(ws, new { type = "event", hostId = "other", sessionId = "s", epoch = "e",
                    seq = 1, method = "session.changed", payload = new { } });
                break;
            case "tooLarge":
                var fragment = new byte[64 * 1024];
                Array.Fill(fragment, (byte)' ');
                for (int i = 0; i < 128; i++)
                    await ws.SendAsync(fragment, WebSocketMessageType.Text, false, server.Ct);
                await ws.SendAsync(new byte[] { 32 }, WebSocketMessageType.Text, false, server.Ct);
                break;
        }
        await stopped.Task.WaitAsync(server.Ct);
        await Assert.ThrowsAsync<IOException>(() => a);
        await Assert.ThrowsAsync<IOException>(() => b);
        Assert.False(client.IsConnected);
        Assert.False(client.Supports("workspace.list"));
        await client.DisposeAsync();
        Assert.Equal(1, notifications);
        Assert.Equal(0, events);
    }

    [Fact]
    public async Task RejectsOversizeOutgoingWithoutLosingConnectionAndDisposeSettlesPending()
    {
        using var server = new Loopback();
        await using var client = new MobileRelayClient();
        using var ws = await server.ConnectAsync(client);
        var text = new string('a', 8 * 1024 * 1024);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.CallAsync("session.snapshot", new { text }, server.Ct));
        var pending = client.CallAsync("workspace.list", new { }, server.Ct);
        Assert.Equal("workspace.list", (await server.ReadAsync(ws)).GetProperty("method").GetString());
        await client.DisposeAsync();
        await Assert.ThrowsAsync<IOException>(() => pending);
    }

    private sealed class StoredPairing(RelayCredentials credentials) : IRemoteCredentialStore
    {
        public string? Forgotten { get; private set; }
        public IEnumerable<(string HostId, string? Label, RelayCredentials? Credentials)> ReadAll()
        {
            yield return (credentials.HostId, "desktop", credentials);
        }
        public void Save(string label, RelayCredentials value) => throw new NotSupportedException();
        public void Forget(string hostId) => Forgotten = hostId;
    }

    private static async Task<WebSocket> StartControllerAsync(Loopback server, RemoteHostController controller,
        params string[] capabilities)
    {
        await controller.InitializeAsync();
        var socket = await server.UpgradeAsync();
        var hello = await server.ReadAsync(socket);
        Assert.Equal("hello", hello.GetProperty("method").GetString());
        await server.SendAsync(socket, new { type = "result", id = Id(hello), result = new
        {
            major = 1, minor = 0, hostId = "pc", deviceId = "test-device",
            scopes = new[] { "read", "control", "approve" }, capabilities
        }});
        return socket;
    }

    private static async Task AnswerSnapshotAsync(Loopback server, WebSocket socket, string sessionId)
    {
        var request = await server.ReadAsync(socket);
        Assert.Equal("session.snapshot", request.GetProperty("method").GetString());
        Assert.Equal(sessionId, request.GetProperty("params").GetProperty("sessionId").GetString());
        await server.SendAsync(socket, new { type = "result", id = Id(request), result = new
        {
            session = new { id = sessionId }, epoch = "v1", seq = 7, pendingUi = Array.Empty<object>()
        }});
    }

    [Fact]
    public async Task FailedSelectionKeepsPreviousSessionAndOldUiCannotActAfterReopen()
    {
        using var server = new Loopback();
        var store = new StoredPairing(Credentials(server.Endpoint));
        using var controller = new RemoteHostController(store, () => Environment.TickCount64);
        using var socket = await StartControllerAsync(server, controller,
            "session.snapshot", "session.send", "session.stop", "session.respond");
        async Task<RemoteTarget> OpenAsync(string id)
        {
            var opening = controller.SelectAsync("pc", id);
            await AnswerSnapshotAsync(server, socket, id);
            await opening.WaitAsync(server.Ct);
            return Assert.IsType<RemoteTarget>(controller.Target);
        }
        var first = await OpenAsync("a");
        var missing = controller.SelectAsync("pc", "missing");
        var request = await server.ReadAsync(socket);
        Assert.Equal("missing", request.GetProperty("params").GetProperty("sessionId").GetString());
        await server.SendAsync(socket, new { type = "error", id = Id(request), error = "not_found" });
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => missing.WaitAsync(server.Ct));
        Assert.Same(first, controller.Target);
        Assert.NotNull(controller.SnapshotFor(first));
        await OpenAsync("b");
        var reopened = await OpenAsync("a");
        Assert.NotSame(first, reopened);
        Assert.Null(controller.SnapshotFor(first));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => controller.SendAsync(first, "stale"));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => controller.StopAsync(first));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => controller.RespondAsync(first, "same-id", "approve"));
        var value = "  " + new string('x', 182) + "  ";
        var response = controller.RespondAsync(reopened, "same-id", "value", value);
        var current = await server.ReadAsync(socket);
        Assert.Equal("session.respond", current.GetProperty("method").GetString());
        Assert.Equal(value, current.GetProperty("params").GetProperty("value").GetString());
        await server.SendAsync(socket, new { type = "result", id = Id(current), result = new { ok = true, accepted = true } });
        await response.WaitAsync(server.Ct);
        await controller.ForgetAsync("pc");
        Assert.Equal("pc", store.Forgotten);
        Assert.Empty(controller.Hosts);
        Assert.Null(controller.Target);
        Assert.Null(controller.SnapshotFor(reopened));
    }

    [Fact]
    public async Task SubscriptionSwitchUsesServerReplacementAndLeaveDoesNotWaitForOfflinePeer()
    {
        using var server = new Loopback();
        using var controller = new RemoteHostController(new StoredPairing(Credentials(server.Endpoint)), () => Environment.TickCount64);
        using var socket = await StartControllerAsync(server, controller,
            "session.snapshot", "session.subscribe", "session.unsubscribe");
        foreach (var id in new[] { "a", "b" })
        {
            var opening = controller.SelectAsync("pc", id);
            await AnswerSnapshotAsync(server, socket, id);
            var subscribe = await server.ReadAsync(socket);
            Assert.Equal("session.subscribe", subscribe.GetProperty("method").GetString());
            Assert.Equal(7, subscribe.GetProperty("params").GetProperty("after").GetInt64());
            await server.SendAsync(socket, new { type = "result", id = Id(subscribe), result = new { epoch = "v1", seq = 8, resync = true } });
            await opening.WaitAsync(server.Ct);
            Assert.Equal(id, controller.Target?.SessionId);
            await AnswerSnapshotAsync(server, socket, id);
        }
        var leaving = controller.LeaveAsync();
        var unsubscribe = await server.ReadAsync(socket);
        Assert.Equal("session.unsubscribe", unsubscribe.GetProperty("method").GetString());
        Assert.Equal("b", unsubscribe.GetProperty("params").GetProperty("sessionId").GetString());
        await leaving.WaitAsync(server.Ct);
        Assert.Null(controller.Target);
        await server.SendAsync(socket, new { type = "result", id = Id(unsubscribe), result = new { ok = true } });
    }

    private static RelayCredentials Credentials(string endpoint) =>
        new(endpoint, "pc", "test-device", "test-token", ["read", "control", "export", "approve"]);

    private static string Id(JsonElement request) => request.GetProperty("id").GetString()!;

    // 仅绑定 IPv4 回环临时端口，直接核对 HTTP 头，无需 URL ACL 或外部宿主。
    private sealed class Loopback : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(5));
        public CancellationToken Ct => _timeout.Token;
        public bool Pending => _listener.Pending();
        public string Endpoint => $"http://{_listener.LocalEndpoint}";
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public JsonElement Body { get; private set; }

        public Loopback() => _listener.Start();

        public async Task<TcpClient> AcceptAsync(string startLine)
        {
            var tcp = await _listener.AcceptTcpClientAsync(Ct);
            using var reader = new StreamReader(tcp.GetStream(), Encoding.ASCII, leaveOpen: true);
            Assert.Equal(startLine, await reader.ReadLineAsync(Ct));
            while (await reader.ReadLineAsync(Ct) is { Length: > 0 } line)
            {
                var parts = line.Split(':', 2);
                Headers.Add(parts[0], parts[1].Trim());
            }
            if (Headers.TryGetValue("Content-Length", out var length) && length != "0")
            {
                var body = new char[int.Parse(length)];
                Assert.Equal(body.Length, await reader.ReadBlockAsync(body.AsMemory(), Ct));
                Body = JsonElement.Parse(body);
            }
            return tcp;
        }

        public ValueTask ReplyAsync(TcpClient tcp, string text) =>
            tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 " + text), Ct);

        public async Task<WebSocket> UpgradeAsync(bool selectProtocol = true)
        {
            var tcp = await AcceptAsync("GET /api/mobile HTTP/1.1");
            Assert.Equal("Bearer test-token", Headers["Authorization"]);
            Assert.Equal(Protocol, Headers["Sec-WebSocket-Protocol"]);
            Assert.False(Headers.ContainsKey("Origin"));
            Assert.False(Headers.ContainsKey("Cookie"));
            var key = Headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key)));
            var selected = selectProtocol ? $"Sec-WebSocket-Protocol: {Protocol}\r\n" : string.Empty;
            await ReplyAsync(tcp, "101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n{selected}\r\n");
            return WebSocket.CreateFromStream(tcp.GetStream(), true, selectProtocol ? Protocol : null, Timeout.InfiniteTimeSpan);
        }

        public async Task<WebSocket> ConnectAsync(MobileRelayClient client)
        {
            var connecting = client.ConnectAsync(Credentials(Endpoint), Ct);
            var ws = await UpgradeAsync();
            var hello = await ReadAsync(ws);
            Assert.Equal("request", hello.GetProperty("type").GetString());
            Assert.Equal("hello", hello.GetProperty("method").GetString());
            var args = hello.GetProperty("params");
            Assert.Equal(1, args.GetProperty("major").GetInt32());
            Assert.Equal(0, args.GetProperty("minor").GetInt32());
            Assert.Equal(Methods.Order(), args.GetProperty("capabilities").EnumerateArray().Select(x => x.GetString()).Order());
            await SendAsync(ws, new { type = "result", id = Id(hello), result = new { major = 1, minor = 0,
                hostId = "pc", deviceId = "test-device", scopes = new[] { "read" }, capabilities = Methods.Append("future.method") } });
            await connecting;
            return ws;
        }

        public async Task<JsonElement> ReadAsync(WebSocket ws)
        {
            var buffer = new byte[4096];
            int length = 0;
            while (true)
            {
                var frame = await ws.ReceiveAsync(buffer.AsMemory(length), Ct);
                Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
                length += frame.Count;
                if (frame.EndOfMessage) return JsonElement.Parse(buffer.AsSpan(0, length));
                Assert.True(length < buffer.Length);
            }
        }

        public async Task SendAsync(WebSocket ws, object message, bool fragment = false)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
            if (fragment) await ws.SendAsync(bytes.AsMemory(0, 7), WebSocketMessageType.Text, false, Ct);
            await ws.SendAsync(bytes.AsMemory(fragment ? 7 : 0), WebSocketMessageType.Text, true, Ct);
        }

        public void Dispose()
        {
            _listener.Stop();
            _timeout.Dispose();
        }
    }
}
