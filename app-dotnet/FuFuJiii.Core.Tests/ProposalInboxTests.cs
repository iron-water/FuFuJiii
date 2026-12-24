using FuFuJiii.Core.Agent;
using Xunit;

namespace FuFuJiii.Core.Tests;

public sealed class ProposalInboxTests
{
    private const long T0 = 1_800_000_000_000;

    private static AgentActionProposal NewProposal(
        string id,
        long createdAtMs = T0,
        long ttlMs = AgentToolRunner.ProposalTtlMs) =>
        new(
            ProposalId: id,
            ConfirmationToken: $"secret-token-{id}",
            ToolCallId: $"call-{id}",
            ToolName: "supervision.set_enabled",
            Risk: AgentToolRisk.Write,
            Summary: $"执行 {id}",
            Arguments: new Dictionary<string, object?> { ["enabled"] = true },
            BaselineFingerprint: "baseline-0",
            CreatedAtMs: createdAtMs,
            ExpiresAtMs: createdAtMs + ttlMs);

    [Fact]
    public async Task ConfirmAsync_PublishesPending_ApproveTakesEffectOnce_AndIdsMustMatch()
    {
        var clock = new ManualTimeProvider(T0);
        var inbox = new ProposalInbox(clock);
        var changed = 0;
        inbox.Changed += () => Interlocked.Increment(ref changed);

        var proposal = NewProposal("p1");
        Assert.Null(inbox.Pending);

        var decisionTask = inbox.ConfirmAsync(proposal, CancellationToken.None);

        Assert.Same(proposal, inbox.Pending);
        Assert.Equal(1, changed);
        Assert.False(decisionTask.IsCompleted);
        Assert.Equal(1, clock.ActiveTimerCount);

        // ID 必须精确匹配（区分大小写、未知枚举值无效），且不得扰动待审批状态。
        Assert.False(inbox.Decide("p1-other", ProposalDecision.Approved));
        Assert.False(inbox.Decide("P1", ProposalDecision.Approved));
        Assert.False(inbox.Decide("", ProposalDecision.Approved));
        Assert.False(inbox.Decide("p1", (ProposalDecision)99));
        Assert.Same(proposal, inbox.Pending);
        Assert.Equal(1, changed);
        Assert.False(decisionTask.IsCompleted);

        Assert.True(inbox.Decide("p1", ProposalDecision.Approved));
        Assert.Null(inbox.Pending);
        Assert.Equal(2, changed);
        Assert.Equal(0, clock.ActiveTimerCount);
        Assert.Equal(ProposalDecision.Approved, await decisionTask);

        // 一次生效：重复的决定返回 false，不再触发通知。
        Assert.False(inbox.Decide("p1", ProposalDecision.Approved));
        Assert.False(inbox.Decide("p1", ProposalDecision.Rejected));
        Assert.Equal(2, changed);
        Assert.Null(inbox.Pending);
    }

    [Fact]
    public async Task SecondParallelProposal_IsRejected_WithoutReplacingExistingPending()
    {
        var clock = new ManualTimeProvider(T0);
        var inbox = new ProposalInbox(clock);
        var changed = 0;
        inbox.Changed += () => Interlocked.Increment(ref changed);

        var first = NewProposal("p1");
        var second = NewProposal("p2");

        var firstTask = inbox.ConfirmAsync(first, CancellationToken.None);
        var secondDecision = await inbox.ConfirmAsync(second, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ProposalDecision.Rejected, secondDecision);
        Assert.Same(first, inbox.Pending);
        Assert.False(firstTask.IsCompleted);
        Assert.Equal(1, changed);
        Assert.Equal(1, clock.ActiveTimerCount);

        // 同一提案重复登记：同样不替换，也不影响原等待方。
        var duplicateDecision = await inbox.ConfirmAsync(first, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ProposalDecision.Rejected, duplicateDecision);
        Assert.Same(first, inbox.Pending);
        Assert.False(firstTask.IsCompleted);
        Assert.Equal(1, changed);

        Assert.True(inbox.Decide("p1", ProposalDecision.Rejected));
        Assert.Equal(ProposalDecision.Rejected, await firstTask);
        Assert.Null(inbox.Pending);
        Assert.Equal(2, changed);

        // 前一个提案结束后，新提案可以正常进入并被批准。
        var thirdTask = inbox.ConfirmAsync(second, CancellationToken.None);
        Assert.Same(second, inbox.Pending);
        Assert.True(inbox.Decide("p2", ProposalDecision.Approved));
        Assert.Equal(ProposalDecision.Approved, await thirdTask);
        Assert.Null(inbox.Pending);
    }

