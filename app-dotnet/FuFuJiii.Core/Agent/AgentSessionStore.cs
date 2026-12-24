using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuJiii.Core.Agent;

/// <summary>Rebuilds the session list from kernel journals. Only the bound kernel writes a journal or its assets.</summary>
public sealed class FileAgentSessionStore
{
    private readonly string _directory;

    public FileAgentSessionStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        if (!Directory.Exists(_directory))
            PlatformFs.EnsurePrivateDirectory(_directory);
    }

    public string GetLogPath(string sessionId) =>
        CheckLogPath(Path.Combine(_directory, ValidateSessionId(sessionId) + ".jsonl"));

    // An empty journal makes a newly created project selectable even before the first turn.
    public string CreateLog(string sessionId)
    {
        var path = GetLogPath(sessionId);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, options);
        return path;
    }

    /// <summary>Create an independent phone journal only after local confirmation. Never bind the mirror.</summary>
    public string ForkIntoNewProject(SessionMirror mirror, bool trustConfirmed, CancellationToken ct = default)
    {
        if (!trustConfirmed) throw new UnauthorizedAccessException("请先在手机上确认来源和新项目。");
        ct.ThrowIfCancellationRequested();
        var messages = SessionHandoff.Prepare(mirror.Events, mirror.AssetsDirectory, mirror.HostId, mirror.SessionId);
        var id = Guid.NewGuid().ToString("N");
        var final = GetLogPath(id);
        // Both renames are on the private volume. The session list discovers the log only after its images exist.
        var local = Path.Combine(_directory, ".import-" + id);
        if (Directory.Exists(local) || PlatformFs.IsSymlinkOrReparsePoint(local)) throw new IOException("临时目录已存在。");
        PlatformFs.EnsurePrivateDirectory(local);
        var publishedAssets = false;
        try
        {
            var source = new FileAgentSessionStore(local).CreateLog(id);
            var engine = new PureCSharpAgentEngine();
            engine.Events.Bind(source);
            engine.RestoreHistory([new(PureAgentRole.System, FuFuJiiiAgentSession.ProjectPrompt), .. messages]);
            if (engine.Events.Frame is not null) throw new InvalidDataException("不能继承源宿主上下文帧。");
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(source + ".assets"))
            {
                Directory.Move(source + ".assets", final + ".assets");
                publishedAssets = true;
            }
            File.Move(source, final);
            return id;
        }
        catch
        {
            if (publishedAssets) Directory.Delete(final + ".assets", true);
            throw;
        }
        finally
        {
            try { Directory.Delete(local, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Trace.TraceWarning("Unable to remove an import staging directory."); }
        }
    }

    public IReadOnlyList<AgentSessionSummary> ListSessions()
    {
        var sessions = new List<AgentSessionSummary>();
        foreach (var path in Directory.EnumerateFiles(_directory, "*.jsonl", SearchOption.TopDirectoryOnly))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (!IsSessionId(id) || Path.GetFileName(path) != id + ".jsonl")
                continue;

            long updatedAtMs = 0;
            try
            {
                // Listing must never recover a torn tail. Bind owns recovery and its user-visible notice.
                CheckLogPath(path);
                updatedAtMs = new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds();
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var summary = KernelEventLog.InspectSummary(stream);
                // A complete JSON object without its final LF parses successfully but still needs Bind.
                string? notice = null;
                if (stream.Position > 0)
                {
                    stream.Seek(-1, SeekOrigin.Current);
                    if (stream.ReadByte() != '\n') notice = "日志末行缺少换行，请打开会话检查。";
                }
                sessions.Add(new(id, TitleFrom(summary.FirstUserText), updatedAtMs, notice));
            }
            // Utf8JsonReader.GetString also throws InvalidOperationException for invalid UTF-8 or surrogates.
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                                               or JsonException or InvalidOperationException)
            {
                var reason = error is JsonException or InvalidDataException or InvalidOperationException
                    ? "会话日志格式异常，已保留原文件，可打开会话检查。"
                    : "无法读取会话日志，已保留原文件。";
                sessions.Add(new(id, $"异常会话 {id[..8]}", updatedAtMs, reason));
            }
        }
        return sessions.OrderByDescending(s => s.UpdatedAtMs).ThenBy(s => s.SessionId, StringComparer.Ordinal).ToArray();
    }

    private static bool IsSessionId(string id) =>
        Guid.TryParseExact(id, "N", out var guid) && guid != Guid.Empty && id == guid.ToString("N");

    internal static string ValidateSessionId(string sessionId) => IsSessionId(sessionId)
        ? sessionId
        : throw new ArgumentException("会话 ID 必须是非空的 32 位小写 GUID。", nameof(sessionId));

    internal static string CheckLogPath(string path)
    {
        if (PlatformFs.IsSymlinkOrReparsePoint(path) || PlatformFs.IsSymlinkOrReparsePoint(path + ".assets") ||
            Directory.Exists(path) || File.Exists(path + ".assets") || PlatformFs.TryGetNonRegularFileKind(path, out _))
            throw new InvalidDataException("会话日志或资产目录路径无效。");
        return path;
    }

    // The kernel resolves each leaf against the journal's .assets folder. Do not send a dangling or linked file.
    internal static void CheckAttachments(IReadOnlyList<PureAgentMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message.Images is null) continue;
            foreach (var image in message.Images)
            {
                if (image.FilePath is not { } path) continue;
                if (!File.Exists(path) || PlatformFs.IsSymlinkOrReparsePoint(path) || PlatformFs.TryGetNonRegularFileKind(path, out _))
                    throw new InvalidDataException("会话图片丢失或引用无效，已保留原日志。");
            }
        }
    }

    internal static string TitleFrom(string? firstUserText)
    {
        var text = firstUserText?.Trim();
        if (string.IsNullOrEmpty(text)) return "新对话";
        if (text.Length <= 28) return text;
        return text[..(char.IsHighSurrogate(text[27]) ? 27 : 28)] + "…";
    }
}
