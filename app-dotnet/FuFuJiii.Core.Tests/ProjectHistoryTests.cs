using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using FuFuCode.Core.Backend;
using Xunit;

namespace FuFuJiii.Core.Sandbox;

/// <summary>
/// T3 项目检查点回归：只通过真实本机 Git（绝对路径、清空环境后仅重设传入变量与 Windows SystemRoot）
/// 在临时目录验证 ProjectHistory 的空目录、增删改、相同树去重、diff、重启恢复、回滚保护点、
/// 用户 .git 目录保留、非法/跨仓 ID 拒绝、取消与 POSIX symlink/可执行位语义；不触发联网。
/// </summary>
public sealed class ProjectHistoryTests
{
    [Fact]
    public async Task EmptyWorkspace_CheckpointsOnce_ListsNothingBeforeCommit_AndRestoresEmptyTree()
    {
        using var temp = new TempWorkspace();
        Assert.True(Path.IsPathFullyQualified(RealGitPort.Executable), "tests must call local git by absolute path");
        var history = temp.NewHistory();
        Assert.Equal(WorkspaceCaps.Checkpoint | WorkspaceCaps.Restore, history.Caps);

        // 尚未存在检查点提交时列表为空，且不产生文件。
        Assert.Empty(await history.ListCheckpointsAsync(CancellationToken.None));

        var empty = await history.CheckpointAsync(CancellationToken.None);
        Assert.True(IsObjectId(empty), "checkpoint id must be a full lowercase object id");
        // 空目录树完全一致，重复调用不产生新提交；空子目录不被 Git 跟踪，也算相同树。
        Assert.Equal(empty, await history.CheckpointAsync(CancellationToken.None));
        Directory.CreateDirectory(Path.Combine(temp.Workspace, "empty-subdir"));
        Assert.Equal(empty, await history.CheckpointAsync(CancellationToken.None));
        Assert.Equal([empty], await history.ListCheckpointsAsync(CancellationToken.None));
        Assert.Equal("", await history.DiffAsync(empty, empty, CancellationToken.None));

        var file = Path.Combine(temp.Workspace, "file.txt");
        File.WriteAllText(file, "content\n");
        var withFile = await history.CheckpointAsync(CancellationToken.None);
        Assert.NotEqual(empty, withFile);
        Assert.Contains("+content", await history.DiffAsync(empty, withFile, CancellationToken.None));

        // 还原到空树会移除文件，但检查点历史都还在。
        await history.RestoreAsync(empty, CancellationToken.None);
        Assert.False(File.Exists(file));
        Assert.Equal([withFile, empty], await history.ListCheckpointsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Checkpoint_TracksModifyAddDelete_AndSameTreeDoesNotDuplicate()
    {
        using var temp = new TempWorkspace();
        var history = temp.NewHistory();
        Write(temp.Workspace, "keep.txt", "base\n");
        Write(temp.Workspace, "edit.txt", "before\n");
        Write(temp.Workspace, "remove.txt", "remove-me\n");
        Write(temp.Workspace, "nested/inner.txt", "inner\n");

        var first = await history.CheckpointAsync(CancellationToken.None);
        Assert.True(IsObjectId(first));
        // 重写相同内容（仅刷新 mtime）仍然是同一棵树。
        Write(temp.Workspace, "keep.txt", "base\n");
        Assert.Equal(first, await history.CheckpointAsync(CancellationToken.None));
        Assert.Equal([first], await history.ListCheckpointsAsync(CancellationToken.None));

        Write(temp.Workspace, "edit.txt", "after\n");
        Write(temp.Workspace, "added/new.txt", "new\n");
        File.Delete(Path.Combine(temp.Workspace, "remove.txt"));
        Write(temp.Workspace, "nested/inner.txt", "inner-changed\n");

        var second = await history.CheckpointAsync(CancellationToken.None);
        Assert.NotEqual(first, second);
        Assert.Equal(second, await history.CheckpointAsync(CancellationToken.None));
        Assert.Equal([second, first], await history.ListCheckpointsAsync(CancellationToken.None));

        await history.RestoreAsync(first, CancellationToken.None);
        Assert.Equal("base\n", File.ReadAllText(Path.Combine(temp.Workspace, "keep.txt")));
        Assert.Equal("before\n", File.ReadAllText(Path.Combine(temp.Workspace, "edit.txt")));
        Assert.Equal("remove-me\n", File.ReadAllText(Path.Combine(temp.Workspace, "remove.txt")));
        Assert.Equal("inner\n", File.ReadAllText(Path.Combine(temp.Workspace, "nested", "inner.txt")));
        Assert.False(File.Exists(Path.Combine(temp.Workspace, "added", "new.txt")));

        await history.RestoreAsync(second, CancellationToken.None);
        Assert.Equal("after\n", File.ReadAllText(Path.Combine(temp.Workspace, "edit.txt")));
        Assert.Equal("new\n", File.ReadAllText(Path.Combine(temp.Workspace, "added", "new.txt")));
        Assert.False(File.Exists(Path.Combine(temp.Workspace, "remove.txt")));
        Assert.Equal("inner-changed\n", File.ReadAllText(Path.Combine(temp.Workspace, "nested", "inner.txt")));
    }

    [Fact]
    public async Task Diff_ReportsModifiedAddedDeleted_AndEmptyForIdenticalCheckpoints()
    {
        using var temp = new TempWorkspace();
        var history = temp.NewHistory();
        Write(temp.Workspace, "keep.txt", "unchanged\n");
        Write(temp.Workspace, "modify.txt", "old-line\n");
        Write(temp.Workspace, "delete.txt", "gone\n");
        var first = await history.CheckpointAsync(CancellationToken.None);

        Write(temp.Workspace, "modify.txt", "new-line\n");
        Write(temp.Workspace, "add.txt", "fresh\n");
        File.Delete(Path.Combine(temp.Workspace, "delete.txt"));
        var second = await history.CheckpointAsync(CancellationToken.None);

        var forward = await history.DiffAsync(first, second, CancellationToken.None);
        Assert.Contains("diff --git a/modify.txt b/modify.txt", forward);
        Assert.Contains("-old-line", forward);
        Assert.Contains("+new-line", forward);
        Assert.Contains("diff --git a/add.txt b/add.txt", forward);
        Assert.Contains("new file mode", forward);
        Assert.Contains("+fresh", forward);
        Assert.Contains("diff --git a/delete.txt b/delete.txt", forward);
        Assert.Contains("deleted file mode", forward);
        Assert.Contains("-gone", forward);
        Assert.DoesNotContain("keep.txt", forward);

        Assert.Equal("", await history.DiffAsync(first, first, CancellationToken.None));
        Assert.Equal("", await history.DiffAsync(second, second, CancellationToken.None));

        var reverse = await history.DiffAsync(second, first, CancellationToken.None);
        Assert.Contains("-new-line", reverse);
        Assert.Contains("+old-line", reverse);
        Assert.Contains("-fresh", reverse);
        Assert.Contains("+gone", reverse);
    }

    [Fact]
    public async Task NewInstance_RecoversHistory_AndRestoresFromRepository()
    {
        using var temp = new TempWorkspace();
        var firstInstance = temp.NewHistory();
        Write(temp.Workspace, "app.txt", "v1\n");
        var first = await firstInstance.CheckpointAsync(CancellationToken.None);
        Write(temp.Workspace, "app.txt", "v2\n");
        var second = await firstInstance.CheckpointAsync(CancellationToken.None);

        // 新实例（模拟进程重启）只依赖仓库目录就恢复同一历史。
        var restarted = temp.NewHistory();
        Assert.Equal([second, first], await restarted.ListCheckpointsAsync(CancellationToken.None));
        Assert.Contains("+v2", await restarted.DiffAsync(first, second, CancellationToken.None));

        Write(temp.Workspace, "app.txt", "v3\n");
        var third = await restarted.CheckpointAsync(CancellationToken.None);
        Assert.NotEqual(second, third);
        Assert.Equal([third, second, first], await restarted.ListCheckpointsAsync(CancellationToken.None));

        await restarted.RestoreAsync(first, CancellationToken.None);
        Assert.Equal("v1\n", File.ReadAllText(Path.Combine(temp.Workspace, "app.txt")));

        var afterRestart = temp.NewHistory();
        Assert.Equal([third, second, first], await afterRestart.ListCheckpointsAsync(CancellationToken.None));
        Assert.Contains("+v3", await afterRestart.DiffAsync(second, third, CancellationToken.None));
    }

    [Fact]
    public async Task Restore_CreatesProtectionPoint_AndKeepsUserGitDirectoryIntact()
    {
        using var temp = new TempWorkspace();
        var history = temp.NewHistory();
        var userGit = Path.Combine(temp.Workspace, ".git");
        Directory.CreateDirectory(Path.Combine(userGit, "objects"));
        File.WriteAllText(Path.Combine(userGit, "HEAD"), "ref: refs/heads/user-main\n");
        File.WriteAllText(Path.Combine(userGit, "config"), "[core]\n\trepositoryformatversion = 0\n");
        var userGitBefore = SnapshotTree(userGit);

        Write(temp.Workspace, "app.txt", "one\n");
        var first = await history.CheckpointAsync(CancellationToken.None);
        Write(temp.Workspace, "app.txt", "two\n");
        var second = await history.CheckpointAsync(CancellationToken.None);
        Assert.NotEqual(first, second);

        // 未进入检查点的工作区内容：回滚前必须自动生成保护点。
        Write(temp.Workspace, "app.txt", "three\n");
        Write(temp.Workspace, "dirty.txt", "dirty\n");

        await history.RestoreAsync(first, CancellationToken.None);
        Assert.Equal("one\n", File.ReadAllText(Path.Combine(temp.Workspace, "app.txt")));
        Assert.False(File.Exists(Path.Combine(temp.Workspace, "dirty.txt")));

        var listed = await history.ListCheckpointsAsync(CancellationToken.None);
        Assert.Equal(3, listed.Count);
        var protection = listed[0];
        Assert.NotEqual(second, protection);
        Assert.NotEqual(first, protection);
        Assert.Equal(second, listed[1]);
        Assert.Equal(first, listed[2]);
        Assert.Contains("+three", await history.DiffAsync(second, protection, CancellationToken.None));

        // 用保护点找回被回滚覆盖的内容。
        await history.RestoreAsync(protection, CancellationToken.None);
        Assert.Equal("three\n", File.ReadAllText(Path.Combine(temp.Workspace, "app.txt")));
        Assert.Equal("dirty\n", File.ReadAllText(Path.Combine(temp.Workspace, "dirty.txt")));

        // 用户自己的 .git 目录逐字节保留，且从不进入检查点树。
        Assert.True(Directory.Exists(userGit));
        Assert.True(Directory.Exists(Path.Combine(userGit, "objects")));
        AssertSameTree(userGitBefore, SnapshotTree(userGit));
        var tree = await temp.Git.RunAsync(temp.Repository, DirectGitEnvironment(temp.Repository),
            ["--no-pager", "--git-dir=" + temp.Repository, "ls-tree", "-r", "--name-only", protection],
            CancellationToken.None);
        Assert.Equal(0, tree.ExitCode);
        Assert.Contains("app.txt", tree.Stdout);
        Assert.DoesNotContain(".git", tree.Stdout);
    }

    [Fact]
    public async Task InvalidIds_AndForeignRepositoryIds_AreRejectedWithoutSideEffects()
    {
        using var temp = new TempWorkspace();
        using var other = new TempWorkspace();
        var history = temp.NewHistory();
        var otherHistory = other.NewHistory();
        Write(temp.Workspace, "a.txt", "a1\n");
        var checkpoint = await history.CheckpointAsync(CancellationToken.None);
        Write(other.Workspace, "b.txt", "b1\n");
        var foreign = await otherHistory.CheckpointAsync(CancellationToken.None);
        Assert.NotEqual(checkpoint, foreign);

        var invalid = new[]
        {
            "", "abc", new string('0', 39), new string('0', 41), new string('A', 40), new string('g', 40),
            "A" + checkpoint[1..], checkpoint + " ", " " + checkpoint, checkpoint + "\n",
        };
        foreach (var id in invalid)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => history.RestoreAsync(id, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() => history.DiffAsync(id, checkpoint, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() => history.DiffAsync(checkpoint, id, CancellationToken.None));
        }
        Assert.Equal("a1\n", File.ReadAllText(Path.Combine(temp.Workspace, "a.txt")));
        Assert.Equal([checkpoint], await history.ListCheckpointsAsync(CancellationToken.None));

        // 合法 40 位十六进制但属于另一个仓库：拒绝还原/差分，且不改动当前工作区与历史。
        Write(temp.Workspace, "a.txt", "a2-dirty\n");
        await Assert.ThrowsAsync<IOException>(() => history.RestoreAsync(foreign, CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() => history.DiffAsync(foreign, checkpoint, CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() => history.DiffAsync(checkpoint, foreign, CancellationToken.None));
        Assert.Equal("a2-dirty\n", File.ReadAllText(Path.Combine(temp.Workspace, "a.txt")));
        Assert.Equal([checkpoint], await history.ListCheckpointsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Cancellation_PreCancelledAndInFlight_Propagates_AndReleasesRepositoryLock()
    {
        using var temp = new TempWorkspace();
        Write(temp.Workspace, "a.txt", "one\n");
        var history = temp.NewHistory();
        var checkpoint = await history.CheckpointAsync(CancellationToken.None);

        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => history.CheckpointAsync(canceled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => history.ListCheckpointsAsync(canceled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => history.RestoreAsync(checkpoint, canceled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => history.DiffAsync(checkpoint, checkpoint, canceled.Token));
        }

        // 取消正在执行的 Git 操作：不得吞掉取消，也不得遗留 workspace.lock。
        var probe = new BlockingGit(temp.Git);
        var blockedHistory = new ProjectHistory(temp.Workspace, temp.Repository, probe);
        using var inFlight = new CancellationTokenSource();
        probe.BlockNextAdd = true;
        var running = blockedHistory.CheckpointAsync(inFlight.Token);
        await probe.Blocked.WaitAsync(TimeSpan.FromSeconds(10));
        inFlight.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10)));

        probe.BlockNextAdd = false;
        Write(temp.Workspace, "a.txt", "two\n");
        var afterCancel = await blockedHistory.CheckpointAsync(CancellationToken.None);
        Assert.NotEqual(checkpoint, afterCancel);
        Assert.Equal([afterCancel, checkpoint], await blockedHistory.ListCheckpointsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SymlinkAndExecutableBit_SurviveRestore_OrWindowsRunsRegularRegression()
    {
        using var temp = new TempWorkspace();
        var history = temp.NewHistory();
        var script = Path.Combine(temp.Workspace, "script.sh");
        Write(temp.Workspace, "script.sh", "#!/bin/sh\necho v1\n");

        if (OperatingSystem.IsWindows())
        {
            // Windows 无 POSIX symlink/可执行位语义：退回常规检查点/还原回归。
            var first = await history.CheckpointAsync(CancellationToken.None);
            Write(temp.Workspace, "script.sh", "#!/bin/sh\necho v2\n");
            var second = await history.CheckpointAsync(CancellationToken.None);
            Assert.NotEqual(first, second);
            var diff = await history.DiffAsync(first, second, CancellationToken.None);
            Assert.Contains("-echo v1", diff);
            Assert.Contains("+echo v2", diff);
            await history.RestoreAsync(first, CancellationToken.None);
            Assert.Equal("#!/bin/sh\necho v1\n", File.ReadAllText(script));
            return;
        }

        // POSIX：真实 symlink 与可执行位语义。
        var link = Path.Combine(temp.Workspace, "link.sh");
        Write(temp.Workspace, "other.txt", "other\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                     UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                     UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        File.CreateSymbolicLink(link, "script.sh");
        Assert.Equal("script.sh", new FileInfo(link).LinkTarget);

        var firstPosix = await history.CheckpointAsync(CancellationToken.None);

        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Write(temp.Workspace, "script.sh", "#!/bin/sh\necho v2\n");
        File.Delete(link);
        File.CreateSymbolicLink(link, "other.txt");
        var secondPosix = await history.CheckpointAsync(CancellationToken.None);
        Assert.NotEqual(firstPosix, secondPosix);

        var posixDiff = await history.DiffAsync(firstPosix, secondPosix, CancellationToken.None);
        Assert.Contains("old mode 100755", posixDiff);
        Assert.Contains("new mode 100644", posixDiff);
        Assert.Contains("-script.sh", posixDiff);
        Assert.Contains("+other.txt", posixDiff);

        await history.RestoreAsync(firstPosix, CancellationToken.None);
        Assert.Equal("#!/bin/sh\necho v1\n", File.ReadAllText(script));
        var mode = File.GetUnixFileMode(script);
        Assert.True((mode & UnixFileMode.UserExecute) != 0, "executable bit must be restored");
        Assert.True((mode & UnixFileMode.GroupExecute) != 0 && (mode & UnixFileMode.OtherExecute) != 0,
            "restored executable bits must match the checkpoint");
        Assert.Equal("script.sh", new FileInfo(link).LinkTarget);
        Assert.Equal("#!/bin/sh\necho v1\n", File.ReadAllText(link));
        Assert.Equal("other\n", File.ReadAllText(Path.Combine(temp.Workspace, "other.txt")));
    }

    private static bool IsObjectId(string value) =>
        value.Length == 40 && value.All(char.IsAsciiHexDigitLower);

    private static void Write(string workspace, string relativePath, string content)
    {
        var path = Path.Combine(workspace, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static SortedDictionary<string, byte[]> SnapshotTree(string directory)
    {
        var snapshot = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            snapshot[Path.GetRelativePath(directory, file)] = File.ReadAllBytes(file);
        return snapshot;
    }

    private static void AssertSameTree(SortedDictionary<string, byte[]> expected, SortedDictionary<string, byte[]> actual)
    {
        Assert.True(expected.Keys.SequenceEqual(actual.Keys, StringComparer.Ordinal), "user directory file set changed");
        foreach (var (relativePath, bytes) in expected)
            Assert.Equal(Convert.ToHexString(bytes), Convert.ToHexString(actual[relativePath]));
    }

    private static Dictionary<string, string> DirectGitEnvironment(string repository) => new(StringComparer.Ordinal)
    {
        ["HOME"] = repository,
        ["XDG_CONFIG_HOME"] = repository,
        ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_CONFIG_GLOBAL"] = Path.Combine(repository, "no-global-config"),
        ["GIT_ATTR_NOSYSTEM"] = "1",
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GIT_ALLOW_PROTOCOL"] = "",
        ["LC_ALL"] = "C",
    };

    /// <summary>临时根目录下并列 workspace 与专用空 repository，互不嵌套。</summary>
    private sealed class TempWorkspace : IDisposable
    {
        public string Root { get; }
        public string Workspace { get; }
        public string Repository { get; }
        public RealGitPort Git { get; } = new();

        public TempWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), "fufujiii-history-test-" + Guid.NewGuid().ToString("N"));
            Workspace = Path.Combine(Root, "workspace");
            Repository = Path.Combine(Root, "checkpoint-repo");
            Directory.CreateDirectory(Workspace);
            Directory.CreateDirectory(Repository);
        }

        public ProjectHistory NewHistory() => new(Workspace, Repository, Git);

        public void Dispose()
        {
            try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>测试用真实本机 Git 端口：绝对路径启动、清空环境、不联网。</summary>
    private sealed class RealGitPort : ICheckpointGit
    {
        private const int OutputLimit = 1024 * 1024;
        private static readonly Lazy<string> Resolved = new(ResolveExecutable, LazyThreadSafetyMode.ExecutionAndPublication);

        public static string Executable => Resolved.Value;

        public async Task<GitRunResult> RunAsync(string directory, IReadOnlyDictionary<string, string> environment,
            IReadOnlyList<string> arguments, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var psi = new ProcessStartInfo
            {
                FileName = Executable,
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments)
                psi.ArgumentList.Add(argument);
            psi.Environment.Clear();
            foreach (var (key, value) in environment)
                psi.Environment[key] = value;
            if (OperatingSystem.IsWindows())
                psi.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot")
                    ?? Environment.GetEnvironmentVariable("windir") ?? @"C:\Windows";

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动本机 Git 进程。");
            process.StandardInput.Close(); // stdin EOF：没有交互提示，也没有网络/凭据输入。
            var stdout = ReadBoundedAsync(process.StandardOutput);
            var stderr = ReadBoundedAsync(process.StandardError);
            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (InvalidOperationException) { }
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                throw;
            }
            var output = await stdout.ConfigureAwait(false);
            var error = await stderr.ConfigureAwait(false);
            return new GitRunResult(process.ExitCode, output.Text, error.Text, output.Truncated || error.Truncated);
        }

        private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(StreamReader reader)
        {
            var buffer = new char[4096];
            var text = new StringBuilder();
            var truncated = false;
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (read == 0) break;
                var remaining = OutputLimit - text.Length;
                if (remaining > 0)
                {
                    var take = Math.Min(remaining, read);
                    text.Append(buffer, 0, take);
                    if (take < read) truncated = true;
                }
                else
                {
                    truncated = true;
                }
            }
            return (text.ToString(), truncated);
        }

        private static string ResolveExecutable()
        {
            var fileName = OperatingSystem.IsWindows() ? "git.exe" : "git";
            var candidates = new List<string>();
            if (OperatingSystem.IsWindows())
            {
                candidates.Add(@"C:\Program Files\Git\cmd\git.exe");
                candidates.Add(@"C:\Program Files\Git\bin\git.exe");
                candidates.Add(@"C:\Program Files (x86)\Git\cmd\git.exe");
                var programFiles = Environment.GetEnvironmentVariable("ProgramFiles");
                if (!string.IsNullOrEmpty(programFiles))
                    candidates.Add(Path.Combine(programFiles, "Git", "cmd", "git.exe"));
            }
            else
            {
                candidates.Add("/usr/bin/git");
                candidates.Add("/usr/local/bin/git");
                candidates.Add("/opt/homebrew/bin/git");
                candidates.Add("/bin/git");
            }
            var pathVariable = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathVariable))
            {
                foreach (var segment in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    var dir = segment.Trim().Trim('"');
                    if (dir.Length == 0) continue;
                    try { candidates.Add(Path.Combine(dir, fileName)); }
                    catch (ArgumentException) { }
                }
            }
            foreach (var candidate in candidates)
            {
                if (Path.IsPathFullyQualified(candidate) && File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            throw new InvalidOperationException("找不到本机 Git 可执行文件，无法执行真实检查点回归。");
        }
    }

    /// <summary>在指定 git 子命令前阻塞，用于验证取消传播和仓库锁释放。</summary>
    private sealed class BlockingGit(ICheckpointGit inner) : ICheckpointGit
    {
        private readonly TaskCompletionSource<bool> _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Blocked => _blocked.Task;
        public bool BlockNextAdd { get; set; }

        public async Task<GitRunResult> RunAsync(string directory, IReadOnlyDictionary<string, string> environment,
            IReadOnlyList<string> arguments, CancellationToken ct)
        {
            if (BlockNextAdd && arguments.Contains("add"))
            {
                BlockNextAdd = false;
                _blocked.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }
            return await inner.RunAsync(directory, environment, arguments, ct).ConfigureAwait(false);
        }
    }
}