    [Fact]
    public async Task RealExpiry_TimerAutoRemovesPending_AndCompletesWaiterAsExpired()
    {
        var clock = new ManualTimeProvider(T0);
        var inbox = new ProposalInbox(clock);
        var changed = 0;
        inbox.Changed += () => Interlocked.Increment(ref changed);

        var proposal = NewProposal("p-exp");
        var task = inbox.ConfirmAsync(proposal, CancellationToken.None);
        Assert.Same(proposal, inbox.Pending);

        // 到期前时间流逝 / 切后台都不会隐式拒绝或移除。
        clock.Advance(AgentToolRunner.ProposalTtlMs - 1);
        Assert.Same(proposal, inbox.Pending);
        Assert.False(task.IsCompleted);
        Assert.Equal(1, changed);

        // 真实到期：定时器触发后自动移除待审批并置为过期。
        clock.Advance(1);
        Assert.Null(inbox.Pending);
        Assert.Equal(2, changed);
        Assert.Equal(ProposalDecision.Expired, await task);
        Assert.Equal(0, clock.ActiveTimerCount);

        // 过期后任何批准 / 拒绝都无效，也不再触发通知。
        Assert.False(inbox.Decide("p-exp", ProposalDecision.Approved));
        Assert.False(inbox.Decide("p-exp", ProposalDecision.Rejected));
        Assert.Equal(2, changed);
    }

