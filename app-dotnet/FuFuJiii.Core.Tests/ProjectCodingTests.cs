using System.Text;
using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Momentum;
using FuFuJiii.Core.Notifications;
using FuFuJiii.Core.Sandbox;
using FuFuJiii.Core.Storage;
using FuFuJiii.Core.Supervision;
using Xunit;

namespace FuFuJiii.Core.Tests;

public sealed class ProjectCodingTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("coding-tests-");
    private readonly List<AgentActionProposal> _seen = [];
    private readonly Sandbox _sandbox = new();
    private readonly ProjectWorkspace _project;
    public ProjectCodingTests() => _project = new ProjectWorkspace(Guid.NewGuid().ToString(), _dir.CreateSubdirectory("project").FullName);
    public void Dispose() => _dir.Delete(true);
    private Task<ProposalDecision> Allow(AgentActionProposal p, CancellationToken ct)
    {
        _seen.Add(p);
        return Task.FromResult(ProposalDecision.Approved);
    }
    private static PureToolCall Call(string name, object args) => new(Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(args));

    [Theory]
    [InlineData(SandboxMode.Plan, false, 0)]
    [InlineData(SandboxMode.Manual, true, 2)]
    [InlineData(SandboxMode.Auto, true, 1)]
    [InlineData(SandboxMode.Full, true, 0)]
    public async Task AuthorizationIsPerSelectionAndCommandsOnlyReachTheSandbox(SandboxMode mode, bool permitted, int approvals)
    {
        var session = new ProjectCodingSession(_project, _sandbox, Allow) { Mode = mode };
        Directory.CreateDirectory(Path.Combine(_project.Root, "src"));
        var write = await session.DispatchAsync(Call("write_file", new { path = "src/a.txt", content = "demo" }));
        Assert.Equal(permitted, write.Success);
        Assert.Equal(permitted, File.Exists(Path.Combine(_project.Root, "src", "a.txt")));
        var run = await session.DispatchAsync(Call("run_command", new { command = "printf 7", cwd = "/workspace/src", timeout_seconds = 12 }));
        Assert.Equal(permitted, run.Success);
        Assert.Equal(approvals, _seen.Count);
        Assert.All(_seen, p =>
        {
            Assert.NotNull(p.ReviewDetails);
            Assert.DoesNotContain("printf", p.Summary);
            Assert.DoesNotContain("demo", p.Summary);
            Assert.Equal(_project.ProjectId, p.BaselineFingerprint);
        });
        if (permitted)
        {
            Assert.Equal(["/bin/sh", "-c", "printf 7"], _sandbox.Argv);
            Assert.Equal("src", _sandbox.Cwd);
            Assert.Equal(12_000, _sandbox.Timeout);
            Assert.Equal(0, run.ExitCode);
            Assert.DoesNotContain("unpublished tail", run.Content);
            Assert.Contains("truncated=True", run.Content);
        }
        else Assert.Null(_sandbox.Argv);
        var other = new ProjectCodingSession(_project, _sandbox, Allow);
        Assert.Equal(SandboxMode.Manual, other.Mode);
        var list = await other.DispatchAsync(Call("list_dir", new { path = "/workspace/src" }));
        Assert.True(list.Success, list.Content);
        Assert.DoesNotContain(_project.Root, list.Content);
        Assert.Equal(approvals, _seen.Count);
    }

    [Fact]
    public async Task DenialCancellationAndChangingModeDuringConfirmationDoNotExecuteOrLeakTheGate()
    {
        var call = Call("write_file", new { path = "a.txt", content = "one" });
        var inbox = new ProposalInbox();
        var session = new ProjectCodingSession(_project, _sandbox, inbox.ConfirmAsync);
        var pending = session.DispatchAsync(call);
        var proposal = Assert.IsType<AgentActionProposal>(inbox.Pending);
        session.Mode = SandboxMode.Full;
        session.Mode = SandboxMode.Manual;
        Assert.True(inbox.Decide(proposal.ProposalId, ProposalDecision.Approved));
        Assert.False((await pending).Success);
        var denied = session.DispatchAsync(call);
        Assert.True(inbox.Decide(inbox.Pending!.ProposalId, ProposalDecision.Rejected));
        Assert.False((await denied).Success);
        using var stop = new CancellationTokenSource();
        var cancelled = session.DispatchAsync(call, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Null(inbox.Pending);
        Assert.Empty(Directory.GetFiles(_project.Root));
        var next = new ProjectCodingSession(_project, _sandbox, Allow);
        Assert.True((await next.DispatchAsync(call)).Success);
    }

    [Fact]
    public async Task ScopeAndCommandLimitsSurviveFullMode()
    {
        var session = new ProjectCodingSession(_project, _sandbox, Allow) { Mode = SandboxMode.Full };
        foreach (var arg in new object[] { new { cwd = "..", command = "pwd" }, new { command = "pwd", shell = "pwsh" },
                     new { command = "pwd", timeout_seconds = 301 }, new { command = "pwd", escalate = true } })
            Assert.False((await session.DispatchAsync(Call("run_command", arg))).Success);
        Assert.Null(_sandbox.Argv);
        Assert.False((await session.DispatchAsync(Call("write_file", new { path = "../cross", content = "outside" }))).Success);
        Assert.False(File.Exists(Path.Combine(_dir.FullName, "cross")));
        _sandbox.Exit = 23;
        var result = await session.DispatchAsync(Call("run_command", new { command = "exit 23" }));
        Assert.Equal(23, result.ExitCode);
        Assert.False(result.Success);
        Assert.Empty(_seen);
    }

    [Fact]
    public async Task FullModeStillAsksBeforeChangingAndroidAndOmitsTheLegacyExecutor()
    {
        var store = new SupervisionStore(new InMemoryKeyValueStore());
        var ports = new AgentPorts(new StoreSupervisionPort(store), new StoreNotificationPort(new NotificationReplyStore(new InMemoryKeyValueStore())),
            null!, null!, null!, null!, _sandbox, new StoreMomentumPort(new MomentumStore(new InMemoryKeyValueStore())));
        var runner = new AgentToolRunner(new(), ports);
        var project = new ProjectCodingSession(_project, _sandbox, Allow) { Mode = SandboxMode.Full };
        var model = new TestModel();
        var session = new FuFuJiiiAgentSession(model, "test", runner, Allow, coding: project);
        var result = await session.SendAsync("do work", new());
        Assert.Equal(2, result.ToolResults.Count);
        Assert.All(result.ToolResults, r => Assert.True(r.Success, r.Content));
        Assert.True(store.GetSnapshot().Enabled);
        Assert.Equal("supervision.set_enabled", Assert.Single(_seen).ToolName);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(_project.Root, "test.txt")));
        var dispatch = new FuFuJiiiPureToolDispatcher(runner, Allow, coding: project);
        Assert.False((await dispatch.DispatchAsync(Call("sandbox.execute", new { argv = new[] { "echo" } }))).Success);
        var install = await dispatch.DispatchAsync(Call("sandbox.install", new { }));
        Assert.True(install.Success);
        Assert.Equal("sandbox.install", _seen[1].ToolName);
        Assert.Null(_sandbox.Argv);
    }

    [Fact]
    public void ProgressUsesModelVisibleObservationsAndIgnoresChangingReceiptIds()
    {
        var guard = new AgentProgressGuard();
        for (var n = 0; n < 4; n++)
        {
            var call = new AgentToolCall(n.ToString(), "sandbox.status", new Dictionary<string, object?>());
            guard.RecordOrThrow(call.ToolName, call.Arguments);
            guard.Observe(call, new(call.ToolCallId, call.ToolName, true, "ok", "status", new Dictionary<string, object?> { ["count"] = Math.Min(n, 2) }));
        }
        Assert.Throws<AgentProtocolException>(() => guard.RecordOrThrow("sandbox.status", new Dictionary<string, object?>()));
    }

    private sealed class TestModel : IPureModelClient
    {
        private int _step;
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            Assert.DoesNotContain("sandbox.execute", request.ToolNames);
            Assert.Equal(7, request.ToolNames.Count(ProjectCodingSession.Handles));
            Assert.Equal(request.ToolNames, request.ToolDefinitions!.Select(d => d.Name));
            return Task.FromResult(_step++ switch
            {
                0 => PureModelResponse.FromToolCalls([Call("write_file", new { path = "test.txt", content = "hello" })]),
                1 => PureModelResponse.FromToolCalls([Call("supervision.set_enabled", new { enabled = true })]),
                _ => PureModelResponse.FromText("ok")
            });
        }
    }

    private sealed class Sandbox : IAgentSandboxPort
    {
        public IReadOnlyList<string>? Argv;
        public long Timeout;
        public string? Cwd;
        public int Exit;
        public Task<SandboxStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(new SandboxStatus("ready", "debian", "arm64-v8a", true, [], null));
        public Task<SandboxStatus> InstallAsync(CancellationToken ct = default) => GetStatusAsync(ct);
        public Task<LedgerEntry> CancelAsync(string executionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LedgerEntry> ExecuteAsync(string executionId, IReadOnlyList<string> argv, string cwd, long timeoutMs, CancellationToken ct = default)
        {
            (Argv, Cwd, Timeout) = (argv, cwd, timeoutMs);
            return Task.FromResult(new LedgerEntry(new ExecutionKey(Guid.NewGuid().ToString(), executionId), "{}", "exited", Exit,
                new OutputSnapshot(new string('文', 8000) + "unpublished tail", 0, false), 1, 2, "complete", null));
        }
    }
}
