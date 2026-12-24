using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Storage;
using Xunit;

namespace FuFuJiii.Core.Tests;

public sealed class SessionProjectsTests
{
    private readonly InMemoryKeyValueStore _store = new();
    private readonly string _first = Guid.NewGuid().ToString("N");
    private readonly string _second = Guid.NewGuid().ToString("N");
    private readonly string _third = Guid.NewGuid().ToString("N");

    [Fact]
    public void RestartPrefersPinnedSessionAndUnpinRestoresLastSelection()
    {
        var projects = new SessionProjects(_store);
        Assert.Null(projects.StartupSession);
        var original = projects.Default;
        var other = SessionProjects.Create(" 第二个项目 ");
        projects.Select(_first, original);
        projects.TogglePin(_first);
        projects.Select(_second, original);
        projects.Select(_third, other);
        var reopened = new SessionProjects(_store);
        Assert.Equal(original, reopened.Default);
        Assert.Equal(original, reopened.ForSession(_second));
        Assert.Equal("第二个项目", reopened.ForSession(_third).Name);
        Assert.Equal(_first, reopened.StartupSession);
        IReadOnlyList<AgentSessionSummary> journals = [new(_third, "3", 3), new(_second, "2", 2), new(_first, "1", 1)];
        Assert.Equal([_first, _second, _third], reopened.GroupSessions(journals).Select(row => row.Session.SessionId));
        reopened.TogglePin(_first);
        Assert.Equal(_third, new SessionProjects(_store).StartupSession);
        Assert.Equal([_third, _second, _first], reopened.GroupSessions(journals).Select(row => row.Session.SessionId));
    }

    [Fact]
    public void SelectionCannotMoveAnExistingSessionOrSilentlyShareOrphanedLogs()
    {
        var projects = new SessionProjects(_store);
        var project = projects.Default;
        projects.Select(_first, project);
        Assert.Throws<InvalidOperationException>(() => projects.Select(_first, SessionProjects.Create("不同项目")));
        Assert.Equal(project, projects.ForSession(_first));
        Assert.NotEqual(project, projects.ForSession(_second));
        Assert.NotEqual(projects.ForSession(_third), projects.ForSession(_second));
        Assert.Throws<ArgumentException>(() => projects.Select("../escape", project));
        Assert.Throws<InvalidDataException>(() => projects.Select(_second, new("../escape", "bad")));
        Assert.Throws<ArgumentException>(() => SessionProjects.Create("\n"));
        Assert.Throws<InvalidOperationException>(() => projects.TogglePin(_second));
        _store.FailNextCommit = true;
        Assert.Throws<IOException>(() => projects.Select(_third, project));
        Assert.Equal(_first, projects.StartupSession);
        Assert.NotEqual(project, projects.ForSession(_third));
    }

    [Fact]
    public void MissingProjectMetadataDoesNotMaskHealthyOrTornJournals()
    {
        var projects = new SessionProjects(_store);
        projects.Select(_first, projects.Default);
        _store.Commit(new Dictionary<string, object?> { ["project/" + _second] = Guid.NewGuid().ToString() });
        var rows = projects.GroupSessions([new(_second, "bad project", 2), new(_first, "torn tail", 1, "请打开检查")]);
        Assert.Equal(2, rows.Count);
        Assert.Throws<InvalidDataException>(() => projects.ForSession(_second));
        Assert.Contains("记录损坏", rows[0].Session.Error);
        Assert.Equal("请打开检查", rows[1].Session.Error);
        Assert.Equal(projects.Default, rows[1].Project);
    }
}
