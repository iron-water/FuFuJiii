using System.Text;
using System.Text.Json;
using FuFuJiii.Core.Storage;

namespace FuFuJiii.Core.Agent;

/// <summary>
/// Atomic local persistence for agent conversations:
/// schemaVersion=1, max 20 sessions, max 120 messages/session, max 384 KiB file size.
/// Strips any pending proposals, confirmation tokens, or local-only private data.
/// </summary>
public sealed class FileAgentSessionStore
{
    public const int SchemaVersion = 1;
    public const int MaxSessions = 20;
    public const int MaxMessagesPerSession = 120;
    public const int MaxFileBytes = 384 * 1024;
    public const int MaxMessageChars = 8_000;

    private sealed record StoreEnvelope(int SchemaVersion, List<AgentSessionRecord> Sessions);

    private readonly string _filePath;
    private readonly object _gate = new();

    public FileAgentSessionStore(string filePath) => _filePath = filePath;

    public IReadOnlyList<AgentSessionRecord> ListSessions()
    {
        lock (_gate)
            return ReadUnlocked().OrderByDescending(static s => s.UpdatedAtMs).ToList();
    }

    public AgentSessionRecord? LoadSession(string sessionId)
    {
        lock (_gate)
            return ReadUnlocked().FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
    }

    public void SaveSession(AgentSessionRecord record)
    {
        var sanitized = Sanitize(record);
        lock (_gate)
        {
            var sessions = ReadUnlocked();
            sessions.RemoveAll(s => string.Equals(s.SessionId, sanitized.SessionId, StringComparison.Ordinal));
            sessions.Insert(0, sanitized);
            sessions = sessions.OrderByDescending(static s => s.UpdatedAtMs).Take(MaxSessions).ToList();
            WriteUnlocked(sessions);
        }
    }

    public void DeleteSession(string sessionId)
    {
        lock (_gate)
        {
            var sessions = ReadUnlocked();
            if (sessions.RemoveAll(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal)) > 0)
                WriteUnlocked(sessions);
        }
    }

    private static AgentSessionRecord Sanitize(AgentSessionRecord record)
    {
        var safeTitle = (record.Title ?? "新对话").Trim();
        if (safeTitle.Length == 0) safeTitle = "新对话";
        if (safeTitle.Length > 80) safeTitle = safeTitle[..80];

        var safeMessages = record.Messages
            .Where(static m => m.Role is "user" or "assistant" or "tool")
            .TakeLast(MaxMessagesPerSession)
            .Select(static m => new PersistedChatMessage(
                m.Role,
                m.Content.Length > MaxMessageChars ? m.Content[..MaxMessageChars] : m.Content,
                m.TimestampMs,
                m.ToolName,
                m.ToolOk))
            .ToList();

        return new AgentSessionRecord(record.SessionId, safeTitle, record.CreatedAtMs, record.UpdatedAtMs, safeMessages);
    }

    private List<AgentSessionRecord> ReadUnlocked()
    {
        if (!File.Exists(_filePath))
            return [];
        try
        {
            var info = new FileInfo(_filePath);
            if (info.Length > MaxFileBytes)
                return [];
            var json = File.ReadAllText(_filePath, Encoding.UTF8);
            var env = JsonSerializer.Deserialize<StoreEnvelope>(json, FuFuJiiiJson.Compact);
            if (env is null || env.SchemaVersion != SchemaVersion || env.Sessions is null)
                return [];
            return env.Sessions;
        }
        catch
        {
            return [];
        }
    }

    private void WriteUnlocked(List<AgentSessionRecord> sessions)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        byte[] bytes;
        while (true)
        {
            bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new StoreEnvelope(SchemaVersion, sessions), FuFuJiiiJson.Compact));
            if (bytes.Length <= MaxFileBytes || sessions.Count <= 1)
                break;
            sessions.RemoveAt(sessions.Count - 1);
        }

        while (bytes.Length > MaxFileBytes && sessions.Count == 1 && sessions[0].Messages.Count > 1)
        {
            var trimmed = sessions[0] with { Messages = sessions[0].Messages.Skip(1).ToList() };
            sessions[0] = trimmed;
            bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new StoreEnvelope(SchemaVersion, sessions), FuFuJiiiJson.Compact));
        }

        var staging = _filePath + ".tmp";
        try
        {
            using (var fs = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(staging, _filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(staging))
                File.Delete(staging);
        }
    }
}