    [Fact]
    public async Task ExpiredByClock_DecideCannotApprove_AndRemovesPendingAsExpired()
    {
        var clock = new ManualTimeProvider(T0);
        var inbox = new ProposalInbox(clock);
        var changed = 0;
        inbox.Changed += () => Interlocked.Increment(ref changed);

        var task = inbox.ConfirmAsync(NewProposal("p-late"), CancellationToken.None);

        // 模拟定时器延迟：时钟已过到期点，但定时器回调尚未触发。
        clock.AdvanceSilently(AgentToolRunner.ProposalTtlMs + 1);

        Assert.False(inbox.Decide("p-late", ProposalDecision.Approved));
        Assert.False(inbox.Decide("p-late", ProposalDecision.Rejected));
        Assert.Null(inbox.Pending);
        Assert.Equal(2, changed);
        Assert.Equal(ProposalDecision.Expired, await task);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task PendingGetter_LazilyExpires_WhenTimerIsDelayed()
    {
        var clock = new ManualTimeProvider(T0);
        var inbox = new ProposalInbox(clock);
        var changed = 0;
        inbox.Changed += () => Interlocked.Increment(ref changed);

        var task = inbox.ConfirmAsync(NewProposal("p-lazy"), CancellationToken.None);
        Assert.Equal(1, changed);

        clock.AdvanceSilently(AgentToolRunner.ProposalTtlMs);

        Assert.Null(inbox.Pending);
        Assert.Equal(2, changed);
        Assert.Equal(ProposalDecision.Expired, await task);
        Assert.Equal(0, clock.ActiveTimerCount);
        Assert.False(inbox.Decide("p-lazy", ProposalDecision.Approved));
    }

    [Fact]
    public async Task ConfirmAsync_WithAlreadyExpiredProposal_ReturnsExpired_WithoutPublishing()
    {
        var clock = new ManualTimeProvider(T0);
        var inbox = new ProposalInbox(clock);
        var changed = 0;
        inbox.Changed += () => Interlocked.Increment(ref changed);

        // 到期时刻 = T0 - 5000，早于当前时钟。
        var expired = NewProposal("p-old", createdAtMs: T0 - 10_000, ttlMs: 5_000);
        var decision = await inbox.ConfirmAsync(expired, CancellationToken.None);

        Assert.Equal(ProposalDecision.Expired, decision);
        Assert.Null(inbox.Pending);
        Assert.Equal(0, changed);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task Cancellation_RemovesPending_DisposesTimer_AndThrows()
    {
        var clock = new ManualTimeProvider(T0);
        var inbox = new ProposalInbox(clock);
        var changed = 0;
        inbox.Changed += () => Interlocked.Increment(ref changed);

        using var cts = new CancellationTokenSource();
        var proposal = NewProposal("p-cancel");
        var task = inbox.ConfirmAsync(proposal, cts.Token);
        Assert.Same(proposal, inbox.Pending);
        Assert.Equal(1, clock.ActiveTimerCount);

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(task.IsCanceled);
        Assert.Null(inbox.Pending);
        Assert.Equal(2, changed);
        Assert.Equal(0, clock.ActiveTimerCount);
        Assert.False(inbox.Decide("p-cancel", ProposalDecision.Approved));

        // 取消后收件箱仍可继续接收新提案。
        var next = NewProposal("p-next", createdAtMs: clock.NowMs);
        var nextTask = inbox.ConfirmAsync(next, CancellationToken.None);
        Assert.Same(next, inbox.Pending);
        Assert.True(inbox.Decide("p-next", ProposalDecision.Approved));
        Assert.Equal(ProposalDecision.Approved, await nextTask);
        Assert.Null(inbox.Pending);
    }

    [Fact]
    public async Task ConfirmAsync_WithPreCancelledToken_DoesNotPublish()
    {
        var clock = new ManualTimeProvider(T0);
        var inbox = new ProposalInbox(clock);
        var changed = 0;
        inbox.Changed += () => Interlocked.Increment(ref changed);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => inbox.ConfirmAsync(NewProposal("p-pre"), cts.Token));

        Assert.Null(inbox.Pending);
        Assert.Equal(0, changed);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task CancellationFromChangedCallback_DoesNotDeadlockOrLeak()
    {
        var clock = new ManualTimeProvider(T0);
        var inbox = new ProposalInbox(clock);
        var changed = 0;
        using var cts = new CancellationTokenSource();
        inbox.Changed += () =>
        {
            Interlocked.Increment(ref changed);
            if (inbox.Pending is not null)
                cts.Cancel();
        };

        var task = inbox.ConfirmAsync(NewProposal("p-reentrant"), cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(inbox.Pending);
        Assert.Equal(2, changed);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task ThrowingChangedHandler_DoesNotBreakDecisionsOtherSubscribersOrExpiry()
    {
        var clock = new ManualTimeProvider(T0);
        var inbox = new ProposalInbox(clock);
        var observed = 0;
        inbox.Changed += () => throw new InvalidOperationException("callback destroyed");
        inbox.Changed += () => Interlocked.Increment(ref observed);

        var first = NewProposal("p-throw");
        var firstTask = inbox.ConfirmAsync(first, CancellationToken.None);
        Assert.Same(first, inbox.Pending);
        Assert.Equal(1, observed);

        Assert.True(inbox.Decide("p-throw", ProposalDecision.Approved));
        Assert.Equal(ProposalDecision.Approved, await firstTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(inbox.Pending);
        Assert.Equal(2, observed);
        Assert.Equal(0, clock.ActiveTimerCount);

        // 抛异常的订阅者在到期路径上也不能阻止自动移除与其他订阅者通知。
        var second = NewProposal("p-throw-2", createdAtMs: clock.NowMs);
        var secondTask = inbox.ConfirmAsync(second, CancellationToken.None);
        Assert.Equal(3, observed);

        clock.Advance(AgentToolRunner.ProposalTtlMs);
        Assert.Null(inbox.Pending);
        Assert.Equal(4, observed);
        Assert.Equal(ProposalDecision.Expired, await secondTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task ChangedHandler_UnsubscribingDuringCallback_DoesNotDeadlock()
    {
        var clock = new ManualTimeProvider(T0);
        var inbox = new ProposalInbox(clock);
        Action handler = null!;
        var calls = 0;
        handler = () =>
        {
            calls++;
            inbox.Changed -= handler;
        };
        inbox.Changed += handler;

        var task = inbox.ConfirmAsync(NewProposal("p-unsub"), CancellationToken.None);
        Assert.Equal(1, calls);

        Assert.True(inbox.Decide("p-unsub", ProposalDecision.Approved));
        Assert.Equal(ProposalDecision.Approved, await task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, calls);
        Assert.Null(inbox.Pending);
    }

    [Fact]
    public async Task ConcurrentDecide_OnlyOneCallTakesEffect()
    {
        var clock = new ManualTimeProvider(T0);
        var inbox = new ProposalInbox(clock);
        var proposal = NewProposal("p-race");
        var decisionTask = inbox.ConfirmAsync(proposal, CancellationToken.None);

        const int workers = 16;
        using var ready = new CountdownEvent(workers);
        using var go = new ManualResetEventSlim(false);
        var results = new bool[workers];
        var decisions = new ProposalDecision[workers];
        var threads = new Task[workers];

        for (var i = 0; i < workers; i++)
        {
            var index = i;
            threads[i] = Task.Factory.StartNew(() =>
            {
                ready.Signal();
                go.Wait();
                decisions[index] = index % 2 == 0 ? ProposalDecision.Approved : ProposalDecision.Rejected;
                results[index] = inbox.Decide(proposal.ProposalId, decisions[index]);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
        go.Set();
        await Task.WhenAll(threads).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, results.Count(static r => r));
        var winner = Array.FindIndex(results, static r => r);
        Assert.Equal(decisions[winner], await decisionTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(inbox.Pending);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task ConcurrentConfirmAsync_OnlyOneProposalPending_OthersRejected()
    {
        var clock = new ManualTimeProvider(T0);
        var inbox = new ProposalInbox(clock);
        const int count = 8;
        using var ready = new CountdownEvent(count);
        using var go = new ManualResetEventSlim(false);
        var tasks = new Task<ProposalDecision>[count];

        for (var i = 0; i < count; i++)
        {
            var id = $"p-{i}";
            tasks[i] = Task.Factory.StartNew(() =>
            {
                ready.Signal();
                go.Wait();
                return inbox.ConfirmAsync(NewProposal(id), CancellationToken.None);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        }

        Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
        go.Set();

        // 等待所有落败者返回 Rejected，剩下唯一未完成的任务就是待审批赢家。
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (tasks.Count(static t => t.IsCompleted) < count - 1)
        {
            Assert.True(DateTime.UtcNow < deadline, "并发提案未在预期时间内收敛。");
            await Task.Delay(5);
        }

        var pending = inbox.Pending;
        Assert.NotNull(pending);
        var winnerId = pending!.ProposalId;
        Assert.True(inbox.Decide(winnerId, ProposalDecision.Approved));

        var decisions = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        var winnerIndex = int.Parse(winnerId["p-".Length..]);
        for (var i = 0; i < count; i++)
            Assert.Equal(i == winnerIndex ? ProposalDecision.Approved : ProposalDecision.Rejected, decisions[i]);

        Assert.Null(inbox.Pending);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    /// <summary>手动推进的 TimeProvider：确定性触发行情定时器，用于验证真实到期自动移除与定时器释放。</summary>
    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now;

        public ManualTimeProvider(long startMs) => _now = DateTimeOffset.FromUnixTimeMilliseconds(startMs);

        public long NowMs
        {
            get
            {
                lock (_gate)
                    return _now.ToUnixTimeMilliseconds();
            }
        }

        public int ActiveTimerCount
        {
            get
            {
                lock (_gate)
                    return _timers.Count(t => !t.IsDisposed);
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_gate)
            {
                _timers.Add(timer);
                timer.Change(dueTime, period);
            }
            return timer;
        }

        /// <summary>推进时钟并同步触发所有到期的单次定时器。</summary>
        public void Advance(long milliseconds)
        {
            List<(TimerCallback Callback, object? State)> due;
            lock (_gate)
            {
                _now = _now.AddMilliseconds(milliseconds);
                due = CollectDueLocked();
            }
            foreach (var (callback, state) in due)
                callback(state);
        }

        /// <summary>只推进时钟、不触发定时器，用于模拟定时器延迟到达的边界。</summary>
        public void AdvanceSilently(long milliseconds)
        {
            lock (_gate)
                _now = _now.AddMilliseconds(milliseconds);
        }

        private List<(TimerCallback Callback, object? State)> CollectDueLocked()
        {
            var nowMs = _now.ToUnixTimeMilliseconds();
            var due = new List<(TimerCallback Callback, object? State)>();
            foreach (var timer in _timers)
            {
                if (!timer.IsDisposed && timer.DueAtMs is long dueAt && dueAt <= nowMs)
                {
                    timer.DueAtMs = null;
                    due.Add((timer.Callback, timer.State));
                }
            }
            _timers.RemoveAll(static t => t.IsDisposed);
            return due;
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;
            public long? DueAtMs { get; set; }
            public bool IsDisposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    if (IsDisposed)
                        return false;
                    DueAtMs = dueTime == Timeout.InfiniteTimeSpan
                        ? null
                        : owner._now.ToUnixTimeMilliseconds() + (long)dueTime.TotalMilliseconds;
                    return true;
                }
            }

            public void Dispose()
            {
                lock (owner._gate)
                {
                    if (IsDisposed)
                        return;
                    IsDisposed = true;
                    DueAtMs = null;
                    owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
