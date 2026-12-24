using System.Text;
using System.Text.Json;
using FuFuJiii.Core.Storage;

namespace FuFuJiii.Core.Sandbox;

public sealed record OutputSnapshot(string Text, long DroppedBytes, bool Truncated);

/// <summary>
/// Keeps bounded head + tail raw bytes (65536 total by default) and decodes safely to UTF-8
/// without splitting multi-byte sequences when truncating.
/// </summary>
public sealed class BoundedOutput
{
    public const int DefaultMaxBytes = 65_536;
    private const string TruncationMarker = "\n...[truncated]...\n";

    private readonly int _headCap;
    private readonly int _tailCap;
    private readonly List<byte> _head = [];
    private readonly byte[] _tailRing;
    private int _tailWrite;
    private int _tailCount;
    private long _droppedBytes;
    private bool _truncated;
    private readonly object _gate = new();

    public BoundedOutput(int maxBytes = DefaultMaxBytes)
    {
        if (maxBytes < 64)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _headCap = maxBytes / 2;
        _tailCap = maxBytes - _headCap;
        _tailRing = new byte[_tailCap];
    }

    public void Append(byte[] buffer, int count) => Append(buffer.AsSpan(0, count));

    public void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return;
        lock (_gate)
        {
            var offset = 0;
            if (_head.Count < _headCap)
            {
                var take = Math.Min(_headCap - _head.Count, data.Length);
                for (var i = 0; i < take; i++)
                    _head.Add(data[i]);
                offset += take;
            }

            for (var i = offset; i < data.Length; i++)
            {
                if (_tailCount == _tailCap)
                {
                    _truncated = true;
                    _droppedBytes++;
                }
                else
                {
                    _tailCount++;
                }
                _tailRing[_tailWrite] = data[i];
                _tailWrite = (_tailWrite + 1) % _tailCap;
            }
        }
    }

    public OutputSnapshot Snapshot()
    {
        lock (_gate)
        {
            if (!_truncated)
            {
                var combined = new byte[_head.Count + _tailCount];
                _head.CopyTo(combined, 0);
                CopyTailTo(combined.AsSpan(_head.Count));
                return new OutputSnapshot(DecodeUtf8Lenient(combined), 0, false);
            }

            var headBytes = TrimTrailingIncompleteUtf8(_head.ToArray());
            var tailRaw = new byte[_tailCount];
            CopyTailTo(tailRaw);
            var tailBytes = TrimLeadingContinuationBytes(tailRaw);
            var text = DecodeUtf8Lenient(headBytes) + TruncationMarker + DecodeUtf8Lenient(tailBytes);
            return new OutputSnapshot(text, _droppedBytes, true);
        }
    }

    private void CopyTailTo(Span<byte> dest)
    {
        if (_tailCount == 0)
            return;
        var start = (_tailWrite - _tailCount + _tailCap) % _tailCap;
        var first = Math.Min(_tailCount, _tailCap - start);
        _tailRing.AsSpan(start, first).CopyTo(dest);
        if (first < _tailCount)
            _tailRing.AsSpan(0, _tailCount - first).CopyTo(dest[first..]);
    }

    private static ReadOnlySpan<byte> TrimTrailingIncompleteUtf8(byte[] data)
    {
        var len = data.Length;
        var back = 0;
        while (len > 0 && back < 4 && (data[len - 1] & 0b1100_0000) == 0b1000_0000)
        {
            len--;
            back++;
        }
        if (len > 0)
        {
            var lead = data[len - 1];
            var expected = (lead & 0b1000_0000) == 0 ? 1
                : (lead & 0b1110_0000) == 0b1100_0000 ? 2
                : (lead & 0b1111_0000) == 0b1110_0000 ? 3
                : (lead & 0b1111_1000) == 0b1111_0000 ? 4
                : 1;
            if (back + 1 < expected)
                len--;
            else
                len = data.Length;
        }
        return data.AsSpan(0, len);
    }

    private static ReadOnlySpan<byte> TrimLeadingContinuationBytes(byte[] data)
    {
        var start = 0;
        while (start < data.Length && (data[start] & 0b1100_0000) == 0b1000_0000)
            start++;
        return data.AsSpan(start);
    }

    private static string DecodeUtf8Lenient(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return string.Empty;
        return Encoding.UTF8.GetString(data);
    }
}

