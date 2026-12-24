using System.Text;
using FuFuCode.Core.Backend;
using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Momentum;
using FuFuJiii.Core.Notifications;
using FuFuJiii.Core.Sandbox;
using FuFuJiii.Core.Shizuku;
using FuFuJiii.Core.Storage;
using FuFuJiii.Core.Supervision;
using Xunit;

namespace FuFuJiii.Core.Tests;

public sealed class AgentCoreTests
{
    [Fact]
    public void MinisProviderConfig_ImportsHttpsEndpointAndModels()
    {
        var config = MinisProviderConfigParser.Parse("""
            {
              "label": "Test Provider",
              "providerType": "openAI",
              "credentialType": "apiKey",
              "customBaseURL": "https://models.example.test:3425/v1",
              "appendV1Suffix": false,
              "models": [
                {"modelId":"alpha","displayName":"Alpha","isHidden":false},
                {"modelId":"hidden","displayName":"Hidden","isHidden":true}
              ]
            }
            """);

        Assert.Equal(ModelProtocolKind.OpenAiCompatible, config.Protocol);
        Assert.Equal("https://models.example.test:3425/v1", config.EffectiveBaseUrl);
        Assert.Equal("alpha", Assert.Single(config.Models, model => !model.IsHidden).ModelId);
        Assert.Equal("hidden", Assert.Single(config.Models, model => model.IsHidden).ModelId);
    }

    [Fact]
    public void MinisProviderConfig_RejectsRemoteHttpOnImport()
    {
        Assert.Throws<ArgumentException>(() => MinisProviderConfigParser.Parse("""
            {"providerType":"openAI","customBaseURL":"http://models.example.test:3425/v1"}
            """));
    }

    [Fact]
    public void ModelEndpoint_AllowsHttpsOrLoopbackHttpAndRejectsCredentialsQueriesAndFragments()
    {
        Assert.Equal("http://127.0.0.1:3425/v1", FuFuJiiiModelEndpoint.NormalizeBaseUrl("http://127.0.0.1:3425", appendV1Suffix: true));
        Assert.Equal("http://127.0.0.1:3425/v1", FuFuJiiiModelEndpoint.NormalizeBaseUrl("http://127.0.0.1:3425/v1/", appendV1Suffix: true));
        Assert.Equal("https://example.test/base", FuFuJiiiModelEndpoint.NormalizeBaseUrl("https://example.test/base"));
        Assert.Throws<ArgumentException>(() => FuFuJiiiModelEndpoint.NormalizeBaseUrl("http://example.test/v1"));
        Assert.Throws<ArgumentException>(() => FuFuJiiiModelEndpoint.NormalizeBaseUrl("https://user@example.test"));
        Assert.Throws<ArgumentException>(() => FuFuJiiiModelEndpoint.NormalizeBaseUrl("https://example.test/path?token=secret"));
        Assert.Throws<ArgumentException>(() => FuFuJiiiModelEndpoint.NormalizeBaseUrl("https://example.test/path#fragment"));
        Assert.Throws<ArgumentException>(() => FuFuJiiiModelEndpoint.NormalizeBaseUrl("ftp://example.test"));
        Assert.Equal("https://example.test/v1", FuFuJiiiModelEndpoint.CatalogBaseUrl(
            "https://example.test/v1/chat/completions", ModelProtocolKind.OpenAiCompatible));
    }

    [Fact]
    public void Registry_HasAll20Tools_AndRejectsUnexpectedArguments()
    {
        var registry = new AgentToolRegistry();
        Assert.Equal(20, registry.Definitions.Count);
        Assert.Throws<AgentProtocolException>(() => registry.ParseAndValidate("id-1", "unknown.tool", "{}"));
        Assert.Throws<AgentProtocolException>(() => registry.ParseAndValidate("id-2", "sandbox.status", """{"extra":1}"""));
        Assert.Throws<AgentProtocolException>(() => registry.ParseAndValidate("id-3", "permission.open", """{"capability":"root"}"""));

        var valid = registry.ParseAndValidate("id-4", "sandbox.execute", """{"argv":["/bin/sh","-c","echo 1"]}""");
        Assert.Equal(".", valid.Arguments["cwd"]);
        Assert.Equal(30_000L, valid.Arguments["timeoutMs"]);
    }

