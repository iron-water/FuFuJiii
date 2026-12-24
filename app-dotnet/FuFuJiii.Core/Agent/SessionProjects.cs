using FuFuJiii.Core.Storage;

namespace FuFuJiii.Core.Agent;

public sealed record SessionProject(string Id, string Name);

/// <summary>Local navigation metadata only. Messages and attachments live in the kernel journal.</summary>
public sealed class SessionProjects(IKeyValueStore store)
{
    private const string DefaultKey = "defaultProject";
    private const string SelectedKey = "selectedSession";
    private const string PinnedKey = "pinnedSession";
    private readonly object _gate = new();

    public string? Pinned => store.GetString(PinnedKey);
    public string? StartupSession => Pinned ?? store.GetString(SelectedKey);

    public SessionProject Default
    {
        get
        {
            lock (_gate)
            {
                if (store.GetString(DefaultKey) is { } id) return ReadProject(id);
                var project = Create("默认项目");
                Save(new() { [DefaultKey] = project.Id, ["name/" + project.Id] = project.Name });
                return project;
            }
        }
    }

    public static SessionProject Create(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
            throw new ArgumentException("请输入有效的项目名称。", nameof(name));
        return new(Guid.NewGuid().ToString(), name.Trim());
    }

    public SessionProject ForSession(string sessionId)
    {
        lock (_gate)
        {
            var id = store.GetString("project/" + FileAgentSessionStore.ValidateSessionId(sessionId));
            if (id is not null) return ReadProject(id);
            // An orphaned log must not silently acquire access to another project's files.
            return new(Guid.ParseExact(sessionId, "N").ToString(), "独立会话 " + sessionId[..8]);
        }
    }

    public IReadOnlyList<(SessionProject Project, AgentSessionSummary Session)> GroupSessions(
        IReadOnlyList<AgentSessionSummary> sessions)
    {
        lock (_gate)
        {
            var pinned = Pinned;
            var rows = new List<(SessionProject Project, AgentSessionSummary Session)>();
            foreach (var session in sessions)
            {
                try { rows.Add((ForSession(session.SessionId), session)); }
                catch (InvalidDataException ex)
                {
                    rows.Add((new(session.SessionId, "项目异常"), session with { Error = ex.Message }));
                }
            }
            // Preserve the journal's recency order within and across groups, except for the pinned conversation.
            return rows.OrderByDescending(row => row.Session.SessionId == pinned)
                .GroupBy(row => row.Project.Id).SelectMany(group => group).ToArray();
        }
    }

    public void Select(string sessionId, SessionProject project)
    {
        FileAgentSessionStore.ValidateSessionId(sessionId);
        if (!FuFuJiiiText.IsCanonicalUuid(project.Id) || string.IsNullOrWhiteSpace(project.Name))
            throw new InvalidDataException("项目标识或名称无效。");
        lock (_gate)
        {
            var key = "project/" + sessionId;
            if (store.GetString(key) is { } old && old != project.Id)
                throw new InvalidOperationException("不能将已有会话关联到其他项目。");
            Save(new() { [key] = project.Id, ["name/" + project.Id] = project.Name, [SelectedKey] = sessionId });
        }
    }

    public void TogglePin(string sessionId)
    {
        lock (_gate)
        {
            var id = FileAgentSessionStore.ValidateSessionId(sessionId);
            if (!store.ContainsKey("project/" + id)) throw new InvalidOperationException("请先打开会话。");
            Save(new() { [PinnedKey] = Pinned == id ? null : id });
        }
    }

    private SessionProject ReadProject(string id)
    {
        if (!FuFuJiiiText.IsCanonicalUuid(id) || store.GetString("name/" + id) is not { Length: > 0 } name)
            throw new InvalidDataException("本机项目记录损坏，原数据已保留。");
        return new(id, name);
    }

    private void Save(Dictionary<string, object?> fields)
    {
        if (!store.Commit(fields)) throw new IOException("无法保存项目或会话位置。");
    }
}
