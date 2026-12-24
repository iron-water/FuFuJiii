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

internal sealed class AndroidTailscaleNode(Context context)
{
    private const string Launcher = "libfufujiii_tailscale_exec.so";
    private readonly object _gate = new();
    private Helper? _helper;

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
            && uri.Scheme == Uri.UriSchemeHttps && uri.IdnHost == "login.tailscale.com")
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
                throw new InvalidOperationException($"Tailscale 操作失败（{code.GetInt32()}）。");
            return json.RootElement.Clone();
        }
        catch
        {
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
            _input = new StreamWriter(process.OutputStream!, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            _output = new StreamReader(process.InputStream!, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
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
