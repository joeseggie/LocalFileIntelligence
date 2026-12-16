using System.Threading.Channels;
using LocalFileIntelligence.Contracts.V1;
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

        internal Harness()
        {
            Clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
            {
                TimerCreated = due => _timers.Writer.TryWrite(due),
            };
            Controller = new(ReadAsync, Clock, action => _posts.Writer.TryWrite(action));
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
            TimeSpan expected = TimeSpan.FromSeconds(seconds);
            Assert.Equal(expected, await _timers.Reader.ReadAsync(TimeoutToken));
            Clock.Advance(expected);
        }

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
