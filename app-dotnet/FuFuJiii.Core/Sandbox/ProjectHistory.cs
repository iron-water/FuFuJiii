using FuFuCode.Core.Backend;

namespace FuFuJiii.Core.Sandbox;

public sealed record GitRunResult(int ExitCode, string Stdout, string Stderr, bool Truncated);

/// <summary>The host supplies a verified local binary. No model-controlled environment or shell.</summary>
public interface ICheckpointGit
{
    Task<GitRunResult> RunAsync(string directory, IReadOnlyDictionary<string, string> environment,
        IReadOnlyList<string> arguments, CancellationToken ct);
}

/// <summary>Per-project private repository, outside the directory mounted at /workspace.</summary>
public sealed class ProjectHistory : IWorkspaceHistory
{
    private const string Branch = "refs/heads/history";
    private readonly string _root;
    private readonly string _repository;
    private readonly ICheckpointGit _git;
    private readonly Dictionary<string, string> _env;
    public WorkspaceCaps Caps => WorkspaceCaps.Checkpoint | WorkspaceCaps.Restore;

    public ProjectHistory(string workspaceRoot, string repository, ICheckpointGit git)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        _repository = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository));
        if (!Separate(_root, _repository) || !Separate(_repository, _root))
            throw new ArgumentException("工作区与检查点目录必须分开。");
        _git = git;
        _env = new(StringComparer.Ordinal)
        {
            ["HOME"] = _repository, ["XDG_CONFIG_HOME"] = _repository,
            ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = Path.Combine(_repository, "no-global-config"),
            ["GIT_ATTR_NOSYSTEM"] = "1", ["GIT_TERMINAL_PROMPT"] = "0", ["GIT_NO_REPLACE_OBJECTS"] = "1",
            ["GIT_ALLOW_PROTOCOL"] = "", ["GIT_AUTHOR_NAME"] = "Workspace", ["GIT_COMMITTER_NAME"] = "Workspace",
            ["GIT_AUTHOR_EMAIL"] = "local@workspace.invalid", ["GIT_COMMITTER_EMAIL"] = "local@workspace.invalid",
            ["LC_ALL"] = "C", ["TZ"] = "UTC"
        };
    }

    private static bool Separate(string parent, string other)
    {
        var relative = Path.GetRelativePath(parent, other);
        return Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static void DemandDirectory(string path)
    {
        if (!Directory.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("检查点目录缺失或为链接。");
    }

    private async Task<FileStream> OpenAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        DemandDirectory(_root);
        DemandDirectory(Path.GetDirectoryName(_repository)!);
        Directory.CreateDirectory(_repository);
        DemandDirectory(_repository);
        var lease = new FileStream(Path.Combine(_repository, "workspace.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            var head = Path.Combine(_repository, "HEAD");
            if (!File.Exists(head))
            {
                if (Directory.EnumerateFileSystemEntries(_repository).Any(p => p != lease.Name))
                    throw new IOException("检查点仓库缺少 HEAD，保留原件。");
                await InvokeAsync(_repository, ["init", "--bare", "--initial-branch=history", "--template=", "."], ct);
            }
            if ((await File.ReadAllTextAsync(head, ct)).TrimEnd() != "ref: " + Branch)
                throw new IOException("检查点仓库分支异常。");
            DemandDirectory(Path.Combine(_repository, "objects"));
            DemandDirectory(Path.Combine(_repository, "refs"));
            var info = Directory.CreateDirectory(Path.Combine(_repository, "info")).FullName;
            DemandDirectory(info);
            // Preserve project bytes regardless of user filters, EOL rules and working-tree encodings.
            const string rules = "* -text -ident -filter -working-tree-encoding !eol\n";
            var attrs = Path.Combine(info, "attributes");
            if (!File.Exists(attrs)) await File.WriteAllTextAsync(attrs, rules, ct);
            if ((File.GetAttributes(attrs) & FileAttributes.ReparsePoint) != 0 || await File.ReadAllTextAsync(attrs, ct) != rules)
                throw new IOException("检查点文件转换规则异常。");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private async Task<string> InvokeAsync(string cwd, string[] args, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var result = await _git.RunAsync(cwd, _env, args, timeout.Token).ConfigureAwait(false);
            if (result.ExitCode != 0 || result.Truncated)
                throw new IOException($"本地 Git 操作未完成（退出码 {result.ExitCode}，输出截断 {result.Truncated}）。");
            return result.Stdout;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("检查点超时，已停止本次 Git 操作。");
        }
    }

    private Task<string> Git(CancellationToken ct, params string[] args) => InvokeAsync(_root,
        ["--no-pager", "--git-dir=" + _repository, "--work-tree=" + _root,
         "-c", "core.bare=false", "-c", "core.hooksPath=" + Path.Combine(_repository, "disabled-hooks"),
         "-c", "core.fsmonitor=false", "-c", "core.autocrlf=false", "-c", "gc.auto=0",
         "-c", "core.filemode=" + (OperatingSystem.IsWindows() ? "false" : "true"),
         "-c", "protocol.allow=never", "-c", "submodule.recurse=false", .. args], ct);

    private static string Id(string value)
    {
        if (value.Length != 40 || value.Any(c => !char.IsAsciiHexDigitLower(c)))
            throw new ArgumentException("检查点 ID 必须为完整对象标识。");
        return value;
    }

    private async Task<string?> Tip(CancellationToken ct)
    {
        var current = (await Git(ct, "for-each-ref", "--format=%(objectname)", Branch)).Trim();
        return current.Length == 0 ? null : Id(current);
    }

    private async Task<string> CaptureAsync(CancellationToken ct)
    {
        var current = await Tip(ct);
        // Git owns the private index only. User .git metadata and untracked ignored files stay outside it.
        await Git(ct, "add", "--all", "--", ".");
        var modes = await Git(ct, "ls-files", "--format=%(objectmode)");
        if (modes.Contains("160000", StringComparison.Ordinal))
            throw new NotSupportedException("项目包含嵌套 Git 仓库，不能创建不完整的检查点。");
        var tree = Id((await Git(ct, "write-tree")).Trim());
        if (current is not null && (await Git(ct, "rev-parse", "--verify", current + "^{tree}")).Trim() == tree)
            return current;
        string[] parent = current is null ? [] : ["-p", current];
        var next = Id((await Git(ct, ["commit-tree", tree, .. parent, "-m", "Workspace checkpoint"])).Trim());
        await Git(ct, "update-ref", Branch, next, current ?? new string('0', 40));
        return next;
    }

    public async Task<string> CheckpointAsync(CancellationToken ct)
    {
        using var lease = await OpenAsync(ct);
        return await CaptureAsync(ct);
    }

    public async Task<IReadOnlyList<string>> ListCheckpointsAsync(CancellationToken ct)
    {
        using var lease = await OpenAsync(ct);
        if (await Tip(ct) is null) return [];
        return (await Git(ct, "rev-list", "--max-count=50", Branch, "--"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Id).ToArray();
    }

    public async Task RestoreAsync(string id, CancellationToken ct)
    {
        Id(id);
        using var lease = await OpenAsync(ct);
        await Git(ct, "merge-base", "--is-ancestor", id, Branch);
        var before = await CaptureAsync(ct);
        if (id == before) return;
        // Two-tree checkout refuses collisions with untracked work. Keep the protection point reachable.
        await Git(ct, "read-tree", "-m", "-u", before, id);
    }

    public async Task<string> DiffAsync(string from, string to, CancellationToken ct)
    {
        Id(from);
        Id(to);
        using var lease = await OpenAsync(ct);
        await Git(ct, "merge-base", "--is-ancestor", from, Branch);
        await Git(ct, "merge-base", "--is-ancestor", to, Branch);
        return await Git(ct, "diff", "--no-ext-diff", "--no-textconv", "--no-color", from, to, "--");
    }
}
