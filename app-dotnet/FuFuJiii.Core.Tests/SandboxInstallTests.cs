using System.Text;
using System.Text.Json;
using FuFuJiii.Core.Sandbox;
using Xunit;

namespace FuFuJiii.Core.Tests;

/// <summary>
/// 定向覆盖安装链路的公共契约：
/// 1) ISandboxRuntimeInstaller.InstallVerified 默认实现（旧版 v1 安装器 fallback 与取消语义）；
/// 2) SandboxManagerCore.InstallRuntime(CancellationToken) 的发布时机、取消传到底、失败后可重试；
/// 3) 公共 SandboxManagerCore.GetWorkspaceRoot(string) 的越界/非法 UUID/symlink 拒绝与重启复用。
/// 清单一律读取仓库真实已有的 v1 清单 shared/sandbox/assets/sandbox/runtime.json，不预设 v2 结构。
/// </summary>
public sealed class SandboxInstallTests
{
    // ---------------------------------------------------------------- 默认接口方法（旧版 v1 安装器 fallback）

    [Fact]
    public void InstallVerified_DefaultV1Fallback_RunsInstallThenVerify_AndPropagatesVerifyFailure()
    {
        var temp = Directory.CreateTempSubdirectory("sandbox-install-");
        try
        {
            var manifest = LoadRealV1Manifest();
            var rootfs = Path.Combine(temp.FullName, "rootfs");
            var installer = new LegacyV1Installer(manifest, rootfs);
            ISandboxRuntimeInstaller legacy = installer;

            string? verified = null;
            var returned = legacy.InstallVerified(
                manifest,
                root =>
                {
                    verified = root;
                    installer.Events.Add("verify");
                },
                CancellationToken.None);

            Assert.Equal(rootfs, returned);
            Assert.Equal(rootfs, verified);
            Assert.Equal(new[] { "install", "verify" }, installer.Events);
            Assert.Equal(1, installer.InstallCalls);

            // verify（探针）失败必须原样抛给调用方，且不会被默认实现吞掉
            var failure = Assert.Throws<SandboxException>(() => legacy.InstallVerified(
                manifest,
                _ => throw new SandboxException("runtime_health_failed"),
                CancellationToken.None));
            Assert.Equal("runtime_health_failed", failure.Code);
            Assert.Equal(2, installer.InstallCalls);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void InstallVerified_DefaultV1Fallback_CancellationStopsBeforeInstallAndBeforeVerify()
    {
        var temp = Directory.CreateTempSubdirectory("sandbox-install-");
        try
        {
            var manifest = LoadRealV1Manifest();
            var rootfs = Path.Combine(temp.FullName, "rootfs");
            var installer = new LegacyV1Installer(manifest, rootfs);
            ISandboxRuntimeInstaller legacy = installer;

            using (var preCanceled = new CancellationTokenSource())
            {
                preCanceled.Cancel();
                var verifyCalls = 0;
                Assert.ThrowsAny<OperationCanceledException>(() =>
                    legacy.InstallVerified(manifest, _ => verifyCalls++, preCanceled.Token));
                Assert.Equal(0, installer.InstallCalls);   // 已取消的令牌先于 Install 生效
                Assert.Equal(0, verifyCalls);
            }

            using (var midInstall = new CancellationTokenSource())
            {
                installer.OnInstalled = midInstall.Cancel;
                var verifyCalls = 0;
                Assert.ThrowsAny<OperationCanceledException>(() =>
                    legacy.InstallVerified(manifest, _ => verifyCalls++, midInstall.Token));
                Assert.Equal(1, installer.InstallCalls);   // Install 已完成
                Assert.Equal(0, verifyCalls);              // 但 verify 不再执行
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    // ---------------------------------------------------------------- InstallRuntime 发布时机

    [Fact]
    public void InstallRuntime_WithV1Installer_RunsProbesAfterInstall_BeforePublishingReady()
    {
        var temp = Directory.CreateTempSubdirectory("sandbox-install-");
        try
        {
            var manifest = LoadRealV1Manifest();
            var rootfs = Path.Combine(temp.FullName, "rootfs");
            var installer = new LegacyV1Installer(manifest, rootfs);
            var runner = new FakeRunner();
            using var manager = new SandboxManagerCore(temp.FullName, installer, runner);

            var duringProbe = new List<(string Argv, string Rootfs, string State, int InstallCalls)>();
            runner.OnStart = spec => duringProbe.Add((
                string.Join(" ", spec.Argv),
                spec.RootfsPath,
                manager.GetStatus().State,
                installer.InstallCalls));

            var status = manager.InstallRuntime();

            Assert.Equal("ready", status.State);
            Assert.Equal(manifest.Version, status.RuntimeVersion);
            Assert.Equal("arm64-v8a", status.Abi);
            Assert.True(status.Supported);
            Assert.Null(status.Error);
            Assert.Equal(1, installer.LoadManifestCalls);   // 复用构造期已加载的清单
            Assert.Equal(1, installer.InstallCalls);
            Assert.Equal(2, duringProbe.Count);
            Assert.All(duringProbe, probe =>
            {
                Assert.Equal("installing", probe.State);    // 探针期间尚未发布 ready
                Assert.Equal(rootfs, probe.Rootfs);
                Assert.Equal(1, probe.InstallCalls);        // 探针发生在 Install 之后
            });
            Assert.Contains(duringProbe, probe => probe.Argv == "/bin/sh -c printf FUFUJIII");
            Assert.Contains(duringProbe, probe =>
                probe.Argv.StartsWith("/usr/bin/python3 ", StringComparison.Ordinal));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void InstallRuntime_ProbeFailure_DoesNotPublishReady_AndRetryCanRecover()
    {
        var temp = Directory.CreateTempSubdirectory("sandbox-install-");
        try
        {
            var manifest = LoadRealV1Manifest();
            var rootfs = Path.Combine(temp.FullName, "rootfs");
            var installer = new LegacyV1Installer(manifest, rootfs);
            var runner = new FakeRunner { BrokenPythonProbe = true };
            using var manager = new SandboxManagerCore(temp.FullName, installer, runner);

            var failure = Assert.Throws<SandboxException>(() => manager.InstallRuntime());
            Assert.Equal("runtime_health_failed", failure.Code);

            var failed = manager.GetStatus();
            Assert.Equal("error", failed.State);
            Assert.Equal("runtime_health_failed", failed.Error);

            // 探针未通过 = 不得发布 ready：执行入口必须仍被 runtime_not_ready 挡住
            var notReady = Assert.Throws<SandboxException>(() => manager.StartExecution(
                Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), ["pwd"], ".", 5000));
            Assert.Equal("runtime_not_ready", notReady.Code);

            runner.BrokenPythonProbe = false;
            var status = manager.InstallRuntime();
            Assert.Equal("ready", status.State);
            Assert.Null(status.Error);
            Assert.Equal(2, installer.InstallCalls);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    // ---------------------------------------------------------------- LoadManifest 连续异常不遗留 installing

    [Fact]
    public void InstallRuntime_RepeatedLoadManifestFailures_DoNotLeaveInstalling_AndRetrySucceeds()
    {
        var temp = Directory.CreateTempSubdirectory("sandbox-install-");
        try
        {
            var manifest = LoadRealV1Manifest();
            var rootfs = Path.Combine(temp.FullName, "rootfs");
            var installer = new FlakyManifestInstaller(manifest, rootfs, failingLoads: 3);
            var runner = new FakeRunner();
            using var manager = new SandboxManagerCore(temp.FullName, installer, runner);

            // 构造期 LoadInitialState 已失败一次：错误状态保真，不崩
            var initial = manager.GetStatus();
            Assert.Equal("error", initial.State);
            Assert.Equal("invalid_runtime_manifest", initial.Error);

            // 连续两次 InstallRuntime 时 LoadManifest 仍抛异常：
            // 每次都必须上报 manifest 错误而不是 install_in_progress（说明 _installing 未遗留）。
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var ex = Assert.Throws<SandboxException>(() => manager.InstallRuntime());
                Assert.Equal("invalid_runtime_manifest", ex.Code);
                var status = manager.GetStatus();
                Assert.Equal("error", status.State);
                Assert.Equal("invalid_runtime_manifest", status.Error);
            }

            // 第四次 LoadManifest 恢复：能继续完成安装并发布 ready
            var recovered = manager.InstallRuntime();
            Assert.Equal("ready", recovered.State);
            Assert.Equal(manifest.Version, recovered.RuntimeVersion);
            Assert.Null(recovered.Error);
            Assert.Equal(4, installer.LoadManifestCalls);   // 1 构造期 + 2 失败 + 1 成功
            Assert.Equal(1, installer.InstallCalls);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    // ---------------------------------------------------------------- 取消令牌传到底且可重试

    [Fact]
    public void InstallRuntime_PreCanceledToken_DoesNotTouchInstallerOrState_AndFreshTokenSucceeds()
    {
        var temp = Directory.CreateTempSubdirectory("sandbox-install-");
        try
        {
            var manifest = LoadRealV1Manifest();
            var rootfs = Path.Combine(temp.FullName, "rootfs");
            var installer = new LegacyV1Installer(manifest, rootfs);
            var runner = new FakeRunner();
            using var manager = new SandboxManagerCore(temp.FullName, installer, runner);

            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => manager.InstallRuntime(canceled.Token));

            Assert.Equal(1, installer.LoadManifestCalls);   // 只有构造期读过清单
            Assert.Equal(0, installer.InstallCalls);
            Assert.Empty(runner.StartedArgv);               // 探针都没跑
            var untouched = manager.GetStatus();
            Assert.Equal("notInstalled", untouched.State);  // 状态未被改写为 installing/error
            Assert.Null(untouched.Error);

            var status = manager.InstallRuntime();
            Assert.Equal("ready", status.State);
            Assert.Equal(1, installer.InstallCalls);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void InstallRuntime_CancellationTokenReachesInstaller_AndRetrySucceeds()
    {
        var temp = Directory.CreateTempSubdirectory("sandbox-install-");
        try
        {
            var manifest = LoadRealV1Manifest();
            var rootfs = Path.Combine(temp.FullName, "rootfs");
            using var outer = new CancellationTokenSource();
            var linkObserved = false;
            var installer = new InterceptingInstaller(manifest, rootfs, (m, verify, token) =>
            {
                // 取消调用方令牌，必须立刻联动到 InstallVerified 收到的 token
                outer.Cancel();
                linkObserved = token.IsCancellationRequested;
                token.ThrowIfCancellationRequested();
                return rootfs;
            });
            var runner = new FakeRunner();
            using var manager = new SandboxManagerCore(temp.FullName, installer, runner);

            Assert.ThrowsAny<OperationCanceledException>(() => manager.InstallRuntime(outer.Token));

            Assert.True(linkObserved, "调用方取消必须联动到 InstallVerified 收到的 CancellationToken");
            Assert.True(installer.InstallVerifiedToken.CanBeCanceled);
            Assert.Equal(1, installer.InstallVerifiedCalls);
            Assert.Equal(0, installer.InstallCalls);        // 取消发生在安装前
            Assert.Empty(runner.StartedArgv);               // 探针未启动

            var failed = manager.GetStatus();
            Assert.Equal("error", failed.State);
            Assert.Equal("install_cancelled", failed.Error);

            // 可重试：不遗留 installing，换正常路径后成功发布
            installer.Handler = null;
            var status = manager.InstallRuntime();
            Assert.Equal("ready", status.State);
            Assert.Null(status.Error);
            Assert.Equal(2, installer.InstallVerifiedCalls);
            Assert.Equal(1, installer.InstallCalls);
            Assert.Equal(2, runner.StartedArgv.Count);      // 两次探针都跑起来了
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task InstallRuntime_CancellationDuringProbe_CancelsInFlightProbeHandle()
    {
        var temp = Directory.CreateTempSubdirectory("sandbox-install-");
        try
        {
            var manifest = LoadRealV1Manifest();
            var rootfs = Path.Combine(temp.FullName, "rootfs");
            var installer = new LegacyV1Installer(manifest, rootfs);
            var runner = new FakeRunner { BlockProbes = true };
            using var manager = new SandboxManagerCore(temp.FullName, installer, runner);
            using var cts = new CancellationTokenSource();

            var installTask = Task.Run(() => manager.InstallRuntime(cts.Token));

            var started = await Task.WhenAny(runner.ProbeStarted.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(runner.ProbeStarted.Task, started);
            var probeHandle = Assert.Single(runner.BlockingHandles);

            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => installTask);
            Assert.True(probeHandle.CancelCalls >= 1, "取消必须传递到进行中的探针句柄");

            var failed = manager.GetStatus();
            Assert.Equal("error", failed.State);
            Assert.Equal("install_cancelled", failed.Error);

            // 取消后可重试：不再阻塞探针即可完成安装
            runner.BlockProbes = false;
            var status = manager.InstallRuntime();
            Assert.Equal("ready", status.State);
            Assert.Null(status.Error);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    // ---------------------------------------------------------------- GetWorkspaceRoot 边界

    [Fact]
    public void GetWorkspaceRoot_RejectsInvalidUuidAndOutOfBoundsPaths()
    {
        var temp = Directory.CreateTempSubdirectory("sandbox-install-");
        try
        {
            var manifest = LoadRealV1Manifest();
            var installer = new LegacyV1Installer(manifest, Path.Combine(temp.FullName, "rootfs"));
            using var manager = new SandboxManagerCore(temp.FullName, installer, new FakeRunner());

            var project = Guid.NewGuid().ToString("D");
            var expected = Path.Combine(temp.FullName, "workspaces", project);
            Assert.Equal(expected, manager.GetWorkspaceRoot(project));
            Assert.True(Directory.Exists(expected));

            string[] invalid =
            [
                "..",
                "../escape",
                "..\\escape",
                $"{project}/../escape",
                $"{project}\\..\\escape",
                "C:\\Windows",
                "",
                "not-a-uuid",
                "{" + project + "}",
                "A1B2C3D4-E5F6-4A5B-8C9D-0E1F2A3B4C5D",   // 合法形状但非规范小写 UUID
                Guid.NewGuid().ToString("N"),
            ];
            foreach (var candidate in invalid)
            {
                var ex = Assert.Throws<SandboxException>(() => manager.GetWorkspaceRoot(candidate));
                Assert.Equal("invalid_workspace", ex.Code);
            }

            // 越界写法被拒后不得在 workspaces 之外留下任何目录
            Assert.False(Directory.Exists(Path.Combine(temp.FullName, "escape")));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void GetWorkspaceRoot_RejectsReparsePointWorkspacesDirectory()
    {
        var temp = Directory.CreateTempSubdirectory("sandbox-install-");
        var outside = Directory.CreateTempSubdirectory("sandbox-outside-");
        try
        {
            var manifest = LoadRealV1Manifest();
            var installer = new LegacyV1Installer(manifest, Path.Combine(temp.FullName, "rootfs"));
            var workspaces = Path.Combine(temp.FullName, "workspaces");
            CreateReparsePointDirectory(workspaces, outside.FullName);

            using var manager = new SandboxManagerCore(temp.FullName, installer, new FakeRunner());
            var ex = Assert.Throws<SandboxException>(() =>
                manager.GetWorkspaceRoot(Guid.NewGuid().ToString("D")));
            Assert.Equal("invalid_workspace", ex.Code);
            Assert.Empty(Directory.GetFileSystemEntries(outside.FullName));
        }
        finally
        {
            DeleteReparsePoint(Path.Combine(temp.FullName, "workspaces"));
            temp.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public void GetWorkspaceRoot_RejectsReparsePointProjectWorkspace()
    {
        var temp = Directory.CreateTempSubdirectory("sandbox-install-");
        var outside = Directory.CreateTempSubdirectory("sandbox-outside-");
        var project = Guid.NewGuid().ToString("D");
        try
        {
            var manifest = LoadRealV1Manifest();
            var installer = new LegacyV1Installer(manifest, Path.Combine(temp.FullName, "rootfs"));
            var workspaces = Path.Combine(temp.FullName, "workspaces");
            Directory.CreateDirectory(workspaces);
            CreateReparsePointDirectory(Path.Combine(workspaces, project), outside.FullName);

            using var manager = new SandboxManagerCore(temp.FullName, installer, new FakeRunner());
            var ex = Assert.Throws<SandboxException>(() => manager.GetWorkspaceRoot(project));
            Assert.Equal("invalid_workspace", ex.Code);
            Assert.Empty(Directory.GetFileSystemEntries(outside.FullName));
        }
        finally
        {
            DeleteReparsePoint(Path.Combine(temp.FullName, "workspaces", project));
            temp.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Workspaces_SameProjectIsReusedAcrossRestart_AndIsolatedFromOtherProjects()
    {
        var temp = Directory.CreateTempSubdirectory("sandbox-install-");
        try
        {
            var manifest = LoadRealV1Manifest();
            var project = Guid.NewGuid().ToString("D");
            var other = Guid.NewGuid().ToString("D");
            var expectedRoot = Path.Combine(temp.FullName, "workspaces", project);

            using (var first = new SandboxManagerCore(
                       temp.FullName,
                       new LegacyV1Installer(manifest, Path.Combine(temp.FullName, "rootfs-1")),
                       new FakeRunner()))
            {
                Assert.Equal(expectedRoot, first.GetWorkspaceRoot(project));
                File.WriteAllText(Path.Combine(expectedRoot, "keep.txt"), "restart-reuse");
                var otherRoot = first.GetWorkspaceRoot(other);
                Assert.Equal(Path.Combine(temp.FullName, "workspaces", other), otherRoot);
                Assert.NotEqual(expectedRoot, otherRoot);
                File.WriteAllText(Path.Combine(otherRoot, "other.txt"), "other");
            }

            var runner = new FakeRunner();
            using (var reopened = new SandboxManagerCore(
                       temp.FullName,
                       new LegacyV1Installer(manifest, Path.Combine(temp.FullName, "rootfs-2")),
                       runner))
            {
                // 重启后同项目复用同一工作区，既有内容保留；其它项目仍然隔离
                Assert.Equal(expectedRoot, reopened.GetWorkspaceRoot(project));
                Assert.Equal("restart-reuse", File.ReadAllText(Path.Combine(expectedRoot, "keep.txt")));
                Assert.Equal("other", File.ReadAllText(
                    Path.Combine(temp.FullName, "workspaces", other, "other.txt")));

                Assert.Equal("ready", reopened.InstallRuntime().State);
                var sid = Guid.NewGuid().ToString("D");
                var eid = Guid.NewGuid().ToString("D");
                var entry = reopened.StartExecution(sid, eid, ["pwd"], ".", 5000, projectId: project);
                var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (!entry.IsTerminal && DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(25);
                    entry = reopened.GetExecution(sid, eid);
                }
                Assert.Equal("exited", entry.State);
                Assert.Equal(0, entry.ExitCode);
                Assert.Equal(expectedRoot, runner.LastWorkspace);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    // ---------------------------------------------------------------- 夹具与辅助

    /// <summary>读取仓库真实已有的 v1 清单（shared/sandbox/assets/sandbox/runtime.json），并确认它确实是 schemaVersion=1。</summary>
    private static RuntimeManifest LoadRealV1Manifest([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        var path = Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "shared", "sandbox", "assets", "sandbox", "runtime.json");
        var text = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(text);
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        var manifest = RuntimeManifest.Parse(text);
        Assert.Equal("arm64-v8a", manifest.Abi);
        Assert.StartsWith("alpine-", manifest.Version, StringComparison.Ordinal);
        Assert.NotEmpty(manifest.Archives);
        return manifest;
    }

    /// <summary>创建目录级重解析点：Windows 用无需提权的 NTFS junction，其余平台用 symlink。</summary>
    private static void CreateReparsePointDirectory(string linkPath, string targetPath)
    {
        Directory.CreateDirectory(targetPath);
        if (OperatingSystem.IsWindows())
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(10_000);
            Assert.True(proc.HasExited && proc.ExitCode == 0,
                $"无法创建测试用目录重解析点：{linkPath} ({stdout}{stderr})");
        }
        else
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
        }

        Assert.True((File.GetAttributes(linkPath) & FileAttributes.ReparsePoint) != 0,
            $"测试前置条件失败：{linkPath} 不是重解析点");
    }

    private static void DeleteReparsePoint(string path)
    {
        if (!Directory.Exists(path))
            return;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            return;
        // 只删除链接本身，不触碰链接目标
        Directory.Delete(path);
    }

    /// <summary>只实现旧版 4 成员、不覆写 InstallVerified —— 走接口默认实现（v1 fallback）。</summary>
    private sealed class LegacyV1Installer(RuntimeManifest manifest, string rootfsPath) : ISandboxRuntimeInstaller
    {
        public List<string> Events { get; } = [];
        public int LoadManifestCalls { get; private set; }
        public int InstallCalls { get; private set; }
        public Action? OnInstalled { get; set; }

        public bool IsDeviceSupported(out string abi, out string? unsupportedReason)
        {
            abi = "arm64-v8a";
            unsupportedReason = null;
            return true;
        }

        public RuntimeManifest LoadManifest()
        {
            LoadManifestCalls++;
            return manifest;
        }

        public string? FindInstalledRootfs(RuntimeManifest m) => null;

        public string Install(RuntimeManifest m)
        {
            InstallCalls++;
            Events.Add("install");
            Directory.CreateDirectory(rootfsPath);
            OnInstalled?.Invoke();
            return rootfsPath;
        }
    }

    /// <summary>前 N 次 LoadManifest 抛 invalid_runtime_manifest，之后返回清单；同样只实现旧版 4 成员。</summary>
    private sealed class FlakyManifestInstaller(RuntimeManifest manifest, string rootfsPath, int failingLoads)
        : ISandboxRuntimeInstaller
    {
        public int LoadManifestCalls { get; private set; }
        public int InstallCalls { get; private set; }

        public bool IsDeviceSupported(out string abi, out string? unsupportedReason)
        {
            abi = "arm64-v8a";
            unsupportedReason = null;
            return true;
        }

        public RuntimeManifest LoadManifest()
        {
            LoadManifestCalls++;
            if (LoadManifestCalls <= failingLoads)
                throw new SandboxException("invalid_runtime_manifest");
            return manifest;
        }

        public string? FindInstalledRootfs(RuntimeManifest m) => null;

        public string Install(RuntimeManifest m)
        {
            InstallCalls++;
            Directory.CreateDirectory(rootfsPath);
            return rootfsPath;
        }
    }

    /// <summary>可拦截 InstallVerified 的安装器，用于观察令牌是否传到底。</summary>
    private sealed class InterceptingInstaller(
        RuntimeManifest manifest,
        string rootfsPath,
        Func<RuntimeManifest, Action<string>, CancellationToken, string>? handler = null) : ISandboxRuntimeInstaller
    {
        public Func<RuntimeManifest, Action<string>, CancellationToken, string>? Handler { get; set; } = handler;
        public int InstallCalls { get; private set; }
        public int InstallVerifiedCalls { get; private set; }
        public CancellationToken InstallVerifiedToken { get; private set; }

        public bool IsDeviceSupported(out string abi, out string? unsupportedReason)
        {
            abi = "arm64-v8a";
            unsupportedReason = null;
            return true;
        }

        public RuntimeManifest LoadManifest() => manifest;

        public string? FindInstalledRootfs(RuntimeManifest m) => null;

        public string Install(RuntimeManifest m)
        {
            InstallCalls++;
            Directory.CreateDirectory(rootfsPath);
            return rootfsPath;
        }

        public string InstallVerified(RuntimeManifest m, Action<string> verify, CancellationToken cancellationToken)
        {
            InstallVerifiedCalls++;
            InstallVerifiedToken = cancellationToken;
            if (Handler is not null)
                return Handler(m, verify, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            var root = Install(m);
            cancellationToken.ThrowIfCancellationRequested();
            verify(root);
            return root;
        }
    }

    /// <summary>与 SandboxTests 同款的假进程，另加探针阻塞/输出坏掉/记录钩子。</summary>
    private sealed class FakeRunner : ISandboxProcessRunner
    {
        private readonly List<string> _startedArgv = [];
        private readonly List<BlockingProbeHandle> _blockingHandles = [];

        public string? LastWorkspace { get; private set; }
        public bool BrokenPythonProbe { get; set; }
        public bool BlockProbes { get; set; }
        public TaskCompletionSource<bool> ProbeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<SandboxLaunchSpec>? OnStart { get; set; }
        public IReadOnlyList<string> StartedArgv => _startedArgv;
        public IReadOnlyList<BlockingProbeHandle> BlockingHandles => _blockingHandles;

        public ISandboxProcessHandle Start(SandboxLaunchSpec spec)
        {
            LastWorkspace = spec.WorkspacePath;
            _startedArgv.Add(string.Join(" ", spec.Argv));
            OnStart?.Invoke(spec);

            if (BlockProbes && IsProbe(spec.Argv))
            {
                var blocking = new BlockingProbeHandle();
                _blockingHandles.Add(blocking);
                ProbeStarted.TrySetResult(true);
                return blocking;
            }

            return new StaticHandle(OutputFor(spec.Argv));
        }

        private string OutputFor(IReadOnlyList<string> argv)
        {
            if (IsShellProbe(argv))
                return "FUFUJIII";
            if (argv.Count > 0 && argv[0] == "/usr/bin/python3")
                return BrokenPythonProbe ? "3.11" : "3.12";
            return "ok\n";
        }

        private static bool IsProbe(IReadOnlyList<string> argv) =>
            IsShellProbe(argv) ||
            (argv.Count > 0 && (argv[0] == "/usr/bin/python3" || argv[0] == "/usr/bin/git"));

        private static bool IsShellProbe(IReadOnlyList<string> argv) =>
            argv.Count == 3 && argv[0] == "/bin/sh" && argv[1] == "-c" && argv[2] == "printf FUFUJIII";
    }

    private sealed class StaticHandle : ISandboxProcessHandle
    {
        public BoundedOutput Output { get; } = new();

        public StaticHandle(string text) => Output.Append(Encoding.UTF8.GetBytes(text));

        public Task<(int? ExitCode, bool DrainFailed)> WaitForExitAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<(int?, bool)>((0, false));

        public void Cancel() { }
    }

    /// <summary>阻塞直到 Cancel() 被调用（或测试直接放行），用于证明取消会打到进行中的探针。</summary>
    private sealed class BlockingProbeHandle : ISandboxProcessHandle
    {
        private readonly TaskCompletionSource<(int? ExitCode, bool DrainFailed)> _exit =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _cancelCalls;

        public BoundedOutput Output { get; } = new();
        public int CancelCalls => Volatile.Read(ref _cancelCalls);

        public Task<(int? ExitCode, bool DrainFailed)> WaitForExitAsync(CancellationToken cancellationToken = default) =>
            _exit.Task;

        public void Cancel()
        {
            Interlocked.Increment(ref _cancelCalls);
            _exit.TrySetResult((null, false));
        }
    }
}
