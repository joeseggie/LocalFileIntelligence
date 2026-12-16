using System.Threading.Channels;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop;
using LocalFileIntelligence.Desktop.Activity;
using LocalFileIntelligence.Infrastructure.Ipc;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class ActivityControllerTests
{
    [Fact]
    public async Task OlderAndRetryUseTheRequestedCursorButChangingFilterStartsOver()
    {
        await using Harness harness = new();
        ActivityController controller = harness.Controller;
        controller.SetVisible(true);
        Attempt scans = await harness.StartAsync();
        Assert.Equal(0, scans.Request.BeforeId);

        controller.Select(OwnerActivityView.Jobs, OwnerActivityFilter.RecordedFailures);
        Assert.True(scans.Token.IsCancellationRequested);
        Assert.Null(controller.State.Page);
        scans.Reply.SetResult(new(OwnerActivityReadState.AccessDenied));
        Attempt jobs = await harness.StartAsync();
        Assert.Equal((OwnerActivityView.Jobs, OwnerActivityFilter.RecordedFailures, 0L),
            (jobs.Request.View, jobs.Request.Filter, jobs.Request.BeforeId));
        OwnerActivityPage page = new() { EvaluatedAt = harness.Clock.GetUtcNow(), Jobs = [], Scans = null, NextBeforeId = 30 };
        ActivityState empty = await harness.CompleteAsync(jobs, new(OwnerActivityReadState.Ready, page));
        Assert.Contains("Older", empty.StatusText, StringComparison.Ordinal);
        Assert.True(empty.HasOlder);

        controller.Older();
        Attempt older = await harness.StartAsync();
        Assert.Equal(30, older.Request.BeforeId);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        ActivityState busy = await harness.CompleteAsync(older, new(OwnerActivityReadState.Busy));
        Assert.True(busy.IsStale);
        Assert.Same(page, busy.Page);
        Assert.NotNull(busy.StaleNotice);
        Assert.Equal(harness.Clock.GetUtcNow().AddMinutes(-1), busy.Page?.EvaluatedAt);

        controller.RetryConnection();
        Attempt retry = await harness.StartAsync();
        Assert.Equal(older.Request.BeforeId, retry.Request.BeforeId);
        ActivityState denied = await harness.CompleteAsync(retry, new(OwnerActivityReadState.AccessDenied));
        Assert.Null(denied.Page);
        Assert.False(denied.HasOlder);
        Assert.False(denied.IsStale);

        controller.Refresh();
        Attempt refresh = await harness.StartAsync();
        Assert.Equal(0, refresh.Request.BeforeId);
        await harness.CompleteAsync(refresh, new(OwnerActivityReadState.Ready, page));
        controller.Older();
        Attempt pageTwo = await harness.StartAsync();
        await harness.CompleteAsync(pageTwo, new(OwnerActivityReadState.Ready, new()
        {
            EvaluatedAt = harness.Clock.GetUtcNow(),
            Jobs = [],
            Scans = null,
            NextBeforeId = null,
        }));
        Assert.Equal("No matching activity.", controller.State.StatusText);
        Assert.False(controller.State.HasOlder);

        controller.Select(OwnerActivityView.Jobs, OwnerActivityFilter.All);
        Assert.Null(controller.State.Page);
        Attempt filterChange = await harness.StartAsync();
        Assert.Equal((OwnerActivityFilter.All, 0L), (filterChange.Request.Filter, filterChange.Request.BeforeId));
        await harness.CompleteAsync(filterChange, new(OwnerActivityReadState.IdentityUnverified));
    }

    [Fact]
    public async Task ReshowAndRetryKeepTheOlderPageCursor()
    {
        await using Harness harness = new();
        ActivityController controller = harness.Controller;
        controller.SetVisible(true);
        OwnerActivityPage newest = new() { EvaluatedAt = harness.Clock.GetUtcNow(), Scans = [], Jobs = null, NextBeforeId = 30 };
        await harness.CompleteAsync(await harness.StartAsync(), new(OwnerActivityReadState.Ready, newest));
        controller.Older();
        Attempt older = await harness.StartAsync();
        OwnerActivityPage history = new() { EvaluatedAt = harness.Clock.GetUtcNow(), Scans = [], Jobs = null, NextBeforeId = null };
        await harness.CompleteAsync(older, new(OwnerActivityReadState.Ready, history));

        controller.SetVisible(false);
        Assert.True((await harness.DeliverAsync()).IsStale);
        controller.SetVisible(true);
        Attempt reloaded = await harness.StartAsync();
        Assert.Equal(30, reloaded.Request.BeforeId);

        ActivityState timedOut = await harness.CompleteAsync(reloaded, new(OwnerActivityReadState.TimedOut));
        Assert.Same(history, timedOut.Page);
        Assert.True(timedOut.IsStale);
        controller.RetryConnection();
        Attempt retry = await harness.StartAsync();
        Assert.Equal(reloaded.Request.BeforeId, retry.Request.BeforeId);
        Assert.False((await harness.CompleteAsync(retry, new(OwnerActivityReadState.Ready, history))).IsStale);
    }

    [Fact]
    public async Task ReaderIoFailureClearsRowsAndAllowsRefreshAndClose()
    {
        await using Harness harness = new();
        ActivityController controller = harness.Controller;
        controller.SetVisible(true);
        OwnerActivityPage page = new() { EvaluatedAt = harness.Clock.GetUtcNow(), Scans = [], Jobs = null, NextBeforeId = 30 };
        OwnerActivityReadOutcome ready = new(OwnerActivityReadState.Ready, page);
        await harness.CompleteAsync(await harness.StartAsync(), ready);

        controller.Refresh();
        Attempt failed = await harness.StartAsync();
        failed.Reply.SetException(new IOException("Synthetic reader failure."));
        ActivityState failure = await harness.DeliverAsync();
        Assert.Equal(OwnerActivityReadState.ClientStateError, failure.Outcome?.State);
        Assert.False(failure.IsLoading);
        Assert.False(failure.IsStale);
        Assert.Null(failure.Page);
        Assert.DoesNotContain("Synthetic", failure.StatusText, StringComparison.Ordinal);

        controller.Refresh();
        Assert.Same(page, (await harness.CompleteAsync(await harness.StartAsync(), ready)).Page);
        await controller.DisposeAsync().AsTask().WaitAsync(harness.Timeout);
    }

    [Fact]
    public async Task HidingAndClosingDiscardLateResultsAndQueuedDispatcherNotifications()
    {
        await using Harness harness = new();
        ActivityController controller = harness.Controller;
        int notifications = 0;
        controller.StateChanged += _ => notifications++;
        controller.SetVisible(true);
        Attempt hidden = await harness.NextAttemptAsync();
        Action obsoleteStart = await harness.NextPostAsync();
        controller.SetVisible(false);
        Assert.True(hidden.Token.IsCancellationRequested);
        obsoleteStart();
        Assert.Equal(0, notifications);
        (await harness.NextPostAsync())();
        Assert.Equal(1, notifications);

        controller.SetVisible(true);
        hidden.Reply.SetResult(new(OwnerActivityReadState.Ready, new()
        {
            EvaluatedAt = harness.Clock.GetUtcNow(),
            Jobs = null,
            Scans = [],
            NextBeforeId = null,
        }));
        Attempt closed = await harness.NextAttemptAsync();
        Assert.Null(controller.State.Page);
        Action lateStart = await harness.NextPostAsync();
        Task closing = controller.DisposeAsync().AsTask();
        Assert.True(closed.Token.IsCancellationRequested);
        Assert.False(closing.IsCompleted);
        closed.Reply.SetResult(new(OwnerActivityReadState.AccessDenied));
        await closing.WaitAsync(harness.Timeout);
        lateStart();
        Assert.Equal(1, notifications);
        Assert.Null(controller.State.Outcome);
    }

    [Fact]
    public async Task ReadAdmissionPrioritizesWaitersAndKeepsMutationReservationsIndependent()
    {
        using CancellationTokenSource test = new(TimeSpan.FromSeconds(10));
        OwnerControlAdmission admission = new();
        TestClock clock = new();
        IDisposable poll = Assert.IsAssignableFrom<IDisposable>(admission.TryAdmitDashboardPoll());
        Task<IDisposable?> waiting = admission.WaitForReadAsync(clock, test.Token);
        Assert.False(waiting.IsCompleted);
        poll.Dispose();
        Assert.Null(admission.TryAdmitDashboardPoll());
        using (IDisposable manual = Assert.IsAssignableFrom<IDisposable>(await waiting.WaitAsync(test.Token)))
        {
            using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
            Task<IDisposable?> cancelled = admission.WaitForReadAsync(clock, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(test.Token));

            Task<IDisposable?> excess = admission.WaitForReadAsync(clock, test.Token);
            clock.Advance(TimeSpan.FromSeconds(2));
            Assert.Null(await excess.WaitAsync(test.Token));
        }

        using (admission.BeginMutation())
        {
            Assert.Null(admission.TryAdmitDashboardPoll());
            using IDisposable read = Assert.IsAssignableFrom<IDisposable>(
                await admission.WaitForReadAsync(clock, test.Token).WaitAsync(test.Token));
        }

        using IDisposable admittedAgain = Assert.IsAssignableFrom<IDisposable>(admission.TryAdmitDashboardPoll());
    }

    [Fact]
    public void PresentationDoesNotConfusePersistedHistoryWithLiveExecution()
    {
        OwnerScanActivity scan = new()
        {
            Id = 1,
            RootId = 1,
            Kind = OwnerScanKind.Initial,
            Status = OwnerScanStatus.Running,
            StartedAt = DateTimeOffset.UnixEpoch,
            CompletedAt = null,
            FilesDiscovered = 0,
            FilesProcessed = 0,
            FilesFailed = 0,
            CorrelationId = null,
            ClockSkew = true,
            VerifiedEnd = false,
            Reason = OwnerActivityReason.None,
        };
        Assert.Contains("clock skew", ActivityCopy.Describe(scan), StringComparison.Ordinal);
        Assert.Contains("dashboard", ActivityCopy.HistoryNotice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("in use", ActivityCopy.Guidance(OwnerActivityReason.ItemInUse), StringComparison.Ordinal);
        Assert.Contains("access", ActivityCopy.Guidance(OwnerActivityReason.Permission), StringComparison.Ordinal);
        Assert.Contains("Reconnect", ActivityCopy.Guidance(OwnerActivityReason.VolumeUnavailable), StringComparison.Ordinal);

        Assert.Contains("not confirmed running", ActivityCopy.Describe(Job(OwnerJobState.RetryDue)), StringComparison.Ordinal);
        Assert.Contains("See Scans", ActivityCopy.Describe(Job(OwnerJobState.Completed)), StringComparison.Ordinal);

        static OwnerJobActivity Job(OwnerJobState state) => new()
        {
            Id = 2,
            RootId = 1,
            Kind = OwnerJobKind.Reconcile,
            State = state,
            Attempts = 2,
            CreatedAt = DateTimeOffset.UnixEpoch,
            CompletedAt = state == OwnerJobState.Completed ? DateTimeOffset.UnixEpoch : null,
            NextRetryAt = state == OwnerJobState.RetryDue ? DateTimeOffset.UnixEpoch : null,
            Reason = state == OwnerJobState.RetryDue ? OwnerActivityReason.ServiceOrStorage : OwnerActivityReason.None,
        };
    }

    private sealed record Attempt(GetOwnerActivityRequest Request, CancellationToken Token)
    {
        internal TaskCompletionSource<OwnerActivityReadOutcome> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly Channel<Attempt> _attempts = Channel.CreateUnbounded<Attempt>();
        private readonly Channel<Action> _posts = Channel.CreateUnbounded<Action>();
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));

        internal Harness() => Controller = new(ReadAsync, Clock, action => _posts.Writer.TryWrite(action), new());
        internal ActivityController Controller { get; }
        internal TestClock Clock { get; } = new(DateTimeOffset.UnixEpoch);
        internal CancellationToken Timeout => _timeout.Token;

        internal async Task<Attempt> StartAsync()
        {
            Attempt attempt = await NextAttemptAsync();
            (await NextPostAsync())();
            Assert.True(Controller.State.IsLoading);
            return attempt;
        }

        internal async Task<ActivityState> CompleteAsync(Attempt attempt, OwnerActivityReadOutcome outcome)
        {
            attempt.Reply.SetResult(outcome);
            ActivityState state = await DeliverAsync();
            Assert.False(state.IsLoading);
            Assert.Equal(outcome, state.Outcome);
            return state;
        }

        internal async Task<ActivityState> DeliverAsync()
        {
            (await NextPostAsync())();
            return Controller.State;
        }

        internal ValueTask<Attempt> NextAttemptAsync() => _attempts.Reader.ReadAsync(Timeout);
        internal ValueTask<Action> NextPostAsync() => _posts.Reader.ReadAsync(Timeout);

        private Task<OwnerActivityReadOutcome> ReadAsync(GetOwnerActivityRequest request, CancellationToken token)
        {
            Attempt attempt = new(request, token);
            Assert.True(_attempts.Writer.TryWrite(attempt));
            return attempt.Reply.Task.WaitAsync(Timeout);
        }

        public async ValueTask DisposeAsync()
        {
            ValueTask closing = Controller.DisposeAsync();
            await _timeout.CancelAsync();
            await closing;
            _timeout.Dispose();
        }
    }
}