    [Fact]
    public async Task ToolRunner_EnforcesConfirmation_Expiry_Stale_WriteBusy_AndPrivacy()
    {
        long now = 100_000;
        var supStore = new SupervisionStore(new InMemoryKeyValueStore(), () => now);
        var notifStore = new NotificationReplyStore(new InMemoryKeyValueStore(), () => now);
        var momStore = new MomentumStore(new InMemoryKeyValueStore(), () => now);
        notifStore.RecordReply("pub-secret", "r1", "提醒", "私密通知内容-SECRET-123");

        var ports = CreatePorts(supStore, notifStore, momStore);
        var runner = new AgentToolRunner(new AgentToolRegistry(), ports, () => now);

        var notifOutcome = await runner.StepAsync(new AgentToolCall("c1", "notification.summary", new Dictionary<string, object?>()));
        Assert.NotNull(notifOutcome.Result);
        Assert.True(notifOutcome.Result!.Ok);
        Assert.DoesNotContain("SECRET-123", notifOutcome.Result.ToModelJson());

        var propOutcome = await runner.StepAsync(new AgentToolCall("c2", "supervision.set_enabled",
            new Dictionary<string, object?> { ["enabled"] = true }));
        Assert.NotNull(propOutcome.PendingProposal);
        var busyOutcome = await runner.StepAsync(new AgentToolCall("c3", "supervision.set_enabled",
            new Dictionary<string, object?> { ["enabled"] = false }));
        Assert.Equal("write_busy", busyOutcome.Result!.ErrorCode);

        supStore.SetEnabled(true);
        var staleRes = await runner.ConfirmAsync(propOutcome.PendingProposal!.ProposalId, propOutcome.PendingProposal.ConfirmationToken);
        Assert.False(staleRes.Ok);
        Assert.Equal("stale", staleRes.ErrorCode);

        var expProp = await runner.StepAsync(new AgentToolCall("c4", "supervision.set_enabled",
            new Dictionary<string, object?> { ["enabled"] = false }));
        now += AgentToolRunner.ProposalTtlMs + 1;
        var expRes = await runner.ConfirmAsync(expProp.PendingProposal!.ProposalId, expProp.PendingProposal.ConfirmationToken);
        Assert.Equal("expired", expRes.ErrorCode);

        // Sandbox execute truncates output sent to model at <= 16 KiB while retaining full output locally
        var sbxProp = await runner.StepAsync(new AgentToolCall("c5", "sandbox.execute",
            new Dictionary<string, object?> { ["argv"] = new object?[] { "/bin/sh", "-c", "echo big" } }));
        var sbxRes = await runner.ConfirmAsync(sbxProp.PendingProposal!.ProposalId, sbxProp.PendingProposal.ConfirmationToken);
        Assert.True(sbxRes.Ok);
        Assert.True(Encoding.UTF8.GetByteCount((string)sbxRes.Facts["output"]!) <= AgentToolRunner.MaxSandboxModelOutputBytes);
        Assert.Equal(20_000, ((string)sbxRes.LocalOnlyData!["fullOutput"]!).Length);

        var guard = new AgentProgressGuard();
        guard.RecordOrThrow("sandbox.status", new Dictionary<string, object?>());
        guard.RecordOrThrow("sandbox.status", new Dictionary<string, object?>());
        var ex = Assert.Throws<AgentProtocolException>(() =>
            guard.RecordOrThrow("sandbox.status", new Dictionary<string, object?>()));
        Assert.Equal("tool_loop_detected", ex.Code);
    }

