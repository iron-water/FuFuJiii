using System.Net;
using System.Text;
using System.Text.Json;
using Android.Content;
using Java.Lang;

namespace FuFuJiii.Android.Device;

internal sealed record TailscaleStatus(string State, string? DnsName, string[] Addresses, Uri? LoginUri)
{
    public bool Connected => State == "Running";
}

internal sealed class AndroidTailscaleNode(Context context) : IDisposable
{
    private const string Launcher = "libfufujiii_tailscale_exec.so";
    private readonly object _gate = new();
    private Helper? _helper;
    private bool _disposed;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { CloseHelper(); }
            catch (System.Exception) { global::Android.Util.Log.Warn("NetworkNode", "helper cleanup failed"); }
        }
    }

    public bool Available => context.ApplicationInfo?.NativeLibraryDir is { } dir
        && File.Exists(Path.Combine(dir, Launcher));

    public Task<TailscaleStatus> ReadAsync() => Task.Run(() =>
    {
        lock (_gate)
            return ReadLocked();
    });

    public Task<TailscaleStatus> StartAsync(string authKey) => Task.Run(() =>
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!Available)
                throw new InvalidOperationException("此版本未包含 Tailscale 运行库。");
            if (_helper is { Alive: true })
                return ReadLocked();
            if (authKey.Any(char.IsControl) || Encoding.UTF8.GetByteCount(authKey) > 4096)
                throw new ArgumentException("Tailscale 授权密钥格式无效。");

            CloseHelper();
            var dir = Path.Combine(context.NoBackupFilesDir!.AbsolutePath, "tailscale");
            Directory.CreateDirectory(dir);
            var nativeDir = context.ApplicationInfo!.NativeLibraryDir!;
            var builder = new ProcessBuilder(Path.Combine(nativeDir, Launcher), dir);
            var process = builder.Start() ?? throw new IOException("无法启动 Tailscale 节点进程。");
            _helper = new Helper(process);
            Exchange(authKey);
            return ReadLocked();
        }
    });

    public Task<TailscaleStatus> StopAsync() => Task.Run(() =>
    {
        lock (_gate)
        {
            try
            {
                if (_helper is { Alive: true })
                    Exchange("quit");
            }
            finally
            {
                CloseHelper();
            }
            return ReadLocked();
        }
    });

    public Task<IWebProxy> CreateModelProxyAsync() => Task.Run<IWebProxy>(() =>
    {
        lock (_gate)
        {
            if (!ReadLocked().Connected)
                throw new InvalidOperationException("请先在「设置 › 网络 › Tailscale」连接节点。");

            var value = Exchange("proxy");
            var address = ReadString(value, "address");
            var credential = ReadString(value, "credential");
            if (!Uri.TryCreate($"socks5://{address}", UriKind.Absolute, out var endpoint)
                || !endpoint.IsLoopback || endpoint.Port <= 0 || string.IsNullOrEmpty(credential))
                throw new InvalidOperationException("Tailscale 返回了无效的本机代理配置。");
            return new WebProxy(endpoint) { Credentials = new NetworkCredential("tsnet", credential) };
        }
    });

    private TailscaleStatus ReadLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_helper is null)
            return new TailscaleStatus("Off", null, [], null);

        var root = Exchange("status");
        var state = ReadString(root, "BackendState") ?? "Unknown";
        var dns = root.TryGetProperty("Self", out var self) && self.ValueKind == JsonValueKind.Object
            ? ReadString(self, "DNSName")?.TrimEnd('.')
            : null;
        var addresses = root.TryGetProperty("TailscaleIPs", out var ips) && ips.ValueKind == JsonValueKind.Array
            ? ips.EnumerateArray().Select(ip => ip.GetString()!).ToArray()
            : [];
        Uri? login = null;
        if (Uri.TryCreate(ReadString(root, "AuthURL"), UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
            && uri.IdnHost == "login.tailscale.com" && state == "NeedsLogin")
            login = uri;

        return new TailscaleStatus(state, dns, addresses, login);
    }

    private JsonElement Exchange(string request)
    {
        try
        {
            var response = _helper!.Request(request);
            using var json = JsonDocument.Parse(response);
            if (json.RootElement.TryGetProperty("code", out var code) && code.GetInt32() != 0)
            {
                var stage = code.GetInt32() switch { 1 => "start", 2 => "status", 3 => "proxy", 4 => "close", _ => "protocol" };
                global::Android.Util.Log.Warn("NetworkNode", $"helper failed at {stage}");
                throw new InvalidOperationException($"Tailscale 操作失败（{stage}）。");
            }
            return json.RootElement.Clone();
        }
        catch (System.Exception ex)
        {
            global::Android.Util.Log.Warn("NetworkNode", ex is TimeoutException ? "helper timed out" : "helper RPC failed");
            CloseHelper();
            throw;
        }
    }

    private void CloseHelper()
    {
        var helper = _helper;
        _helper = null;
        helper?.Dispose();
    }

    private static string? ReadString(JsonElement value, string key) =>
        value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private sealed class Helper : IDisposable
    {
        private readonly Process _process;
        private readonly StreamWriter _input;
        private readonly StreamReader _output;

        public Helper(Process process)
        {
            _process = process;
            _ = DrainDiagnosticsAsync(process.ErrorStream!);
            _input = new StreamWriter(process.OutputStream!, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            _output = new StreamReader(process.InputStream!, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        }

        private static async Task DrainDiagnosticsAsync(Stream stderr)
        {
            // Native output may include authentication links, node identifiers or private addresses.
            try
            {
                using var reader = new StreamReader(stderr);
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    if (line is "tsnet: starting" or "tsnet: ready" or "tsnet: login required" or "tsnet: closed")
                        global::Android.Util.Log.Info("NetworkNode", line);
            }
            catch (System.Exception) { /* Process shutdown closes the pipe. */ }
        }

        public bool Alive => _process.IsAlive;

        public string Request(string input)
        {
            _input.WriteLine(input);
            return _output.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(25)).GetAwaiter().GetResult()
                ?? throw new IOException("Tailscale 节点进程已退出。");
        }

        public void Dispose()
        {
            if (Alive)
                _process.DestroyForcibly();
            _input.Dispose();
            _output.Dispose();
            _process.Dispose();
        }
    }
}