public sealed record ExecutionKey(string SessionId, string ExecutionId);

public sealed record ExecutionRequest(
    ExecutionKey Key,
    IReadOnlyList<string> Argv,
    string Cwd,
    long TimeoutMs)
{
    public const int MaxArgvItems = 64;
    public const int MaxArgvTotalBytes = 16_384;
    public const long MinTimeoutMs = 1_000;
    public const long MaxTimeoutMs = 300_000;

    public string ProjectId { get; private init; } = Key.SessionId;

    public string Identity() => ProjectId == Key.SessionId
        ? FuFuJiiiJson.Canonical(new { argv = Argv, cwd = Cwd, timeoutMs = TimeoutMs })
        : FuFuJiiiJson.Canonical(new { argv = Argv, cwd = Cwd, timeoutMs = TimeoutMs, projectId = ProjectId });

    public static ExecutionRequest Validate(
        string sessionId,
        string executionId,
        IReadOnlyList<string> argv,
        string? cwd,
        long timeoutMs,
        string? projectId = null)
    {
        if (projectId is not null && !FuFuJiiiText.IsCanonicalUuid(projectId))
            throw new SandboxException("invalid_workspace");
        if (!FuFuJiiiText.IsCanonicalUuid(sessionId) || !FuFuJiiiText.IsCanonicalUuid(executionId))
            throw new SandboxException("invalid_execution_id");
        if (argv.Count is 0 or > MaxArgvItems)
            throw new SandboxException("invalid_argv");

        var totalBytes = 0;
        foreach (var arg in argv)
        {
            if (arg is null || arg.Contains('\0') || !FuFuJiiiText.IsValidUnicode(arg))
                throw new SandboxException("invalid_argv");
            totalBytes += Encoding.UTF8.GetByteCount(arg);
            if (totalBytes > MaxArgvTotalBytes)
                throw new SandboxException("invalid_argv");
        }
        if (argv[0].Length == 0)
            throw new SandboxException("invalid_argv");

        var cleanCwd = NormalizeCwd(cwd ?? ".");
        if (timeoutMs is < MinTimeoutMs or > MaxTimeoutMs)
            throw new SandboxException("invalid_timeout");

        return new ExecutionRequest(new ExecutionKey(sessionId, executionId), argv.ToList(), cleanCwd, timeoutMs)
        {
            ProjectId = projectId ?? sessionId,
        };
    }

    public static string NormalizeCwd(string raw)
    {
        if (string.IsNullOrEmpty(raw) || raw == ".")
            return ".";
        if (raw.StartsWith('/') || raw.Contains('\\') || raw.Contains('\0') || raw.Contains(':') || raw.Length > 256)
            throw new SandboxException("invalid_cwd");
        var parts = raw.Split('/');
        var clean = new List<string>();
        foreach (var part in parts)
        {
            if (part is "" or ".")
                continue;
            if (part == ".." || part.Any(static c => c < 0x20 || c == 0x7f))
                throw new SandboxException("invalid_cwd");
            clean.Add(part);
        }
        return clean.Count == 0 ? "." : string.Join('/', clean);
    }
}

public sealed record LedgerEntry(
    ExecutionKey Key,
    string Identity,
    string State,
    int? ExitCode,
    OutputSnapshot Output,
    long? StartedAtMs,
    long? FinishedAtMs,
    string Cleanup,
    string? Error)
{
    public static readonly HashSet<string> TerminalStates =
        ["exited", "timedOut", "cancelled", "interrupted", "failed", "unknown"];

    public bool IsTerminal => TerminalStates.Contains(State);

    public Dictionary<string, object?> ToReceiptMap() => new(StringComparer.Ordinal)
    {
        ["executionId"] = Key.ExecutionId,
        ["state"] = State,
        ["exitCode"] = ExitCode,
        ["output"] = Output.Text,
        ["droppedBytes"] = Output.DroppedBytes,
        ["truncated"] = Output.Truncated,
        ["startedAtMs"] = StartedAtMs,
        ["finishedAtMs"] = FinishedAtMs,
        ["cleanup"] = Cleanup,
        ["error"] = Error,
    };
}

