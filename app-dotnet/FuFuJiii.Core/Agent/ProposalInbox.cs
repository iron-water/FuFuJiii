namespace FuFuJiii.Core.Agent;

/// <summary>One in-memory approval shared by the visible chat and notification actions.</summary>
public sealed class ProposalInbox(TimeProvider? clock = null)
{
    private sealed class Entry(AgentActionProposal proposal)
    {
        public AgentActionProposal Proposal { get; } = proposal;
        public TaskCompletionSource<ProposalDecision> Reply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ITimer? Timer { get; set; }
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private Entry? _current;
    public event Action? Changed;

    public AgentActionProposal? Pending
    {
        get
        {
            Entry? pending;
            lock (_gate)
            {
                pending = _current;
                if (pending is null || Remaining(pending) > 0) return pending?.Proposal;
            }
            Finish(pending, ProposalDecision.Expired);
            return null;
        }
    }

    public async Task<ProposalDecision> ConfirmAsync(AgentActionProposal proposal, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Pending is not null) return ProposalDecision.Rejected;
        var entry = new Entry(proposal);
        lock (_gate)
        {
            if (_current is not null) return ProposalDecision.Rejected;
            var remaining = Remaining(entry);
            if (remaining <= 0) return ProposalDecision.Expired;
            entry.Timer = _clock.CreateTimer(_ => OnTimer(entry), null, Delay(remaining), Timeout.InfiniteTimeSpan);
            _current = entry;
        }
        using var registration = ct.Register(() => Finish(entry, null, ct));
        if (!entry.Reply.Task.IsCompleted) Notify();
        return await entry.Reply.Task.ConfigureAwait(false);
    }

    public bool Decide(string proposalId, ProposalDecision decision)
    {
        if (string.IsNullOrEmpty(proposalId) || !Enum.IsDefined(decision)) return false;
        Entry? entry;
        lock (_gate) entry = _current;
        return entry is not null && entry.Proposal.ProposalId == proposalId && Finish(entry, decision);
    }

    private long Remaining(Entry entry) => entry.Proposal.ExpiresAtMs - _clock.GetUtcNow().ToUnixTimeMilliseconds();
    private static TimeSpan Delay(long ms) => TimeSpan.FromMilliseconds(Math.Clamp(ms, 1, int.MaxValue));

    private void OnTimer(Entry entry)
    {
        lock (_gate)
        {
            if (_current != entry) return;
            if (Remaining(entry) is > 0 and var ms)
            {
                entry.Timer!.Change(Delay(ms), Timeout.InfiniteTimeSpan);
                return;
            }
        }
        Finish(entry, ProposalDecision.Expired);
    }

    // Compare the entry itself as well as the public ID. Late timers and cancellation
    // callbacks cannot dismiss a subsequent proposal, even if an ID were reused.
    private bool Finish(Entry entry, ProposalDecision? decision, CancellationToken cancellation = default)
    {
        bool expired;
        lock (_gate)
        {
            if (_current != entry) return false;
            expired = Remaining(entry) <= 0;
            _current = null;
        }
        entry.Timer?.Dispose();
        if (decision is null) entry.Reply.TrySetCanceled(cancellation);
        else entry.Reply.TrySetResult(expired ? ProposalDecision.Expired : decision.Value);
        Notify();
        return !expired;
    }

    private void Notify()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
        {
            try { handler(); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Approval observer failed: {0}", ex.GetType().Name); }
        }
    }
}