    [Fact]
    public async Task CancelledApprovalReleasesWriteGateAndDeadlineIsExclusive()
    {
        long time = 1000;
        var store = new SupervisionStore(new InMemoryKeyValueStore(), () => time);
        var ports = CreatePorts(store, new NotificationReplyStore(new InMemoryKeyValueStore()),
            new MomentumStore(new InMemoryKeyValueStore()));
        var runner = new AgentToolRunner(new AgentToolRegistry(), ports, () => time);
        var call = new AgentToolCall("toggle", "supervision.set_enabled", new Dictionary<string, object?> { ["enabled"] = true });
        var first = (await runner.StepAsync(call)).PendingProposal!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.ConfirmAsync(first.ProposalId,
            first.ConfirmationToken, new CancellationToken(canceled: true)));
        Assert.Null(runner.ActiveProposal);
        var next = (await runner.StepAsync(call)).PendingProposal!;
        time = next.ExpiresAtMs;
        Assert.Equal("expired", (await runner.ConfirmAsync(next.ProposalId, next.ConfirmationToken)).ErrorCode);
        Assert.False(store.GetSnapshot().Enabled);
    }

    [Fact]
    public async Task Session_SendsEachTurnOnce_EvenWhenUserRepeatsText()
    {
        var model = new RecordingModel();
        var session = CreateSession(model);

        await session.SendAsync("one", new NativeAgentCallbacks());
        await session.SendAsync("two", new NativeAgentCallbacks());
        await session.SendAsync("two", new NativeAgentCallbacks());

        Assert.Equal([2, 4, 6], model.Requests.Select(messages => messages.Length));
        var last = model.Requests[^1];
        Assert.Equal([FuFuJiiiAgentSession.SystemPrompt, "one", "answer-1", "two", "answer-2", "two"],
            last.Select(m => m.Content));
        Assert.Equal(last.Length, last.Select(m => m.EntryId).Distinct().Count());
        Assert.Single(session.Messages, m => m.Role == PureAgentRole.System);
        Assert.Equal(6, session.Messages.Count(m => m.Role != PureAgentRole.System));
        Assert.Equal("answer-3", session.Messages[^1].Content);
    }

    [Fact]
    public async Task Session_ReopensJournalWithToolPair_WithoutCallingToolAgain()
    {
        var temp = Directory.CreateTempSubdirectory("fufujiii-turns-");
        try
        {
            var path = new FileAgentSessionStore(temp.FullName).GetLogPath(Guid.NewGuid().ToString("N"));
            var firstModel = new RecordingModel(callDevice: true);
            var first = CreateSession(firstModel, eventLogPath: path);
            await first.SendAsync("check device", new NativeAgentCallbacks());
            Assert.Equal([2, 4], firstModel.Requests.Select(messages => messages.Length));

            var nextModel = new RecordingModel();
            var before = File.ReadAllBytes(path);
            var resumed = CreateSession(nextModel, first.SessionId, path);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Equal(first.Messages.Select(m => m.EntryId), resumed.Messages.Select(m => m.EntryId));
            Assert.Equal("check device", resumed.Title);
            Assert.Null(resumed.RecoveryNotice);
            var result = await resumed.SendAsync("continue", new NativeAgentCallbacks());

            Assert.Empty(result.ToolResults);
            var messages = Assert.Single(nextModel.Requests);
            Assert.Equal([PureAgentRole.System, PureAgentRole.User, PureAgentRole.Assistant, PureAgentRole.Tool,
                PureAgentRole.Assistant, PureAgentRole.User], messages.Select(m => m.Role));
            Assert.Equal(firstModel.Requests[^1].Select(m => m.EntryId), messages.Take(4).Select(m => m.EntryId));
            Assert.Equal("call-device", Assert.Single(messages[2].ToolCalls!).Id);
            Assert.Equal("call-device", messages[3].ToolCallId);
            Assert.Equal(firstModel.Requests[^1][3].Content, messages[3].Content);
            Assert.Equal("answer-2", messages[4].Content);
            Assert.Equal("continue", messages[5].Content);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Session_CancelledBeforeFirstSend_DoesNotSeedCancelledInput()
    {
        var model = new RecordingModel();
        var session = CreateSession(model);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.SendAsync("cancelled", new NativeAgentCallbacks(), new CancellationToken(canceled: true)));
        Assert.Empty(session.Messages);
        await session.SendAsync("accepted", new NativeAgentCallbacks());
        Assert.Equal([FuFuJiiiAgentSession.SystemPrompt, "accepted"], Assert.Single(model.Requests).Select(m => m.Content));
    }

    internal static AgentToolRunner CreateRunner() => new(new AgentToolRegistry(),
        CreatePorts(new SupervisionStore(new InMemoryKeyValueStore()),
            new NotificationReplyStore(new InMemoryKeyValueStore()), new MomentumStore(new InMemoryKeyValueStore())));

    internal static FuFuJiiiAgentSession CreateSession(IPureModelClient model, string? sessionId = null,
        string? eventLogPath = null, Func<string?, CancellationToken, Task<long?>>? contextLengthResolver = null)
    {
        return new FuFuJiiiAgentSession(model, "recording", CreateRunner(),
            (_, _) => Task.FromResult(ProposalDecision.Rejected), sessionId: sessionId, eventLogPath: eventLogPath,
            contextLengthResolver: contextLengthResolver);
    }

    internal sealed class RecordingModel(bool callDevice = false) : IPureModelClient
    {
        public List<PureAgentMessage[]> Requests { get; } = [];
        public List<string?> ModelIds { get; } = [];

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request.Messages.ToArray());
            ModelIds.Add(request.ModelId);
            if (callDevice && Requests.Count == 1)
                return Task.FromResult(PureModelResponse.FromToolCalls([new("call-device", "device.status", "{}")]));
            return Task.FromResult(PureModelResponse.FromText($"answer-{Requests.Count}"));
        }
    }

    [Fact]
    public async Task FuFuJiiiAgentSession_EndToEndWithFumoAndOfflineModel_PersistsSessions()
    {
        var temp = Path.Combine(Path.GetTempPath(), "fufujiii-sess-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var supStore = new SupervisionStore(new InMemoryKeyValueStore());
            var notifStore = new NotificationReplyStore(new InMemoryKeyValueStore());
            var momStore = new MomentumStore(new InMemoryKeyValueStore());
            var ports = CreatePorts(supStore, notifStore, momStore);
            var runner = new AgentToolRunner(new AgentToolRegistry(), ports);

            var store = new FileAgentSessionStore(temp);
            var id = Guid.NewGuid().ToString("N");
            var path = store.GetLogPath(id);
            string? token = null;
            var session = new FuFuJiiiAgentSession(
                new FuFuJiiiOfflineDemoModel(),
                "fufujiii-offline-demo",
                runner,
                (proposal, _) =>
                {
                    token = proposal.ConfirmationToken;
                    return Task.FromResult(ProposalDecision.Approved);
                }, sessionId: id, eventLogPath: path);

            var result = await session.SendAsync(FuFuJiiiOfflineDemoModel.DemoSupervisionPrompt, new NativeAgentCallbacks());
            Assert.NotEmpty(result.ToolResults);
            Assert.True(result.ToolResults[0].Success, result.ToolResults[0].Content);
            Assert.False(string.IsNullOrWhiteSpace(result.Response.Text));
            Assert.Single(supStore.GetSnapshot().Rules);
            Assert.Equal("明早读书", supStore.GetSnapshot().Rules[0].Title);

            var item = Assert.Single(store.ListSessions());
            Assert.Null(item.Error);
            Assert.Equal(session.SessionId, item.SessionId);
            Assert.Equal(session.Title, item.Title);
            Assert.False(string.IsNullOrEmpty(token));
            Assert.DoesNotContain(token, File.ReadAllText(path));
            var loaded = CreateSession(new RecordingModel(), item.SessionId, store.GetLogPath(item.SessionId));
            Assert.Equal(session.Messages.Select(m => m.EntryId), loaded.Messages.Select(m => m.EntryId));
            Assert.Equal(result.ToolResults[0].Content, Assert.Single(loaded.Messages, m => m.Role == PureAgentRole.Tool).Content);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static AgentPorts CreatePorts(SupervisionStore sup, NotificationReplyStore notif, MomentumStore mom) => new(
        new StoreSupervisionPort(sup),
        new StoreNotificationPort(notif),
        new StubDevicePort(),
        new StubUsagePort(),
        new StubShizukuPort(),
        new StubPermissionPort(),
        new StubSandboxPort(),
        new StoreMomentumPort(mom));

    private sealed class StubDevicePort : IAgentDevicePort
    {
        public Task<DeviceStatusSnapshot> GetDeviceStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(new DeviceStatusSnapshot("TestPhone", "FuFuJiii", 35, "arm64-v8a", true, true, false, true, false));
    }

    private sealed class StubUsagePort : IAgentUsagePort
    {
        public Task<UsageTodaySnapshot> GetTodayUsageAsync(CancellationToken ct = default) =>
            Task.FromResult(new UsageTodaySnapshot(true, 1_800_000, [new AppUsageEntry("com.demo.app", "Demo", 1_800_000)]));
    }

    private sealed class StubShizukuPort : IAgentShizukuPort
    {
        public Task<ShizukuSnapshot> GetStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(new ShizukuSnapshot("notRunning", true, false, null, null, null, new Dictionary<string, ShizukuPermission>()));
    }

    private sealed class StubPermissionPort : IAgentPermissionPort
    {
        public Task<bool> OpenCapabilitySettingsAsync(string capability, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class StubSandboxPort : IAgentSandboxPort
    {
        public Task<SandboxStatus> GetStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(new SandboxStatus("ready", "alpine-3.23.7-python-3.12.16-r1", "arm64-v8a", true, ["python3=3.12.16-r0"], null));
        public Task<SandboxStatus> InstallAsync(CancellationToken ct = default) => GetStatusAsync(ct);
        public Task<LedgerEntry> ExecuteAsync(string executionId, IReadOnlyList<string> argv, string cwd, long timeoutMs, CancellationToken ct = default) =>
            Task.FromResult(new LedgerEntry(new ExecutionKey(Guid.NewGuid().ToString(), executionId), "{}", "exited", 0,
                new OutputSnapshot(new string('A', 20_000), 0, false), 1, 2, "complete", null));
        public Task<LedgerEntry> CancelAsync(string executionId, CancellationToken ct = default) =>
            ExecuteAsync(executionId, [], ".", 1000, ct);
    }
}
