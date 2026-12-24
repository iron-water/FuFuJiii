using FuFuJiii.Core.Storage;

namespace FuFuJiii.Core.Sandbox;

public sealed record SandboxLaunchSpec(
    string RootfsPath,
    string WorkspacePath,
    string Cwd,
    IReadOnlyList<string> Argv,
    long TimeoutMs);

public interface ISandboxProcessHandle
{
    BoundedOutput Output { get; }
    Task<(int? ExitCode, bool DrainFailed)> WaitForExitAsync(CancellationToken cancellationToken = default);
    void Cancel();
}

public interface ISandboxProcessRunner
{
    ISandboxProcessHandle Start(SandboxLaunchSpec spec);
}

public interface ISandboxRuntimeInstaller
{
    bool IsDeviceSupported(out string abi, out string? unsupportedReason);
    RuntimeManifest LoadManifest();
    string? FindInstalledRootfs(RuntimeManifest manifest);
    string Install(RuntimeManifest manifest);

    string InstallVerified(RuntimeManifest manifest, Action<string> verify, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = Install(manifest);
        cancellationToken.ThrowIfCancellationRequested();
        verify(root);
        return root;
    }
}

public sealed class SandboxManagerCore : IDisposable
{
    public const int MaxQueued = 4;
    public const int MaxLedgerRecords = 32;
    public const int MaxCancelTombstones = 256;
    public const long QueueTimeoutMs = 60_000;

    private sealed class Record
    {
        public LedgerEntry Entry;
        public bool CancelRequested;
        public bool TimedOut;
        public ISandboxProcessHandle? Handle;

        public Record(LedgerEntry entry) => Entry = entry;

        public LedgerEntry Snapshot() => Handle is null
            ? Entry
            : Entry with { Output = Handle.Output.Snapshot() };
    }

    private readonly string _baseDir;
    private readonly string _workspacesDir;
    private readonly ExecutionLedger _ledger;
    private readonly ISandboxRuntimeInstaller _installer;
    private readonly ISandboxProcessRunner _runner;
    private readonly Func<long> _clock;
    private readonly object _gate = new();
    private readonly Dictionary<ExecutionKey, Record> _records = [];
    private readonly Queue<(ExecutionRequest Request, Record Record, long EnqueuedAtMs)> _queue = new();
    private readonly Queue<ExecutionKey> _tombstoneOrder = new();
    private readonly HashSet<ExecutionKey> _tombstones = [];
    private readonly SemaphoreSlim _workerSignal = new(0);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _workerTask;

    private string _state = "notInstalled";
    private string? _error;
    private string? _rootfsPath;
    private RuntimeManifest? _manifest;
    private bool _ledgerBroken;
    private bool _installing;

    public SandboxManagerCore(
        string baseDir,
        ISandboxRuntimeInstaller installer,
        ISandboxProcessRunner runner,
        Func<long>? clock = null)
    {
        _baseDir = baseDir;
        _workspacesDir = Path.Combine(baseDir, "workspaces");
        _ledger = new ExecutionLedger(Path.Combine(baseDir, "execution-ledger.json"));
        _installer = installer;
        _runner = runner;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        Directory.CreateDirectory(_baseDir);
        Directory.CreateDirectory(_workspacesDir);
        LoadInitialState();
        _workerTask = Task.Run(WorkerLoopAsync);
    }

    private void LoadInitialState()
    {
        try
        {
            foreach (var entry in _ledger.LoadAndMarkInterrupted(_clock()))
                _records[entry.Key] = new Record(entry);
        }
        catch (Exception ex)
        {
            _ledgerBroken = true;
            _state = "error";
            _error = ex is SandboxException se ? se.Code : "ledger_corrupt";
            return;
        }

        if (!_installer.IsDeviceSupported(out _, out var reason))
        {
            _state = "unsupported";
            _error = reason ?? "unsupported_abi";
            return;
        }

        try
        {
            _manifest = _installer.LoadManifest();
            var installed = _installer.FindInstalledRootfs(_manifest);
            if (installed is not null)
            {
                _rootfsPath = installed;
                _state = "installedUnverified";
            }
            else
            {
                _state = "notInstalled";
            }
        }
        catch (Exception ex)
        {
            _state = "error";
            _error = ex is SandboxException se ? se.Code : "invalid_runtime_manifest";
        }
    }

    public SandboxStatus GetStatus()
    {
        var supported = _installer.IsDeviceSupported(out var abi, out var unsupportedReason);
        lock (_gate)
        {
            return new SandboxStatus(
                _state,
                _manifest?.Version,
                abi,
                supported,
                _manifest?.Packages ?? [],
                supported ? _error : unsupportedReason ?? _error);
        }
    }

