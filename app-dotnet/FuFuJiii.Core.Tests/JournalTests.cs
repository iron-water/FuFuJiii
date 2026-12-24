using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuJiii.Core.Agent;
using Xunit;
using static FuFuJiii.Core.Tests.AgentCoreTests;

namespace FuFuJiii.Core.Tests;

public sealed class JournalTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("fufujiii-journal-");
    private readonly string _id = Guid.NewGuid().ToString("N");
    private FileAgentSessionStore Store => new(_directory.FullName);
    private string LogPath => Store.GetLogPath(_id);

    public void Dispose() => _directory.Delete(recursive: true);

    private KernelEventLog Seed(params PureAgentMessage[] messages)
    {
        var log = new KernelEventLog();
        log.Bind(LogPath);
        log.Append(new("message", new(PureAgentRole.System, FuFuJiiiAgentSession.SystemPrompt)));
        foreach (var message in messages)
            log.Append(new("message", message));
        return log;
    }

    [Fact]
    public void Store_OnlyAcceptsCanonicalSessionFiles()
    {
        var store = Store;
        var session = CreateSession(new RecordingModel());
        Assert.Equal(Guid.ParseExact(session.SessionId, "N").ToString("N"), session.SessionId);
        Assert.Equal(Path.Combine(_directory.FullName, _id + ".jsonl"), store.GetLogPath(_id));
        foreach (var invalid in new[] { "", "../escape", "..\\escape", "C:\\escape", Guid.Empty.ToString("N"),
            Guid.Parse(_id).ToString("D"), _id + " ", _id + ".jsonl", new string('A', 32), new string('g', 32) })
            Assert.Throws<ArgumentException>(() => store.GetLogPath(invalid));
        Assert.Throws<ArgumentException>(() => CreateSession(new RecordingModel(), "../escape"));
        Assert.Throws<ArgumentException>(() => CreateSession(new RecordingModel(), Guid.NewGuid().ToString("N"), LogPath));

        File.WriteAllText(Path.Combine(_directory.FullName, "unrelated.jsonl"), "invalid");
        File.WriteAllText(LogPath + ".bak", "backup");
        Directory.CreateDirectory(LogPath + ".assets");
        File.WriteAllText(Path.Combine(LogPath + ".assets", _id + ".jsonl"), "asset");
        Assert.Empty(store.ListSessions());
    }

    [Fact]
    public void NewJournal_IsListedBeforeFirstTurnAndDoesNotOverwriteAnExistingFile()
    {
        Assert.Equal(LogPath, Store.CreateLog(_id));
        var row = Assert.Single(Store.ListSessions());
        Assert.Equal(_id, row.SessionId);
        Assert.Equal("新对话", row.Title);
        Assert.Null(row.Error);
        Seed(new PureAgentMessage(PureAgentRole.User, "first"));
        var original = File.ReadAllBytes(LogPath);
        Assert.Throws<IOException>(() => Store.CreateLog(_id));
        Assert.Equal(original, File.ReadAllBytes(LogPath));
    }

    [Fact]
    public async Task Session_IgnoresOldPreviewAndSeedsOnceAfterCrashBeforeFirstMessage()
    {
        var preview = Path.Combine(_directory.FullName, "agent-sessions.json");
        File.WriteAllText(preview, $$$"""
            {"schemaVersion":1,"sessions":[{"sessionId":"{{{_id}}}","title":"old title","createdAtMs":1,"updatedAtMs":2,
            "messages":[{"role":"user","content":"old question","timestampMs":1},{"role":"assistant","content":"old answer","timestampMs":2}]}]}
            """);
        var original = File.ReadAllBytes(preview);
        Assert.Empty(Store.ListSessions());
        var journal = new KernelEventLog();
        journal.Bind(LogPath);
        journal.Append(new("turn-started"));

        var model = new RecordingModel();
        var session = CreateSession(model, _id, LogPath);
        Assert.Empty(session.Messages);
        await session.SendAsync("new question", new());
        await session.SendAsync("follow up", new());
        Assert.Equal([2, 4], model.Requests.Select(messages => messages.Length));
        Assert.Equal([FuFuJiiiAgentSession.SystemPrompt, "new question", "answer-1", "follow up"],
            model.Requests[^1].Select(m => m.Content));
        Assert.Equal("new question", Assert.Single(Store.ListSessions()).Title);
        Assert.Equal(original, File.ReadAllBytes(preview));
    }

    [Fact]
    public async Task Store_BrokenMiddleEventIsReportedWithoutChangingItOrHidingHealthySessions()
    {
        Seed(new(PureAgentRole.User, "broken"), new(PureAgentRole.Assistant, "reply"));
        var lines = File.ReadAllLines(LogPath);
        File.WriteAllLines(LogPath, new[] { lines[0], lines[2] }); // Missing sequence 2.
        var before = File.ReadAllBytes(LogPath);
        var healthyId = Guid.NewGuid().ToString("N");
        var healthyPath = Store.GetLogPath(healthyId);
        await CreateSession(new RecordingModel(), healthyId, healthyPath).SendAsync("healthy", new());
        File.SetLastWriteTimeUtc(LogPath, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var entries = Store.ListSessions();
        Assert.Equal([healthyId, _id], entries.Select(item => item.SessionId));
        Assert.Null(entries[0].Error);
        Assert.Equal("healthy", entries[0].Title);
        Assert.False(string.IsNullOrWhiteSpace(entries[1].Error));
        Assert.Throws<InvalidDataException>(() => CreateSession(new RecordingModel(), _id, LogPath));
        await CreateSession(new RecordingModel(), healthyId, healthyPath).SendAsync("still healthy", new());
        Assert.Equal(before, File.ReadAllBytes(LogPath));
        Assert.Empty(_directory.GetFiles("*.bak"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListIsReadOnly_OpeningUnterminatedTailSurfacesKernelNoticeAndPreservesBackup(bool completeJson)
    {
        await CreateSession(new RecordingModel(), _id, LogPath).SendAsync("before crash", new());
        var prefix = File.ReadAllBytes(LogPath);
        if (completeJson)
            File.WriteAllBytes(LogPath, prefix[..^1]);
        else
            File.AppendAllText(LogPath, "{\"Kind\":\"message\",\"Message\":{");
        var torn = File.ReadAllBytes(LogPath);
        var item = Assert.Single(Store.ListSessions());
        Assert.False(string.IsNullOrWhiteSpace(item.Error));
        if (completeJson) Assert.Equal("before crash", item.Title);
        Assert.Equal(torn, File.ReadAllBytes(LogPath));
        Assert.Empty(_directory.GetFiles("*.bak"));

        var resumed = CreateSession(new RecordingModel(), item.SessionId, Store.GetLogPath(item.SessionId));
        Assert.False(string.IsNullOrWhiteSpace(resumed.RecoveryNotice));
        Assert.Equal(prefix, File.ReadAllBytes(LogPath));
        Assert.Equal(torn, File.ReadAllBytes(Assert.Single(_directory.GetFiles("*.bak")).FullName));
        await resumed.SendAsync("continue", new());
        Assert.Null(Assert.Single(Store.ListSessions()).Error);
        Assert.Equal(5, CreateSession(new RecordingModel(), _id, LogPath).Messages.Count);
    }

    [Fact]
    public async Task Session_ReopensExternalImagesAndFullKernelMetadata()
    {
        const string image = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=";
        var user = new PureAgentMessage(PureAgentRole.User, "photo", Images: [new(image, "image/png")]);
        var assistant = new PureAgentMessage(PureAgentRole.Assistant, "checking",
            ToolCalls: [new("c1", "device.status", "{}")], Usage: new(123, 7, 130))
        {
            ReasoningContent = "reasoning",
            ProviderState = "{\"api\":\"sample\"}",
            WebSearches = [new("s1", "sample query", true)],
        };
        var tool = new PureAgentMessage(PureAgentRole.Tool, "interrupted", ToolCallId: "c1")
            { ToolIsError = true, ToolCancelled = true, ToolExitCode = 137 };
        Seed(user, assistant, tool, new(PureAgentRole.User, "note") { Origin = PureAgentMessage.OriginKernelNote });
        Assert.DoesNotContain(image, File.ReadAllText(LogPath));
        var asset = Assert.Single(Directory.GetFiles(LogPath + ".assets"));
        var model = new RecordingModel();
        var session = CreateSession(model, _id, LogPath);
        var messages = session.Messages;
        var attachment = Assert.Single(messages[1].Images!);
        Assert.Equal(asset, attachment.FilePath);
        Assert.Equal(image, SessionImageStore.Resolve(attachment));
        Assert.Equal(user.EntryId, messages[1].EntryId);
        Assert.Equal(assistant.Usage, messages[2].Usage);
        Assert.Equal(assistant.ReasoningContent, messages[2].ReasoningContent);
        Assert.Equal(assistant.ProviderState, messages[2].ProviderState);
        Assert.Equal("sample query", Assert.Single(messages[2].WebSearches!).Query);
        Assert.Equal(tool, messages[3]);
        Assert.Equal(PureAgentMessage.OriginKernelNote, messages[4].Origin);
        await session.SendAsync("next", new());
        var request = Assert.Single(model.Requests);
        Assert.Equal(assistant.ProviderState, request[2].ProviderState);
        Assert.Equal(asset, Assert.Single(request[1].Images!).FilePath);
    }

    [Fact]
    public void Session_MissingAssetRejectsReopenWithoutChangingJournal()
    {
        Seed(new PureAgentMessage(PureAgentRole.User, "image", Images: [new("AQID", "image/png")]));
        var before = File.ReadAllBytes(LogPath);
        File.Delete(Assert.Single(Directory.GetFiles(LogPath + ".assets")));
        Assert.Throws<InvalidDataException>(() => CreateSession(new RecordingModel(), _id, LogPath));
        Assert.Equal(before, File.ReadAllBytes(LogPath));
    }

    [Fact]
    public async Task Session_InterruptedBatchRecoversReceiptsAndMarksUnknownWritesWithoutDispatch()
    {
        PureToolCall saved = new("a", "device.status", "{}");
        PureToolCall dispatched = new("b", "supervision.set_enabled", "{\"enabled\":true}");
        PureToolCall pending = new("c", "sandbox.install", "{}");
        var batch = new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: [saved, dispatched, pending]);
        var log = Seed(new(PureAgentRole.User, "start"), batch);
        log.Append(new("result", Call: saved, Result: new(saved.Id, true, "actual result")) { BatchId = batch.EntryId });
        log.Append(new("dispatched", Call: dispatched) { BatchId = batch.EntryId });
        var before = File.ReadAllBytes(LogPath);
        var model = new RecordingModel();
        var session = CreateSession(model, _id, LogPath);
        var observed = new List<AgentToolResult>();
        session.OnToolResult += observed.Add;
        Assert.Equal(before, File.ReadAllBytes(LogPath));
        var result = await session.SendAsync("next", new());
        Assert.Empty(observed);
        Assert.Empty(result.ToolResults);
        var messages = Assert.Single(model.Requests);
        Assert.Equal(["a", "b", "c"], messages.Where(m => m.Role == PureAgentRole.Tool).Select(m => m.ToolCallId));
        Assert.Equal("actual result", messages[3].Content);
        Assert.Contains("完成状态未知", messages[4].Content);
        Assert.True(messages[5].ToolCancelled);
        Assert.Equal("next", messages[6].Content);
        var reopened = CreateSession(new RecordingModel(), _id, LogPath);
        Assert.Equal(session.Messages.Select(m => m.EntryId), reopened.Messages.Select(m => m.EntryId));
        Assert.Equal(3, reopened.Messages.Count(m => m.Role == PureAgentRole.Tool));
    }

    [Fact]
    public void Store_RebuildsBeyondLegacySessionMessageAndByteLimits()
    {
        var large = new string('x', 400 * 1024);
        var log = new KernelEventLog();
        log.Append(new("message", new(PureAgentRole.System, FuFuJiiiAgentSession.SystemPrompt)));
        log.Append(new("message", new(PureAgentRole.User, "first")));
        log.Append(new("message", new(PureAgentRole.Assistant, large)));
        for (var i = 0; i < 60; i++)
        {
            log.Append(new("message", new(PureAgentRole.User, $"question-{i}")));
            log.Append(new("message", new(PureAgentRole.Assistant, $"answer-{i}")));
        }
        File.WriteAllLines(LogPath, log.Read().Select(entry => JsonSerializer.Serialize(entry)));
        var store = Store;
        var line = JsonSerializer.Serialize(log.Read()[0]);
        for (var i = 0; i < 20; i++)
            File.WriteAllText(store.GetLogPath(Guid.NewGuid().ToString("N")), line + "\n");

        var index = Store.ListSessions();
        Assert.Equal(21, index.Count);
        Assert.All(index, item => Assert.Null(item.Error));
        Assert.Equal("first", Assert.Single(index, item => item.SessionId == _id).Title);
        var session = CreateSession(new RecordingModel(), _id, LogPath);
        Assert.Equal(123, session.Messages.Count);
        Assert.Equal(large, session.Messages[2].Content);
        Assert.Equal("answer-59", session.Messages[^1].Content);
    }

    [Fact]
    public async Task ModelSwitch_KeepsHistoryAndChangesTheClientModelAndContextTogether()
    {
        var first = new RecordingModel();
        var session = CreateSession(first, _id, LogPath, (_, _) => Task.FromResult<long?>(32000));
        await session.SendAsync("one", new());
        var ids = session.Messages.Select(m => m.EntryId).ToArray();
        var second = new RecordingModel();
        await session.UpdateModelClientAsync(second, "second", (model, _) =>
            Task.FromResult<long?>(model == "second" ? 64000 : null));
        Assert.Equal(ids, session.Messages.Select(m => m.EntryId));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.UpdateModelClientAsync(first, "cancelled", new CancellationToken(canceled: true)));
        await session.SendAsync("two", new());
        Assert.Single(first.Requests);
        Assert.Equal("second", Assert.Single(second.ModelIds));
        var messages = Assert.Single(second.Requests);
        Assert.Equal(ids, messages.Take(ids.Length).Select(m => m.EntryId));
        Assert.Equal("two", messages[^1].Content);
        Assert.Equal(_id, session.SessionId);
        Assert.Equal("one", session.Title);

        var third = new RecordingModel();
        await session.UpdateModelClientAsync(third, "third");
        await session.SendAsync("three", new());
        Assert.Equal("third", Assert.Single(third.ModelIds));
        Assert.Equal(6, Assert.Single(third.Requests).Length);
        using var stream = File.OpenRead(LogPath);
        var journal = KernelEventLog.Parse(stream);
        Assert.Equal(new long?[] { 32000, 64000, null },
            journal.Where(e => e.Kind == "model-request").Select(e => e.Request?.CapacityTokens));
        Assert.Equal(["recording", "second", "third"], journal.Where(e => e.Frame != null).Select(e => e.Frame!.Model));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContextWindow_TriggersKernelToolPruningOrSummaryWithoutReplacingTranscript(bool largeTool)
    {
        var large = new string('x', 16_000);
        var log = Seed(new PureAgentMessage(PureAgentRole.User, "first"));
        if (largeTool)
        {
            log.Append(new("message", new(PureAgentRole.Assistant, "", ToolCalls: [new("t", "device.status", "{}")])));
            log.Append(new("message", new(PureAgentRole.Tool, large, ToolCallId: "t")));
        }
        log.Append(new("message", new(PureAgentRole.Assistant, largeTool ? "done" : large)));
        for (var i = 0; i < 5; i++)
        {
            log.Append(new("message", new(PureAgentRole.User, $"later-{i}")));
            log.Append(new("message", new(PureAgentRole.Assistant, "ok")));
        }

        var model = new RecordingModel();
        var session = CreateSession(model, _id, LogPath, (_, _) => Task.FromResult<long?>(4096));
        await session.SendAsync("continue", new());
        // L1 folds the old tool result locally. L2 needs one extra model request for a summary.
        Assert.Equal(largeTool ? 1 : 2, model.Requests.Count);
        var request = model.Requests[^1];
        Assert.DoesNotContain(request, m => m.Content == large);
        Assert.Equal("continue", request[^1].Content);
        if (largeTool)
            Assert.Equal("t", Assert.Single(request, m => m.Role == PureAgentRole.Tool).ToolCallId);
        else
            Assert.Contains(request, m => m.Content.Contains("answer-1", StringComparison.Ordinal));
        Assert.Single(session.Messages, m => m.Content == large);
        var next = new RecordingModel();
        var reopened = CreateSession(next, _id, LogPath);
        Assert.Equal(session.Messages.Select(m => m.EntryId), reopened.Messages.Select(m => m.EntryId));
        Assert.Single(reopened.Messages, m => m.Content == large);
        await reopened.SendAsync("after restart", new());
        Assert.DoesNotContain(Assert.Single(next.Requests), m => m.Content == large);
    }
}
