using System.Threading.Channels;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop;
using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Infrastructure.Ipc;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class DashboardRefreshControllerTests
{
    [Theory]
    [InlineData(DashboardReadState.AccessDenied)]
    [InlineData(DashboardReadState.StatusUnreadable)]
    public async Task ManualRefreshKeepsStaleCountsUntilATerminalFailureClearsThem(DashboardReadState terminal)
    {
        await using Harness harness = new();
        DashboardRefreshController controller = harness.Controller;
        Assert.Equal(DashboardReadState.Connecting, controller.State.Outcome.State);
        Assert.Null(controller.State.Snapshot);
        Assert.False(controller.State.IsRefreshing);
        Assert.Null(controller.State.LastAttemptAt);
        controller.SetVisible(true);

        Attempt first = await harness.StartAsync();
        Assert.Equal(harness.Clock.GetUtcNow(), controller.State.LastAttemptAt);
        Assert.Null(controller.State.Snapshot);
        DashboardSnapshot degraded = Empty(harness.Clock.GetUtcNow(), DashboardHealth.Degraded);
        DashboardState ready = await harness.CompleteAsync(first, new(DashboardReadState.Ready, DashboardServicePhase.Idle, degraded));
        Assert.NotNull(ready.Snapshot);
        Assert.Same(degraded, ready.Snapshot);
        Assert.False(ready.IsStale);
        Assert.Equal(0, ready.Snapshot.Totals.Inventory.Files);
        Assert.Equal(0, ready.Snapshot.Totals.Inventory.Directories);
        await harness.TickAsync(10);

        Attempt missing = await harness.StartAsync();
        DashboardState stale = await harness.CompleteAsync(missing, new(DashboardReadState.ServiceBusyOrUnavailable));
        Assert.NotNull(stale.Snapshot);
        Assert.Same(degraded, stale.Snapshot);
        Assert.True(stale.IsStale);
        Assert.Equal(harness.Clock.GetUtcNow().AddSeconds(-10), stale.Snapshot.EvaluatedAt);
        controller.Refresh();
        Attempt manual = await harness.StartAsync();
        controller.Refresh();
        Assert.Same(degraded, controller.State.Snapshot);
        Assert.True(controller.State.IsStale);
        Assert.True(controller.State.IsRefreshing);
        Assert.Equal(DashboardReadState.ServiceBusyOrUnavailable, controller.State.Outcome.State);

        DashboardState denied = await harness.CompleteAsync(manual, new(terminal));
        Assert.Null(denied.Snapshot);
        Assert.False(denied.IsStale);
        Assert.Equal(DashboardPauseReason.TerminalFailure, denied.PauseReason);
        controller.SetVisible(false);
        await harness.DeliverAsync();
        controller.SetVisible(true);
        Assert.Equal(DashboardPauseReason.TerminalFailure, controller.State.PauseReason);
        controller.Refresh();
        Attempt retry = await harness.StartAsync();
        Assert.Null(controller.State.PauseReason);
        DashboardSnapshot recovered = Empty(harness.Clock.GetUtcNow());
        Assert.Same(recovered, (await harness.CompleteAsync(retry, new(DashboardReadState.Ready, Snapshot: recovered))).Snapshot);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReaderFailurePausesPollingWithoutBlockingManualRefresh(bool unexpectedCancellation)
    {
        await using Harness harness = new();
        DashboardRefreshController controller = harness.Controller;
        controller.SetVisible(true);
        Attempt attempt = await harness.StartAsync();
        attempt.Reply.SetException(unexpectedCancellation
            ? new OperationCanceledException()
            : new InvalidOperationException("Synthetic client failure."));

        DashboardState failed = await harness.DeliverAsync();
        Assert.False(failed.IsRefreshing);
        Assert.Equal(DashboardReadState.ClientStateError, failed.Outcome.State);
        Assert.Equal(DashboardPauseReason.TerminalFailure, failed.PauseReason);
        Assert.Null(failed.Snapshot);

        controller.Refresh();
        Attempt retry = await harness.StartAsync();
        DashboardSnapshot recovered = Empty(harness.Clock.GetUtcNow());
        Assert.Same(recovered, (await harness.CompleteAsync(retry, new(DashboardReadState.Ready, Snapshot: recovered))).Snapshot);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedDispatcherPostLeavesAnExplicitClientError(bool throwsOnReject)
    {
        bool dispatcherAvailable = true;
        await using Harness harness = new(() => dispatcherAvailable ||
            (throwsOnReject ? throw new InvalidOperationException("Synthetic dispatcher failure.") : false));
        DashboardRefreshController controller = harness.Controller;
        controller.SetVisible(true);
        Attempt attempt = await harness.StartAsync();
        DashboardSnapshot snapshot = Empty(harness.Clock.GetUtcNow());
        await harness.CompleteAsync(attempt, new(DashboardReadState.Ready, Snapshot: snapshot));

        dispatcherAvailable = false;
        controller.SetVisible(false);
        Assert.False(controller.State.IsRefreshing);
        Assert.Equal(DashboardReadState.ClientStateError, controller.State.Outcome.State);
        Assert.Equal(DashboardPauseReason.TerminalFailure, controller.State.PauseReason);
        Assert.Null(controller.State.Snapshot);
        Assert.False(harness.HasWaitingPost);

        dispatcherAvailable = true;
        controller.SetVisible(true);
        controller.Refresh();
        Attempt retry = await harness.StartAsync();
        Assert.Same(snapshot, (await harness.CompleteAsync(retry, new(DashboardReadState.Ready, Snapshot: snapshot))).Snapshot);
    }

    [Fact]
    public async Task PollCanCompleteWhileTheDispatcherIsNotifyingASubscriber()
    {
        await using Harness harness = new();
        using ManualResetEventSlim release = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Controller.StateChanged += state =>
        {
            if (state.IsRefreshing)
            {
                entered.SetResult();
                release.Wait(harness.TimeoutToken);
            }
        };
        harness.Controller.SetVisible(true);
        Attempt attempt = await harness.NextAttemptAsync();
        Task notifying = Task.Run(await harness.NextPostAsync());
        Action completed;
        try
        {
            await entered.Task.WaitAsync(harness.TimeoutToken);
            attempt.Reply.SetResult(new(DashboardReadState.Ready, Snapshot: Empty(harness.Clock.GetUtcNow())));
            completed = await harness.NextPostAsync();
            Assert.False(harness.Controller.State.IsRefreshing);
        }
        finally
        {
            release.Set();
            await notifying;
        }

        completed();
        Assert.Equal(2, harness.Notifications);
    }

    [Fact]
    public async Task AuthenticatedStartupKeepsPollingAndDoesNotExhaustRetries()
    {
        await using Harness harness = new();
        harness.Controller.SetVisible(true);
        foreach (DashboardServicePhase phase in new[] { DashboardServicePhase.Starting, DashboardServicePhase.Migrating,
            DashboardServicePhase.Recovering, DashboardServicePhase.Recovering, DashboardServicePhase.Recovering })
        {
            Attempt attempt = await harness.StartAsync();
            DashboardState state = await harness.CompleteAsync(attempt, new(DashboardReadState.Starting, phase));
            Assert.Equal(phase, state.Outcome.Phase);
            Assert.Null(state.Snapshot);
            Assert.Null(state.PauseReason);
            await harness.TickAsync(10);
        }

        Attempt recovered = await harness.StartAsync();
        var empty = Empty(harness.Clock.GetUtcNow());
        DashboardState ready = await harness.CompleteAsync(recovered, new(DashboardReadState.Ready, DashboardServicePhase.Idle, empty));
        Assert.Equal(DashboardReadState.Ready, ready.Outcome.State);
        Assert.Empty(Assert.IsType<DashboardSnapshot>(ready.Snapshot).Roots);
    }

    [Fact]
    public async Task TransientStopBacksOffThreeTimesThenVisibilityResumesPolling()
    {
        await using Harness harness = new();
        DashboardRefreshController controller = harness.Controller;
        controller.SetVisible(true);
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            DashboardState failed = await harness.CompleteAsync(await harness.StartAsync(),
                new(DashboardReadState.Stopping, DashboardServicePhase.Stopping));
            Assert.Equal(DashboardServicePhase.Stopping, failed.Outcome.Phase);
            Assert.True(failed.Outcome.IsTransient);
            Assert.Null(failed.Snapshot);
            if (attempt <= 3)
            {
                Assert.Null(failed.PauseReason);
                await harness.TickAsync(attempt * 10);
            }
            else
            {
                Assert.Equal(DashboardPauseReason.RetryExhausted, failed.PauseReason);
            }
        }

        controller.SetVisible(false);
        await harness.DeliverAsync();
        controller.SetVisible(true);
        DashboardState resumed = await harness.CompleteAsync(await harness.StartAsync(), new(DashboardReadState.ServiceNotReachable));
        Assert.Null(resumed.PauseReason);
        await harness.TickAsync(10);
    }

    [Fact]
    public async Task InitialLoadAndRefreshIgnoreMutationReservation()
    {
        OwnerControlAdmission admission = new();
        await using Harness harness = new(admission: admission);
        using IDisposable mutation = admission.BeginMutation();
        Assert.Null(admission.TryReserveDashboardPoll());

        harness.Controller.SetVisible(true);
        DashboardReadOutcome ready = new(DashboardReadState.Ready, Snapshot: Empty(harness.Clock.GetUtcNow()));
        await harness.CompleteAsync(await harness.StartAsync(), ready);
        harness.Controller.Refresh();
        await harness.CompleteAsync(await harness.StartAsync(), ready);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task VisibilityResetsTransientBackoffEvenWhenTheFirstReadCannotBeAdmitted(int failuresBeforeHide)
    {
        OwnerControlAdmission admission = new();
        await using Harness harness = new(admission: admission);
        DashboardRefreshController controller = harness.Controller;
        DashboardReadOutcome offline = new(DashboardReadState.ServiceNotReachable);
        controller.SetVisible(true);
        for (int attempt = 1; attempt <= failuresBeforeHide; attempt++)
        {
            await harness.CompleteAsync(await harness.StartAsync(), offline);
            if (attempt < failuresBeforeHide)
            {
                await harness.TickAsync(attempt * 10);
            }
        }

        DashboardState beforeHide = controller.State;
        if (failuresBeforeHide == 2)
        {
            await harness.ExpectTimerAsync(20);
        }
        else
        {
            Assert.Equal(DashboardPauseReason.RetryExhausted, beforeHide.PauseReason);
        }

        controller.SetVisible(false);
        await harness.DeliverAsync();
        using IDisposable held = Assert.IsAssignableFrom<IDisposable>(admission.TryReserveDashboardPoll());
        controller.SetVisible(true);
        Assert.True((await harness.DeliverAsync()).IsRefreshing);
        await harness.TickAsync(2);
        DashboardState busy = await harness.DeliverAsync();
        Assert.NotNull(busy.RefreshNotice);
        Assert.Equal(beforeHide.LastAttemptAt, busy.LastAttemptAt);
        Assert.Null(busy.PauseReason);
        Assert.False(harness.HasWaitingAttempt);

        held.Dispose();
        await harness.TickAsync(10);
        DashboardState failed = await harness.CompleteAsync(await harness.StartAsync(), offline);
        Assert.Null(failed.PauseReason);
        await harness.ExpectTimerAsync(10);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserReadStartsWhenThePriorReaderReleasesItsSlot(bool initialLoad)
    {
        OwnerControlAdmission admission = new();
        await using Harness harness = new(admission: admission);
        DashboardRefreshController controller = harness.Controller;
        if (!initialLoad)
        {
            controller.SetVisible(true);
            await harness.CompleteAsync(await harness.StartAsync(), new(DashboardReadState.Ready, Snapshot: Empty(harness.Clock.GetUtcNow())));
            await harness.ExpectTimerAsync(10);
        }

        using IDisposable held = Assert.IsAssignableFrom<IDisposable>(admission.TryReserveDashboardPoll());
        DateTimeOffset? previousAttempt = controller.State.LastAttemptAt;
        if (initialLoad)
        {
            controller.SetVisible(true);
        }
        else
        {
            controller.Refresh();
        }

        await harness.ExpectTimerAsync(2);
        DashboardState waiting = await harness.DeliverAsync();
        Assert.True(waiting.IsRefreshing);
        Assert.Equal(previousAttempt, waiting.LastAttemptAt);
        Assert.False(harness.HasWaitingAttempt);

        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        held.Dispose();
        Attempt admitted = await harness.StartAsync();
        Assert.Equal(harness.Clock.GetUtcNow(), controller.State.LastAttemptAt);
        await harness.CompleteAsync(admitted, new(DashboardReadState.Ready, Snapshot: Empty(harness.Clock.GetUtcNow())));
    }

    [Fact]
    public async Task RefreshAdmissionTimeoutPreservesSnapshotAndOffersImmediateRetry()
    {
        OwnerControlAdmission admission = new();
        await using Harness harness = new(admission: admission);
        DashboardRefreshController controller = harness.Controller;
        controller.SetVisible(true);
        DashboardReadOutcome ready = new(DashboardReadState.Ready, Snapshot: Empty(harness.Clock.GetUtcNow()));
        await harness.CompleteAsync(await harness.StartAsync(), ready);
        await harness.TickAsync(10);
        DashboardState stale = await harness.CompleteAsync(await harness.StartAsync(), new(DashboardReadState.ServiceNotReachable));
        await harness.ExpectTimerAsync(10);

        using IDisposable held = Assert.IsAssignableFrom<IDisposable>(admission.TryReserveDashboardPoll());
        controller.Refresh();
        Assert.True((await harness.DeliverAsync()).IsRefreshing);
        await harness.TickAsync(2);
        DashboardState busy = await harness.DeliverAsync();
        Assert.False(busy.IsRefreshing);
        Assert.Contains("Select Refresh", busy.RefreshNotice, StringComparison.Ordinal);
        Assert.Same(stale.Snapshot, busy.Snapshot);
        Assert.Same(stale.Outcome, busy.Outcome);
        Assert.True(busy.IsStale);
        Assert.Equal(stale.LastAttemptAt, busy.LastAttemptAt);
        Assert.Equal(stale.PauseReason, busy.PauseReason);
        Assert.False(harness.HasWaitingAttempt);

        held.Dispose();
        controller.Refresh();
        Attempt retry = await harness.StartAsync();
        Assert.Null(controller.State.RefreshNotice);
        await harness.CompleteAsync(retry, ready);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HideOrCloseCancelsAnAdmissionWaitWithoutLeakingTheReadSlot(bool close)
    {
        OwnerControlAdmission admission = new();
        await using Harness harness = new(admission: admission);
        DashboardRefreshController controller = harness.Controller;
        using IDisposable held = Assert.IsAssignableFrom<IDisposable>(admission.TryReserveDashboardPoll());
        controller.SetVisible(true);
        await harness.ExpectTimerAsync(2);
        Assert.True((await harness.DeliverAsync()).IsRefreshing);
        if (close)
        {
            await controller.DisposeAsync().AsTask().WaitAsync(harness.TimeoutToken);
            held.Dispose();
            Assert.False(harness.HasWaitingPost);
        }
        else
        {
            controller.SetVisible(false);
            Assert.False((await harness.DeliverAsync()).IsRefreshing);
            controller.SetVisible(true);
            await harness.ExpectTimerAsync(2);
            Assert.True((await harness.DeliverAsync()).IsRefreshing);
            held.Dispose();
            await harness.CompleteAsync(await harness.StartAsync(), new(DashboardReadState.Ready, Snapshot: Empty(harness.Clock.GetUtcNow())));
        }

        Assert.False(harness.HasWaitingAttempt);
        using IDisposable released = Assert.IsAssignableFrom<IDisposable>(admission.TryReserveDashboardPoll());
    }

    [Fact]
    public async Task SkippedPollsPreserveSnapshotRetryStateAndCadence()
    {
        OwnerControlAdmission admission = new();
        await using Harness harness = new(admission: admission);
        harness.Controller.SetVisible(true);
        DashboardSnapshot snapshot = Empty(harness.Clock.GetUtcNow());
        await harness.CompleteAsync(await harness.StartAsync(), new(DashboardReadState.Ready, Snapshot: snapshot));
        await harness.TickAsync(10);
        DashboardState stale = await harness.CompleteAsync(await harness.StartAsync(), new(DashboardReadState.ServiceNotReachable));

        using (admission.BeginMutation())
        {
            for (int skipped = 0; skipped < 5; skipped++)
            {
                await harness.TickAsync(10);
            }

            Assert.False(harness.HasWaitingAttempt);
            Assert.False(harness.HasWaitingPost);
            Assert.Same(stale, harness.Controller.State);
        }

        await harness.TickAsync(10);
        Attempt admitted = await harness.StartAsync();
        Assert.True(harness.Controller.State.LastAttemptAt > stale.LastAttemptAt);
        Assert.Same(snapshot, harness.Controller.State.Snapshot);
        Assert.Null(admission.TryReserveDashboardPoll());
        await harness.CompleteAsync(admitted, new(DashboardReadState.ServiceNotReachable));
        await harness.TickAsync(20);
        Attempt pending = await harness.StartAsync();
        harness.Controller.SetVisible(false);
        Assert.True(pending.Token.IsCancellationRequested);
        Assert.Null(admission.TryReserveDashboardPoll());
        pending.Reply.SetResult(new(DashboardReadState.ServiceNotReachable));
        await harness.Controller.DisposeAsync();
        using IDisposable released = Assert.IsAssignableFrom<IDisposable>(admission.TryReserveDashboardPoll());
    }

    [Fact]
    public async Task HideCancelsAndDrainsBeforeResumingAndCloseSuppressesQueuedPosts()
    {
        await using Harness harness = new();
        DashboardRefreshController controller = harness.Controller;
        controller.SetVisible(true);
        Attempt first = await harness.NextAttemptAsync();
        Action obsoleteStart = await harness.NextPostAsync();
        controller.SetVisible(false);
        Assert.True(first.Token.IsCancellationRequested);
        await harness.DeliverAsync();
        obsoleteStart();
        Assert.Equal(1, harness.Notifications);
        Assert.False(controller.State.IsRefreshing);

        controller.SetVisible(true);
        controller.Refresh();
        Assert.False(harness.HasWaitingAttempt);
        first.Reply.SetResult(new(DashboardReadState.Ready, Snapshot: Empty(harness.Clock.GetUtcNow())));
        Attempt second = await harness.NextAttemptAsync();
        Assert.Null(controller.State.Snapshot);
        Action lateStart = await harness.NextPostAsync();

        Task closing = controller.DisposeAsync().AsTask();
        Assert.True(second.Token.IsCancellationRequested);
        Assert.False(closing.IsCompleted);
        second.Reply.SetResult(new(DashboardReadState.Ready, Snapshot: Empty(harness.Clock.GetUtcNow())));
        await closing.WaitAsync(harness.TimeoutToken);
        lateStart();
        Assert.False(harness.HasWaitingPost);
        Assert.Equal(1, harness.Notifications);
        Assert.Null(controller.State.Snapshot);
    }

    private static DashboardSnapshot Empty(DateTimeOffset utc, DashboardHealth health = DashboardHealth.Healthy) => new()
    {
        EvaluatedAt = utc,
        Health = health,
        Roots = [],
        Totals = new()
        {
            RegisteredRoots = 0,
            EnabledRoots = 0,
            CountedRoots = 0,
            Inventory = new() { Files = 0, Directories = 0 },
            Jobs = new() { Queued = 0, Running = 0, ExpiredRunning = 0 },
        },
    };

    private sealed record Attempt(CancellationToken Token)
    {
        internal TaskCompletionSource<DashboardReadOutcome> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly Channel<TimeSpan> _timers = Channel.CreateUnbounded<TimeSpan>();
        private readonly Channel<Attempt> _attempts = Channel.CreateUnbounded<Attempt>();
        private readonly Channel<Action> _posts = Channel.CreateUnbounded<Action>();
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(15));
        private DashboardState? _notified;

        internal Harness(Func<bool>? dispatcherAvailable = null, OwnerControlAdmission? admission = null)
        {
            Clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
            {
                TimerCreated = due => _timers.Writer.TryWrite(due),
            };
            Controller = new(ReadAsync, Clock, action => (dispatcherAvailable?.Invoke() ?? true) && _posts.Writer.TryWrite(action),
                admission ?? new(), new());
            Controller.StateChanged += state =>
            {
                Notifications++;
                _notified = state;
            };
        }

        internal DashboardRefreshController Controller { get; }
        internal TestClock Clock { get; }
        internal CancellationToken TimeoutToken => _timeout.Token;
        internal int Notifications { get; private set; }
        internal bool HasWaitingAttempt => _attempts.Reader.TryPeek(out _);
        internal bool HasWaitingPost => _posts.Reader.TryPeek(out _);

        internal async Task<Attempt> StartAsync()
        {
            Attempt attempt = await NextAttemptAsync();
            Assert.True((await DeliverAsync()).IsRefreshing);
            return attempt;
        }

        internal async Task<DashboardState> CompleteAsync(Attempt attempt, DashboardReadOutcome outcome)
        {
            attempt.Reply.SetResult(outcome);
            DashboardState completed = await DeliverAsync();
            Assert.False(completed.IsRefreshing);
            Assert.Equal(outcome, completed.Outcome);
            return completed;
        }

        internal async Task TickAsync(int seconds)
        {
            await ExpectTimerAsync(seconds);
            Clock.Advance(TimeSpan.FromSeconds(seconds));
        }

        internal async Task ExpectTimerAsync(int seconds) =>
            Assert.Equal(TimeSpan.FromSeconds(seconds), await _timers.Reader.ReadAsync(TimeoutToken));

        internal async Task<DashboardState> DeliverAsync()
        {
            _notified = null;
            (await NextPostAsync())();
            return Assert.IsType<DashboardState>(_notified);
        }

        internal ValueTask<Attempt> NextAttemptAsync() => _attempts.Reader.ReadAsync(TimeoutToken);
        internal ValueTask<Action> NextPostAsync() => _posts.Reader.ReadAsync(TimeoutToken);

        private Task<DashboardReadOutcome> ReadAsync(CancellationToken token)
        {
            Attempt next = new(token);
            Assert.True(_attempts.Writer.TryWrite(next));
            return next.Reply.Task.WaitAsync(TimeoutToken);
        }

        public async ValueTask DisposeAsync()
        {
            ValueTask close = Controller.DisposeAsync();
            await _timeout.CancelAsync();
            await close;
            _timeout.Dispose();
        }
    }
}