    public SandboxStatus InstallRuntime(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_installer.IsDeviceSupported(out _, out var unsupportedReason))
            throw new SandboxException(unsupportedReason ?? "unsupported_abi");

        lock (_gate)
        {
            if (_ledgerBroken)
                throw new SandboxException("storage_error");
            if (_installing)
                throw new SandboxException("install_in_progress");
            if (_state == "ready" && _rootfsPath is not null && Directory.Exists(_rootfsPath))
                return GetStatus();
            _installing = true;
            _state = "installing";
            _error = null;
        }

        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            var manifest = _manifest ?? _installer.LoadManifest();
            lock (_gate) _manifest = manifest;
            var rootfs = _installer.InstallVerified(manifest,
                root => RunHealthProbes(root, manifest, lifetime.Token), lifetime.Token);
            lock (_gate)
            {
                _rootfsPath = rootfs;
                _state = "ready";
                _error = null;
            }
            return GetStatus();
        }
        catch (Exception ex)
        {
            var code = ex switch
            {
                SandboxException se => se.Code,
                OperationCanceledException => "install_cancelled",
                _ => "install_failed"
            };
            lock (_gate)
            {
                _rootfsPath = null;
                _state = "error";
                _error = code;
            }
            if (ex is OperationCanceledException or SandboxException) throw;
            throw new SandboxException(code, ex.Message);
        }
        finally
        {
            lock (_gate)
                _installing = false;
        }
    }

    public LedgerEntry StartExecution(
        string sessionId,
        string executionId,
        IReadOnlyList<string> argv,
        string? cwd = ".",
        long timeoutMs = 30_000,
        string? projectId = null)
    {
        var request = ExecutionRequest.Validate(sessionId, executionId, argv, cwd, timeoutMs, projectId);
        var identity = request.Identity();

        lock (_gate)
        {
            if (_ledgerBroken)
                throw new SandboxException("storage_error");

            if (_records.TryGetValue(request.Key, out var existing))
            {
                if (!string.Equals(existing.Entry.Identity, identity, StringComparison.Ordinal))
                    throw new SandboxException("execution_id_conflict");
                return existing.Snapshot();
            }

            if (_tombstones.Contains(request.Key))
            {
                var cancelled = new LedgerEntry(
                    request.Key, identity, "cancelled", null, new OutputSnapshot("", 0, false),
                    null, _clock(), "complete", "cancelled_before_start");
                TrimLocked();
                var rec = new Record(cancelled) { CancelRequested = true };
                _records[request.Key] = rec;
                PersistLocked();
                return cancelled;
            }

            if (_state != "ready" || _rootfsPath is null)
                throw new SandboxException("runtime_not_ready");
            if (_queue.Count >= MaxQueued)
                throw new SandboxException("sandbox_busy");

            _ = ResolveWorkspace(request.ProjectId, request.Cwd);

            TrimLocked();
            var entry = new LedgerEntry(
                request.Key, identity, "queued", null, new OutputSnapshot("", 0, false),
                null, null, "pending", null);
            var record = new Record(entry);
            _records[request.Key] = record;
            PersistLocked();
            _queue.Enqueue((request, record, _clock()));
            _workerSignal.Release();
            return entry;
        }
    }

    public LedgerEntry GetExecution(string sessionId, string executionId)
    {
        if (!FuFuJiiiText.IsCanonicalUuid(sessionId) || !FuFuJiiiText.IsCanonicalUuid(executionId))
            throw new SandboxException("invalid_execution_id");
        var key = new ExecutionKey(sessionId, executionId);
        lock (_gate)
        {
            if (_records.TryGetValue(key, out var rec))
                return rec.Snapshot();
            throw new SandboxException("execution_not_found");
        }
    }

    public LedgerEntry CancelExecution(string sessionId, string executionId)
    {
        if (!FuFuJiiiText.IsCanonicalUuid(sessionId) || !FuFuJiiiText.IsCanonicalUuid(executionId))
            throw new SandboxException("invalid_execution_id");
        var key = new ExecutionKey(sessionId, executionId);
        ISandboxProcessHandle? handleToCancel = null;
        LedgerEntry snapshot;
        lock (_gate)
        {
            RecordTombstoneLocked(key);
            if (!_records.TryGetValue(key, out var rec))
            {
                return new LedgerEntry(
                    key, "", "cancelled", null, new OutputSnapshot("", 0, false),
                    null, _clock(), "complete", "cancelled_before_start");
            }

            rec.CancelRequested = true;
            if (rec.Entry.State == "queued")
            {
                rec.Entry = rec.Entry with
                {
                    State = "cancelled",
                    FinishedAtMs = _clock(),
                    Cleanup = "complete",
                };
                PersistBestEffortLocked();
            }
            else if (!rec.Entry.IsTerminal)
            {
                handleToCancel = rec.Handle;
            }
            snapshot = rec.Snapshot();
        }
        handleToCancel?.Cancel();
        return snapshot;
    }

    public void CancelSession(string sessionId)
    {
        if (!FuFuJiiiText.IsCanonicalUuid(sessionId))
            return;
        List<ExecutionKey> keys;
        lock (_gate)
        {
            keys = _records.Keys.Where(k => string.Equals(k.SessionId, sessionId, StringComparison.Ordinal)).ToList();
        }
        foreach (var key in keys)
            CancelExecution(key.SessionId, key.ExecutionId);
    }

    private async Task WorkerLoopAsync()
    {
        while (!_disposeCts.IsCancellationRequested)
        {
            try
            {
                await _workerSignal.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            (ExecutionRequest Request, Record Record, long EnqueuedAtMs) item;
            lock (_gate)
            {
                if (_queue.Count == 0)
                    continue;
                item = _queue.Dequeue();
            }
            await ExecuteOneAsync(item.Request, item.Record, item.EnqueuedAtMs).ConfigureAwait(false);
        }
    }

    private async Task ExecuteOneAsync(ExecutionRequest request, Record record, long enqueuedAtMs)
    {
        string rootfs;
        string workspace;
        lock (_gate)
        {
            if (record.Entry.IsTerminal)
                return;
            if (record.CancelRequested)
            {
                FinishBeforeSpawnLocked(record, "cancelled", null);
                return;
            }
            if (_clock() - enqueuedAtMs > QueueTimeoutMs)
            {
                FinishBeforeSpawnLocked(record, "timedOut", "queue_timeout");
                return;
            }
            if (_state != "ready" || _rootfsPath is null)
            {
                FinishBeforeSpawnLocked(record, "failed", "runtime_not_ready");
                return;
            }
            rootfs = _rootfsPath;
            try
            {
                workspace = ResolveWorkspace(request.ProjectId, request.Cwd);
            }
            catch (SandboxException ex)
            {
                FinishBeforeSpawnLocked(record, "failed", ex.Code);
                return;
            }
        }

        ISandboxProcessHandle handle;
        try
        {
            handle = _runner.Start(new SandboxLaunchSpec(rootfs, workspace, request.Cwd, request.Argv, request.TimeoutMs));
        }
        catch (Exception ex)
        {
            lock (_gate)
                FinishBeforeSpawnLocked(record, "failed", ex is SandboxException se ? se.Code : "spawn_failed");
            return;
        }

        var cancelImmediately = false;
        lock (_gate)
        {
            record.Handle = handle;
            record.Entry = record.Entry with
            {
                State = "running",
                StartedAtMs = _clock(),
                Cleanup = "running",
            };
            PersistBestEffortLocked();
            cancelImmediately = record.CancelRequested;
        }
        if (cancelImmediately)
            handle.Cancel();

        using var timeoutCts = new CancellationTokenSource();
        var timerTask = Task.Delay(TimeSpan.FromMilliseconds(request.TimeoutMs), timeoutCts.Token)
            .ContinueWith(_ =>
            {
                ISandboxProcessHandle? toCancel = null;
                lock (_gate)
                {
                    if (!record.Entry.IsTerminal && !record.CancelRequested)
                    {
                        record.TimedOut = true;
                        toCancel = record.Handle;
                    }
                }
                toCancel?.Cancel();
            }, TaskContinuationOptions.OnlyOnRanToCompletion);

        int? exitCode = null;
        var drainFailed = false;
        try
        {
            (exitCode, drainFailed) = await handle.WaitForExitAsync(_disposeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            handle.Cancel();
        }
        catch
        {
            exitCode = null;
            drainFailed = true;
        }
        finally
        {
            timeoutCts.Cancel();
            try { await timerTask.ConfigureAwait(false); } catch { }
        }

        lock (_gate)
        {
            var output = handle.Output.Snapshot();
            var finalState = record.CancelRequested ? "cancelled"
                : record.TimedOut ? "timedOut"
                : exitCode is null ? "unknown"
                : "exited";
            var failure = exitCode is null ? "runner_wait_failed"
                : drainFailed ? "output_drain_failed"
                : null;

            record.Entry = record.Entry with
            {
                State = finalState,
                ExitCode = exitCode,
                Output = output,
                FinishedAtMs = _clock(),
                Cleanup = "unknown",
                Error = failure,
            };
            record.Handle = null;
            if (exitCode is null && !record.CancelRequested && !record.TimedOut)
            {
                _state = "error";
                _error = "runner_wait_failed";
                _rootfsPath = null;
            }
            PersistBestEffortLocked();
        }
    }

    private void RunHealthProbes(string rootfs, RuntimeManifest manifest, CancellationToken ct)
    {
        ProbeOne(rootfs, ["/bin/sh", "-c", "printf FUFUJIII"], "FUFUJIII", ct);
        if (manifest.SchemaVersion == 2)
        {
            ProbeOne(rootfs, ["/usr/bin/python3", "-c",
                "import os,ssl,sys; assert os.confstr('CS_GNU_LIBC_VERSION').startswith('glibc '); print(sys.version_info.major,end='')"], "3", ct);
            ProbeOne(rootfs, ["/usr/bin/git", "--version"], "git version ", ct, prefix: true);
        }
        else
            ProbeOne(rootfs, ["/usr/bin/python3", "-c", "import sys; print(f'{sys.version_info[0]}.{sys.version_info[1]}', end='')"], "3.12", ct);
    }

    private void ProbeOne(string rootfs, IReadOnlyList<string> argv, string expected, CancellationToken ct, bool prefix = false)
    {
        ct.ThrowIfCancellationRequested();
        var healthDir = Path.Combine(_baseDir, "health-workspace");
        Directory.CreateDirectory(healthDir);
        var handle = _runner.Start(new SandboxLaunchSpec(rootfs, healthDir, ".", argv, 20_000));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var reg = cts.Token.Register(handle.Cancel);
        var (code, drainFailed) = handle.WaitForExitAsync().GetAwaiter().GetResult();
        var output = handle.Output.Snapshot();
        ct.ThrowIfCancellationRequested();
        var matches = prefix ? output.Text.StartsWith(expected, StringComparison.Ordinal) &&
            Version.TryParse(output.Text[expected.Length..].Trim(), out _) : output.Text == expected;
        if (cts.IsCancellationRequested || code != 0 || drainFailed || output.Truncated || !matches)
            throw new SandboxException("runtime_health_failed", $"运行时探针失败（{argv[0]}，退出码 {code}）。");
    }

    public string GetWorkspaceRoot(string projectId) => ResolveWorkspace(projectId, ".");

    private string ResolveWorkspace(string projectId, string cwd)
    {
        if (!FuFuJiiiText.IsCanonicalUuid(projectId) ||
            (File.GetAttributes(_workspacesDir) & FileAttributes.ReparsePoint) != 0)
            throw new SandboxException("invalid_workspace");
        var wsRoot = Path.GetFullPath(Path.Combine(_workspacesDir, projectId));
        var workspacesFull = Path.GetFullPath(_workspacesDir);
        if (!wsRoot.StartsWith(workspacesFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new SandboxException("invalid_workspace");
        Directory.CreateDirectory(wsRoot);
        if ((File.GetAttributes(wsRoot) & FileAttributes.ReparsePoint) != 0)
            throw new SandboxException("invalid_workspace");

        if (cwd == ".")
            return wsRoot;

        var current = wsRoot;
        foreach (var part in cwd.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (!Directory.Exists(current))
                throw new SandboxException("invalid_cwd");
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new SandboxException("invalid_cwd");
        }
        var canonical = Path.GetFullPath(current);
        if (!canonical.StartsWith(wsRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new SandboxException("invalid_cwd");
        return wsRoot;
    }

    private void FinishBeforeSpawnLocked(Record record, string terminal, string? failure)
    {
        record.Entry = record.Entry with
        {
            State = terminal,
            Error = failure,
            FinishedAtMs = _clock(),
            Cleanup = "complete",
        };
        PersistBestEffortLocked();
    }

    private void RecordTombstoneLocked(ExecutionKey key)
    {
        if (!_tombstones.Add(key))
            return;
        _tombstoneOrder.Enqueue(key);
        while (_tombstoneOrder.Count > MaxCancelTombstones)
            _tombstones.Remove(_tombstoneOrder.Dequeue());
    }

    private void TrimLocked()
    {
        while (_records.Count >= MaxLedgerRecords)
        {
            var victim = _records.FirstOrDefault(static kv => kv.Value.Entry.IsTerminal);
            if (victim.Key is null)
                throw new SandboxException("ledger_full");
            _records.Remove(victim.Key);
        }
    }

    private void PersistLocked()
    {
        try
        {
            _ledger.Save(_records.Values.Select(static r => r.Snapshot()));
        }
        catch (Exception ex)
        {
            _ledgerBroken = true;
            _error = "storage_error";
            throw new SandboxException("storage_error", ex.Message);
        }
    }

    private void PersistBestEffortLocked()
    {
        try
        {
            PersistLocked();
        }
        catch
        {
            _state = "error";
        }
    }

    public void Dispose()
    {
        _disposeCts.Cancel();
        try { _workerTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _disposeCts.Dispose();
        _workerSignal.Dispose();
    }
}
