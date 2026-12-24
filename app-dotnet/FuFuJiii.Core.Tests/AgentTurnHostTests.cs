using FuFuCode.Core.Backend;
using Xunit;
using FuFuJiii.Core.Agent;

namespace FuFuJiii.Core.Tests;

public sealed class AgentTurnHostTests
{
    [Fact]
    public async Task DetachingViewDoesNotCancelTurnOrApprovalAndOnlyFirstDecisionRuns()
    {
        var inbox = new ProposalInbox();
        var host = new AgentTurnHost();
        var runner = AgentCoreTests.CreateRunner();
        var session = new FuFuJiiiAgentSession(new FuFuJiiiOfflineDemoModel(), "offline", runner, inbox.ConfirmAsync);
        var pending = new TaskCompletionSource<AgentActionProposal>(TaskCreationOptions.RunContinuationsAsynchronously);
        inbox.Changed += () => { if (inbox.Pending is { } p) pending.TrySetResult(p); };
        var renders = 0;
        void Render() => Interlocked.Increment(ref renders);
        host.Changed += Render;
        var run = host.RunAsync(session, FuFuJiiiOfflineDemoModel.DemoSupervisionPrompt);
        var proposal = await pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Changed -= Render;
        Assert.True(host.Running);
        Assert.NotNull(host.Progress);
        Assert.NotEmpty(host.Progress.Tools);
        Assert.Same(proposal, inbox.Pending);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunAsync(session, "another"));
        Assert.True(inbox.Decide(proposal.ProposalId, ProposalDecision.Approved));
        Assert.False(inbox.Decide(proposal.ProposalId, ProposalDecision.Approved));
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(renders > 0);
        Assert.Null(host.Notice);
        Assert.False(host.Running);
        Assert.Null(inbox.Pending);
        Assert.Null(runner.ActiveProposal);
        Assert.Single(session.Messages, m => m.Role == PureAgentRole.Tool && m.ToolIsError != true);
    }

    [Fact]
    public async Task ExplicitStopReleasesApprovalAndCannotBeReversedByStaleAction()
    {
        var inbox = new ProposalInbox();
        var host = new AgentTurnHost();
        var runner = AgentCoreTests.CreateRunner();
        var session = new FuFuJiiiAgentSession(new FuFuJiiiOfflineDemoModel(), "offline", runner, inbox.ConfirmAsync);
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        inbox.Changed += () => { if (inbox.Pending is { } p) pending.TrySetResult(p.ProposalId); };
        var run = host.RunAsync(session, FuFuJiiiOfflineDemoModel.DemoSupervisionPrompt);
        var id = await pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Stop();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(host.Running);
        Assert.Null(inbox.Pending);
        Assert.Null(runner.ActiveProposal);
        Assert.False(inbox.Decide(id, ProposalDecision.Approved));
        Assert.DoesNotContain(session.Messages, m => m.Role == PureAgentRole.Tool && m.ToolIsError != true && m.ToolCancelled != true);
    }

    [Fact]
    public async Task StreamRestartDropsPartialDeltasAndLateViewSeesCurrentState()
    {
        var model = new PausedModel();
        var host = new AgentTurnHost();
        var session = AgentCoreTests.CreateSession(model);
        var run = host.RunAsync(session, "prompt");
        try
        {
            await model.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var state = Assert.IsType<TurnProgress>(host.Progress);
            Assert.Equal("prompt", state.Input);
            Assert.Equal("new", state.Text);
            Assert.Equal("thought", state.Thinking);
        }
        finally { model.Complete.TrySetResult(); }
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(host.Progress);
        Assert.Equal("new", session.Messages[^1].Content);
    }

    private sealed class PausedModel : IPureModelClient, IStreamingModelClient
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Complete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default) =>
            GenerateStreamingAsync(request, null, cancellationToken);

        public async Task<PureModelResponse> GenerateStreamingAsync(PureModelRequest request, ModelStreamCallbacks? callbacks = null,
            CancellationToken cancellationToken = default)
        {
            callbacks!.OnTextDelta!("discard");
            callbacks.OnThinkingDelta!("discard");
            callbacks.OnRestart!();
            callbacks.OnThinkingDelta!("thought");
            callbacks.OnTextDelta!("new");
            Ready.SetResult();
            await Complete.Task.WaitAsync(cancellationToken);
            return PureModelResponse.FromText("new");
        }
    }
}
