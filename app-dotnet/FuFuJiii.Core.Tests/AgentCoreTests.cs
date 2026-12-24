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
    public void MinisProviderConfig_ImportsHttpEndpointAndModels()
    {
        var config = MinisProviderConfigParser.Parse("""
            {
              "label": "Test Provider",
              "providerType": "openAI",
              "credentialType": "apiKey",
              "customBaseURL": "http://models.example.test:3425/v1",
              "appendV1Suffix": false,
              "models": [
                {"modelId":"alpha","displayName":"Alpha","isHidden":false},
                {"modelId":"hidden","displayName":"Hidden","isHidden":true}
              ]
            }
            """);

        Assert.Equal(ModelProtocolKind.OpenAiCompatible, config.Protocol);
        Assert.Equal("http://models.example.test:3425/v1", config.EffectiveBaseUrl);
        Assert.Equal("alpha", Assert.Single(config.Models, model => !model.IsHidden).ModelId);
        Assert.Equal("hidden", Assert.Single(config.Models, model => model.IsHidden).ModelId);
    }

    [Fact]
    public void ModelEndpoint_AllowsHttpAndRejectsCredentialsOrFragments()
    {
        Assert.Equal("http://127.0.0.1:3425/v1", FuFuJiiiModelEndpoint.NormalizeBaseUrl("http://127.0.0.1:3425", appendV1Suffix: true));
        Assert.Equal("http://127.0.0.1:3425/v1", FuFuJiiiModelEndpoint.NormalizeBaseUrl("http://127.0.0.1:3425/v1/", appendV1Suffix: true));
        Assert.Equal("https://example.test/base", FuFuJiiiModelEndpoint.NormalizeBaseUrl("https://example.test/base"));
        Assert.Throws<ArgumentException>(() => FuFuJiiiModelEndpoint.NormalizeBaseUrl("http://user@example.test"));
        Assert.Throws<ArgumentException>(() => FuFuJiiiModelEndpoint.NormalizeBaseUrl("http://example.test/path?token=secret"));
        Assert.Throws<ArgumentException>(() => FuFuJiiiModelEndpoint.NormalizeBaseUrl("ftp://example.test"));
        Assert.Equal("http://example.test/v1", FuFuJiiiModelEndpoint.CatalogBaseUrl(
            "http://example.test/v1/chat/completions", ModelProtocolKind.OpenAiCompatible));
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

            var session = new FuFuJiiiAgentSession(
                new FuFuJiiiOfflineDemoModel(),
                "fufujiii-offline-demo",
                runner,
                (_, _) => Task.FromResult(ProposalDecision.Approved));

            var result = await session.SendAsync(FuFuJiiiOfflineDemoModel.DemoSupervisionPrompt, new NativeAgentCallbacks());
            Assert.NotEmpty(result.ToolResults);
            Assert.True(result.ToolResults[0].Success, result.ToolResults[0].Content);
            Assert.False(string.IsNullOrWhiteSpace(result.Response.Text));
            Assert.Single(supStore.GetSnapshot().Rules);
            Assert.Equal("明早读书", supStore.GetSnapshot().Rules[0].Title);

            var store = new FileAgentSessionStore(Path.Combine(temp, "sessions.json"));
            store.SaveSession(session.ToRecord());
            var loaded = store.LoadSession(session.SessionId);
            Assert.NotNull(loaded);
            Assert.True(loaded!.Messages.Count >= 3);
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
