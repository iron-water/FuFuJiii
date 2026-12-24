using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuJiii.Core.Remote;
using Xunit;

namespace FuFuJiii.Core.Tests;

public sealed class MobilePeerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoReverseGrantWithoutBothOffers(bool offer)
    {
        var peer = new Peer();
        await using var client = new MobileRelayClient(offer ? peer : null);
        using var wire = new Wire();
        await wire.OpenAsync(client);
        Assert.Equal(offer, wire.Offer.TryGetProperty("phoneHostId", out _));
        Assert.Equal(offer, wire.Offer.TryGetProperty("reverseCapabilities", out _));
        await wire.AcceptAsync(legacy: true);
        Assert.False(client.SupportsReverse("session.send"));
        await wire.RequestAsync("a", "session.send");
        Assert.Equal("unsupported_method", (await wire.ReadAsync()).GetProperty("error").GetString());
        Assert.Equal(0, peer.Calls);
        Assert.True(client.Supports("host.overview"));
    }

    [Theory]
    [InlineData("early")]
    [InlineData("wrong-host")]
    public async Task InvalidHandshakeCannotReachPeer(string mode)
    {
        var peer = new Peer();
        await using var client = new MobileRelayClient(peer);
        using var wire = new Wire();
        await wire.OpenAsync(client);
        if (mode == "early")
        {
            await wire.RequestAsync("pre", "session.send");
            await Assert.ThrowsAsync<InvalidDataException>(() => wire.Connected);
        }
        else await Assert.ThrowsAsync<InvalidDataException>(() => wire.AcceptAsync(phone: "different"));
        Assert.False(client.IsConnected);
        Assert.Equal(0, peer.Calls);
    }

    [Fact]
    public async Task IndependentGrantsAndDirectionSpecificIdsShareOneSocket()
    {
        var peer = new Peer();
        await using var client = new MobileRelayClient(peer);
        using var wire = new Wire();
        await wire.OpenAsync(client);
        Assert.Equal("phone", wire.Offer.GetProperty("phoneHostId").GetString());
        Assert.DoesNotContain("session.respond", wire.Offer.GetProperty("reverseCapabilities").EnumerateArray().Select(x => x.GetString()));
        await wire.AcceptAsync();
        Assert.False(client.Supports("session.send"));
        Assert.True(client.SupportsReverse("session.send"));
        Assert.False(client.SupportsReverse("session.stop"));
        Assert.False(client.SupportsReverse("session.respond"));
        var forward = client.CallAsync("host.overview", new { }, wire.Ct);
        var id = (await wire.ReadAsync()).GetProperty("id").GetString()!;
        await wire.RequestAsync(id, "session.send", new { sessionId = "s", text = "hi" });
        var reverse = await wire.ReadAsync();
        Assert.Equal(id, reverse.GetProperty("id").GetString());
        Assert.Equal("hi", reverse.GetProperty("result").GetProperty("text").GetString());
        Assert.False(forward.IsCompleted);
        await wire.SendAsync(new { type = "result", id, result = new { hostId = "pc" } });
        Assert.Equal("pc", (await forward).GetProperty("hostId").GetString());
        await wire.RequestAsync("no-grant", "session.stop");
        await wire.RequestAsync("not-allowed", "session.respond");
        await wire.RequestAsync("wrong-device", "session.send", device: "someone-else");
        await wire.RequestAsync("wrong-phone", "session.send", phone: "another");
        await wire.RequestAsync("route", "tool.invoke", new { targetDeviceId = "other" });
        await wire.RequestAsync("not-offered", "session.asset");
        foreach (var expected in new[] { "unsupported_method", "unsupported_method", "forbidden", "forbidden", "invalid_request", "unsupported_method" })
            Assert.Equal(expected, (await wire.ReadAsync()).GetProperty("error").GetString());
        Assert.Equal(1, peer.Calls);
        peer.Capabilities = [];
        await wire.RequestAsync("revoked", "session.send");
        Assert.Equal("forbidden", (await wire.ReadAsync()).GetProperty("error").GetString());
        Assert.Equal(1, peer.Calls);
    }

    [Fact]
    public async Task SlowPeerCannotBlockForwardReplyOrCancellationAndDoesNotLeakExceptions()
    {
        var peer = new Peer();
        await using var client = new MobileRelayClient(peer);
        using var wire = new Wire();
        await wire.OpenAsync(client);
        await wire.AcceptAsync();
        await wire.RequestAsync("slow", "tool.invoke", new { wait = true });
        await peer.Started.Task.WaitAsync(wire.Ct);
        var forward = client.CallAsync("host.overview", new { }, wire.Ct);
        var id = (await wire.ReadAsync()).GetProperty("id").GetString();
        await wire.SendAsync(new { type = "result", id, result = new { hostId = "pc" } });
        await forward;
        await wire.SendAsync(new { type = "cancel", id = "slow" });
        await peer.Cancelled.Task.WaitAsync(wire.Ct);
        await wire.RequestAsync("throws", "tool.invoke", new { fail = true });
        var error = await wire.ReadAsync();
        Assert.Equal("throws", error.GetProperty("id").GetString());
        Assert.Equal("failed", error.GetProperty("error").GetString());
        Assert.DoesNotContain("private", error.GetRawText());
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task BoundedDispatchAndDisconnectCancelOutstandingWork()
    {
        var peer = new Peer();
        await using var client = new MobileRelayClient(peer);
        using var wire = new Wire();
        await wire.OpenAsync(client);
        await wire.AcceptAsync();
        for (var i = 0; i < 17; i++) await wire.RequestAsync($"r{i}", "tool.invoke", new { wait = true });
        var busy = await wire.ReadAsync();
        Assert.Equal("r16", busy.GetProperty("id").GetString());
        Assert.Equal("busy", busy.GetProperty("error").GetString());
        await peer.Started.Task.WaitAsync(wire.Ct);
        await client.DisposeAsync();
        Assert.False(client.SupportsReverse("tool.invoke"));
        await peer.Cancelled.Task.WaitAsync(wire.Ct);
        Assert.InRange(peer.Calls, 1, 16);
    }

    [Fact]
    public async Task DuplicateRequestNeverReplaysACommand()
    {
        var peer = new Peer();
        await using var client = new MobileRelayClient(peer);
        using var wire = new Wire();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += () => closed.TrySetResult();
        await wire.OpenAsync(client);
        await wire.AcceptAsync();
        await wire.RequestAsync("once", "session.send");
        Assert.Equal("result", (await wire.ReadAsync()).GetProperty("type").GetString());
        await wire.RequestAsync("once", "session.send");
        await closed.Task.WaitAsync(wire.Ct);
        Assert.Equal(1, peer.Calls);
    }

    private sealed class Peer : IMobilePeer
    {
        public string HostId => "phone";
        public IReadOnlyList<string> Capabilities { get; set; } = ["session.send", "session.stop", "session.respond", "tool.invoke"];
        public int Calls;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<object> InvokeAsync(string method, JsonElement parameters, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (parameters.TryGetProperty("fail", out _)) throw new Exception("private error");
            if (parameters.TryGetProperty("wait", out _))
            {
                Started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { Cancelled.TrySetResult(); }
            }
            return parameters; // 故意在取消后仍返回，验证迟到结果不会发回。
        }
    }

    private sealed class Wire : IDisposable
    {
        private const string Protocol = "fufucode.mobile.v1";
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(5));
        private TcpClient? _connection;
        private WebSocket _ws = null!;
        private string _helloId = null!;
        public CancellationToken Ct => _timeout.Token;
        public JsonElement Offer { get; private set; }
        public Task Connected { get; private set; } = null!;

        public async Task OpenAsync(MobileRelayClient client)
        {
            _listener.Start();
            Connected = client.ConnectAsync(new($"http://{_listener.LocalEndpoint}", "pc", "device", "test-token", ["read"]), Ct);
            _connection = await _listener.AcceptTcpClientAsync(Ct);
            var stream = _connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            Assert.Equal("GET /api/mobile HTTP/1.1", await reader.ReadLineAsync(Ct));
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadLineAsync(Ct) is { Length: > 0 } header)
            {
                var parts = header.Split(':', 2);
                headers.Add(parts[0], parts[1].Trim());
            }
            Assert.Equal(Protocol, headers["Sec-WebSocket-Protocol"]);
            Assert.Equal("Bearer test-token", headers["Authorization"]);
            var key = headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key)));
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\nSec-WebSocket-Protocol: {Protocol}\r\n\r\n"), Ct);
            _ws = WebSocket.CreateFromStream(stream, true, Protocol, Timeout.InfiniteTimeSpan);
            var hello = await ReadAsync();
            _helloId = hello.GetProperty("id").GetString()!;
            Offer = hello.GetProperty("params");
        }

        public async Task AcceptAsync(bool legacy = false, string phone = "phone")
        {
            var result = new Dictionary<string, object> { ["major"] = 1, ["minor"] = 0, ["hostId"] = "pc",
                ["deviceId"] = "device", ["scopes"] = new[] { "read" }, ["capabilities"] = new[] { "host.overview" } };
            if (!legacy)
            {
                result["phoneHostId"] = phone;
                result["reverseCapabilities"] = new[] { "session.send", "session.respond", "session.asset", "tool.invoke" };
            }
            await SendAsync(new { type = "result", id = _helloId, result });
            await Connected;
        }

        public ValueTask RequestAsync(string id, string method, object? args = null, string device = "device", string phone = "phone") =>
            SendAsync(new { type = "request", id, method, @params = args ?? new { }, deviceId = device, phoneHostId = phone });

        public ValueTask SendAsync(object value) =>
            _ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value).AsMemory(), WebSocketMessageType.Text, true, Ct);

        public async Task<JsonElement> ReadAsync()
        {
            var buffer = new byte[4096];
            int length = 0;
            do
            {
                var frame = await _ws.ReceiveAsync(buffer.AsMemory(length), Ct);
                Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
                length += frame.Count;
                if (frame.EndOfMessage) return JsonElement.Parse(buffer.AsSpan(0, length));
            } while (length < buffer.Length);
            throw new InvalidDataException();
        }

        public void Dispose()
        {
            _ws?.Dispose();
            _connection?.Dispose();
            _listener.Stop();
            _timeout.Dispose();
        }
    }
}