public sealed record SandboxStatus(
    string State,
    string? RuntimeVersion,
    string Abi,
    bool Supported,
    IReadOnlyList<string> Packages,
    string? Error)
{
    public Dictionary<string, object?> ToMap() => new(StringComparer.Ordinal)
    {
        ["state"] = State,
        ["runtimeVersion"] = RuntimeVersion,
        ["abi"] = Abi,
        ["supported"] = Supported,
        ["packages"] = Packages,
        ["error"] = Error,
    };
}

public sealed class ExecutionLedger
{
    public const long MaxLedgerBytes = 16L * 1024 * 1024;
    private readonly string _filePath;

    public ExecutionLedger(string filePath) => _filePath = filePath;

    public List<LedgerEntry> LoadAndMarkInterrupted(long nowMs)
    {
        if (!File.Exists(_filePath))
            return [];

        var info = new FileInfo(_filePath);
        if (info.Length > MaxLedgerBytes)
            throw new SandboxException("ledger_corrupt");

        var text = File.ReadAllText(_filePath, Encoding.UTF8);
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("schemaVersion", out var sv) || sv.GetInt32() != 1 ||
            !root.TryGetProperty("records", out var recordsEl) || recordsEl.ValueKind != JsonValueKind.Array)
        {
            throw new SandboxException("ledger_corrupt");
        }

        var result = new List<LedgerEntry>();
        var dirty = false;
        foreach (var item in recordsEl.EnumerateArray())
        {
            var sessionId = item.GetProperty("sessionId").GetString() ?? throw new SandboxException("ledger_corrupt");
            var executionId = item.GetProperty("executionId").GetString() ?? throw new SandboxException("ledger_corrupt");
            var identity = item.GetProperty("identity").GetString() ?? string.Empty;
            var state = item.GetProperty("state").GetString() ?? throw new SandboxException("ledger_corrupt");
            int? exitCode = item.TryGetProperty("exitCode", out var ec) && ec.ValueKind == JsonValueKind.Number ? ec.GetInt32() : null;
            var outText = item.TryGetProperty("output", out var ot) && ot.ValueKind == JsonValueKind.String ? ot.GetString() ?? "" : "";
            var dropped = item.TryGetProperty("droppedBytes", out var db) && db.ValueKind == JsonValueKind.Number ? db.GetInt64() : 0;
            var truncated = item.TryGetProperty("truncated", out var tr) && tr.ValueKind == JsonValueKind.True;
            long? started = item.TryGetProperty("startedAtMs", out var st) && st.ValueKind == JsonValueKind.Number ? st.GetInt64() : null;
            long? finished = item.TryGetProperty("finishedAtMs", out var fn) && fn.ValueKind == JsonValueKind.Number ? fn.GetInt64() : null;
            var cleanup = item.TryGetProperty("cleanup", out var cl) && cl.ValueKind == JsonValueKind.String ? cl.GetString() ?? "unknown" : "unknown";
            string? error = item.TryGetProperty("error", out var er) && er.ValueKind == JsonValueKind.String ? er.GetString() : null;

            if (!LedgerEntry.TerminalStates.Contains(state))
            {
                state = "interrupted";
                finished ??= nowMs;
                cleanup = "unknown";
                error ??= "host_restarted";
                dirty = true;
            }

            result.Add(new LedgerEntry(
                new ExecutionKey(sessionId, executionId),
                identity,
                state,
                exitCode,
                new OutputSnapshot(outText, dropped, truncated),
                started,
                finished,
                cleanup,
                error));
        }

        if (dirty)
            Save(result);
        return result;
    }

    public void Save(IEnumerable<LedgerEntry> entries)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var records = entries.Select(static e =>
        {
            var map = e.ToReceiptMap();
            map["sessionId"] = e.Key.SessionId;
            map["identity"] = e.Identity;
            return map;
        }).ToList();

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["schemaVersion"] = 1,
            ["records"] = records,
        };
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, FuFuJiiiJson.Compact));
        if (bytes.Length > MaxLedgerBytes)
            throw new SandboxException("ledger_too_large");

        var staging = _filePath + ".new";
        try
        {
            using (var fs = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(staging, _filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw new SandboxException("storage_error", ex.Message);
        }
        finally
        {
            if (File.Exists(staging))
                File.Delete(staging);
        }
    }
}
