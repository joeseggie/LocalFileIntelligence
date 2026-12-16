using System.Threading.Channels;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Desktop.Tray;
using LocalFileIntelligence.Infrastructure.Ipc;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class TrayLifecycleTests
{
    [Fact]
    public void CloseAndSessionEndSelectDistinctEffects()
    {
        TrayState visible = new(TrayMode.Visible, IconRegistered: true);
        TrayState pending = visible with { SessionEnding = true };
        TrayState exiting = new(TrayMode.Exiting);
        (TrayState Start, TrayInput Input, TrayState End, TrayEffect Effects)[] cases =
        [
            (visible, TrayInput.CloseRequested, visible with { Mode = TrayMode.Hidden }, TrayEffect.CancelClose | TrayEffect.Hide),
            (visible with { IconRegistered = false }, TrayInput.CloseRequested, exiting,
                TrayEffect.CancelClose | TrayEffect.Hide | TrayEffect.BeginExit),
            (pending, TrayInput.CloseRequested, pending, TrayEffect.CancelClose),
            (pending, TrayInput.SessionEndCanceled, visible, TrayEffect.None),
            (pending, TrayInput.SessionEndConfirmed, exiting with { SessionEnding = true }, TrayEffect.BeginExit),
            (exiting, TrayInput.CloseRequested, exiting, TrayEffect.CancelClose),
            (exiting, TrayInput.Open, exiting, TrayEffect.None),
            (exiting, TrayInput.ShellRecreated, exiting, TrayEffect.None),
            (exiting, TrayInput.ExitFinished, new(TrayMode.Closed), TrayEffect.None),
        ];
        foreach (var (start, input, end, effects) in cases)
        {
            Assert.Equal((end, effects), start.Apply(input));
        }
    }

    [Fact]
    public async Task CloseCancelsAReadAndTaskbarRestoreDoesNotPublishItsOldOutcome()
    {
        await using Harness harness = new(ignoreCancellation: true);
        harness.Lifecycle.Start();
        Attempt first = await harness.NextReadAsync();
        Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));
        Assert.True(first.Token.IsCancellationRequested);
        Assert.Contains("Open to check status.", harness.Shell.Status);

        harness.Lifecycle.Process(TrayInput.WindowVisible);
        harness.Dispatcher.RunPending();
        Assert.Contains("Checking status...", harness.Shell.Status);
        Assert.False(harness.HasReadWaiting);
        first.Reply.SetResult(TrayTestDashboard.Ready());

        Attempt next = await harness.NextReadAsync();
        harness.Dispatcher.RunPending();
        Assert.Contains("Checking status...", harness.Shell.Status);
        next.Reply.SetResult(TrayTestDashboard.Ready(DashboardHealth.Degraded));
        await harness.WaitForStatusAsync("Service degraded");

        harness.Lifecycle.Process(TrayInput.Open);
        Assert.False(harness.HasReadWaiting);
        Assert.Single(harness.Shell.Calls, call => call == "show");
    }

    [Fact]
    public async Task MinimizedTrayQualifiesDeniedStatusAndRestoreRetriesOnce()
    {
        await using Harness harness = new();
        harness.Lifecycle.Start();
        (await harness.NextReadAsync()).Reply.SetResult(new(DashboardReadState.AccessDenied));
        await harness.WaitForStatusAsync("Status access denied");
        Assert.Equal(DashboardPauseReason.TerminalFailure, harness.Dashboard.State.PauseReason);

        harness.Lifecycle.Process(TrayInput.WindowHidden);
        Assert.DoesNotContain("hide", harness.Shell.Calls);
        Assert.Contains("Last check: Status access denied. Open to retry.", harness.Shell.Status);
        harness.Lifecycle.Process(TrayInput.WindowVisible);
        harness.Lifecycle.Process(TrayInput.WindowVisible);
        Assert.Contains("Checking status...", harness.Shell.Status);
        (await harness.NextReadAsync()).Reply.SetResult(TrayTestDashboard.Ready());
        await harness.WaitForStatusAsync("Service healthy");
        Assert.Null(harness.Dashboard.State.PauseReason);
        Assert.False(harness.HasReadWaiting);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailableIconLeavesWindowReachableAndCloseExits(bool afterExplorerRestart)
    {
        await using Harness harness = new();
        harness.Shell.CanRegister = afterExplorerRestart;
        harness.Lifecycle.Start();
        (await harness.NextReadAsync()).Reply.SetResult(TrayTestDashboard.Ready());

        if (afterExplorerRestart)
        {
            Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));
            harness.Lifecycle.Process(TrayInput.ShellRecreated);
            harness.Lifecycle.Process(TrayInput.ShellRecreated);
            Assert.True(harness.Shell.Registered);
            Assert.Single(harness.Shell.Calls, call => call == "show");
            harness.Shell.CanRegister = false;
            harness.Lifecycle.Process(TrayInput.ShellRecreated);
            Assert.Equal(2, harness.Shell.Calls.Count(call => call == "show"));
        }
        else
        {
            Assert.Single(harness.Shell.Calls, call => call == "show");
        }

        Assert.False(harness.Shell.Registered);
        Assert.Equal("DESKTOP_TRAY_UNAVAILABLE", Assert.Single(harness.Errors));
        Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));
        DesktopExitResult result = await harness.CompleteExitAsync();
        Assert.Equal(DesktopOperationOutcome.Completed, result.Outcome);
        Assert.Single(harness.Shell.Calls, call => call == "close");
    }

    [Fact]
    public async Task CancellationResistantReadCannotKeepTheIconOrBlockExit()
    {
        await using Harness harness = new(ignoreCancellation: true);
        harness.Lifecycle.Start();
        Attempt blocked = await harness.NextReadAsync();
        harness.Shell.Closing = () => Assert.False(harness.Lifecycle.Process(TrayInput.CloseRequested));

        Task<DesktopExitResult> exit = harness.Lifecycle.ExitAsync();
        Assert.Same(exit, harness.Lifecycle.ExitAsync());
        Assert.True(blocked.Token.IsCancellationRequested);
        Assert.False(harness.Shell.Registered);
        Assert.Equal(new[] { "remove", "hide", "release" }, harness.Shell.Calls.TakeLast(3));
        Assert.False(exit.IsCompleted);

        harness.Lifecycle.Process(TrayInput.Open);
        harness.Lifecycle.Process(TrayInput.ShellRecreated);
        Assert.Single(harness.Shell.Calls, call => call == "register");
        Assert.Single(harness.Shell.Calls, call => call == "show");
        Assert.Equal(TimeSpan.FromSeconds(3), await harness.NextTimerAsync());
        harness.Clock.Advance(TimeSpan.FromSeconds(3));

        DesktopExitResult result = await harness.CompleteExitAsync();
        Assert.Equal(DesktopOperationOutcome.TimedOut, result.Outcome);
        Assert.Equal("DESKTOP_SHUTDOWN_TIMEOUT", result.ErrorCode);
        Assert.Single(harness.Shell.Calls, call => call == "close");
        blocked.Reply.SetResult(TrayTestDashboard.Ready());
        await harness.Dashboard.DisposeAsync();
    }

    [Fact]
    public async Task UnexpectedPollFaultStillClosesWithRedactedFailure()
    {
        await using Harness harness = new();
        harness.Lifecycle.Start();
        (await harness.NextReadAsync()).Reply.SetException(new TimeoutException("private synthetic exception"));
        Assert.Contains("Checking status...", harness.Shell.Status);

        _ = harness.Lifecycle.ExitAsync();
        DesktopExitResult result = await harness.CompleteExitAsync();
        Assert.Equal(DesktopOperationOutcome.Failed, result.Outcome);
        Assert.Equal("DESKTOP_SHUTDOWN_FAILED", result.ErrorCode);
        Assert.Single(harness.Shell.Calls, call => call == "close");
    }

    [Fact]
    public async Task SessionEndCancellationKeepsTheIconAndConfirmationExitsWithoutHiding()
    {
        await using Harness harness = new();
        harness.Lifecycle.Start();
        (await harness.NextReadAsync()).Reply.SetResult(TrayTestDashboard.Ready());
        await harness.WaitForStatusAsync("Service healthy");

        harness.Lifecycle.Process(TrayInput.SessionEndPending);
        Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));
        Assert.DoesNotContain("hide", harness.Shell.Calls);
        harness.Lifecycle.Process(TrayInput.SessionEndCanceled);
        harness.Lifecycle.Process(TrayInput.Open);
        Assert.True(harness.Shell.Registered);
        Assert.False(harness.Lifecycle.Completion.IsCompleted);

        harness.Lifecycle.Process(TrayInput.SessionEndPending);
        harness.Lifecycle.Process(TrayInput.SessionEndConfirmed);
        Assert.False(harness.Shell.Registered);
        Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));
        Assert.Equal(DesktopOperationOutcome.Completed, (await harness.CompleteExitAsync()).Outcome);
        Assert.DoesNotContain("hide", harness.Shell.Calls);
        Assert.Single(harness.Shell.Calls, call => call == "close");
    }

    [Fact]
    public async Task BusyFirstReadAfterHandoffKeepsTheControllersTransientRetry()
    {
        await using Harness harness = new();
        harness.Lifecycle.Start();
        (await harness.NextReadAsync()).Reply.SetResult(new(DashboardReadState.StatusBusy));
        await harness.WaitForStatusAsync("Service busy");
        Assert.Null(harness.Dashboard.State.PauseReason);
        Assert.Equal(TimeSpan.FromSeconds(10), await harness.NextTimerAsync());

        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        (await harness.NextReadAsync()).Reply.SetResult(TrayTestDashboard.Ready());
        await harness.WaitForStatusAsync("Service healthy");
    }

    [Fact]
    public void StatusStaysBoundedAndRedactedAcrossEveryReadOutcome()
    {
        const string prefix = "Local File Intelligence: ";
        DashboardReadOutcome ready = TrayTestDashboard.Ready();
        foreach (DashboardReadState outcome in Enum.GetValues<DashboardReadState>().Append((DashboardReadState)int.MaxValue))
        {
            foreach (bool visible in new[] { false, true })
            {
                foreach (bool stale in new[] { false, true })
                {
                    foreach (bool refreshing in new[] { false, true })
                    {
                        foreach (DashboardPauseReason? pause in new DashboardPauseReason?[]
                        {
                            null, DashboardPauseReason.RetryExhausted, DashboardPauseReason.TerminalFailure,
                        })
                        {
                            DashboardState state = new()
                            {
                                Outcome = ready with { State = outcome },
                                Snapshot = ready.Snapshot,
                                LastAttemptAt = ready.Snapshot?.EvaluatedAt,
                                IsStale = stale,
                                IsRefreshing = refreshing,
                                PauseReason = pause,
                            };
                            string text = TrayStatusText.For(state, visible, checkingAfterResume: false);
                            Assert.StartsWith(prefix, text);
                            Assert.InRange(text.Length, prefix.Length + 1, 127);
                            Assert.DoesNotContain("867539", text);
                            Assert.DoesNotContain("921486", text);
                            Assert.DoesNotContain("2026", text);
                            Assert.DoesNotContain("69f029e0", text);
                            if (!visible || outcome != DashboardReadState.Ready || stale || refreshing || pause is not null)
                            {
                                Assert.DoesNotContain("healthy", text);
                            }
                        }
                    }
                }
            }
        }
    }

    private sealed record Attempt(CancellationToken Token)
    {
        internal TaskCompletionSource<DashboardReadOutcome> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly Channel<Attempt> _attempts = Channel.CreateUnbounded<Attempt>();
        private readonly Channel<TimeSpan> _timers = Channel.CreateUnbounded<TimeSpan>();
        private readonly CancellationTokenSource _stop = new(TestTimeout);
        private readonly bool _ignoreCancellation;

        internal Harness(bool ignoreCancellation = false)
        {
            _ignoreCancellation = ignoreCancellation;
            Clock = new() { TimerCreated = due => _timers.Writer.TryWrite(due) };
            Dashboard = TrayTestDashboard.Create(ReadAsync, Clock, Dispatcher);
            Lifecycle = new(Dashboard, Shell, Shell, Dispatcher.TryPost, Clock, () => Shell.Calls.Add("release"), Errors.Add);
        }

        internal TrayTestDispatcher Dispatcher { get; } = new();
        internal TrayTestShell Shell { get; } = new();
        internal List<string> Errors { get; } = [];
        internal DashboardRefreshController Dashboard { get; }
        internal TrayLifecycle Lifecycle { get; }
        internal TestClock Clock { get; }
        internal bool HasReadWaiting => _attempts.Reader.TryPeek(out _);

        internal ValueTask<Attempt> NextReadAsync() => _attempts.Reader.ReadAsync(_stop.Token);

        internal ValueTask<TimeSpan> NextTimerAsync() => _timers.Reader.ReadAsync(_stop.Token);

        internal Task WaitForStatusAsync(string status) =>
            Dispatcher.RunUntilAsync(() => Shell.Status?.Contains(status, StringComparison.Ordinal) == true, _stop.Token);

        internal async Task<DesktopExitResult> CompleteExitAsync()
        {
            await Dispatcher.RunUntilAsync(() => Lifecycle.Completion.IsCompleted, _stop.Token);
            return await Lifecycle.Completion;
        }

        private Task<DashboardReadOutcome> ReadAsync(CancellationToken token)
        {
            Attempt attempt = new(token);
            Assert.True(_attempts.Writer.TryWrite(attempt));
            return attempt.Reply.Task.WaitAsync(_ignoreCancellation ? _stop.Token : token);
        }

        public async ValueTask DisposeAsync()
        {
            Task<DesktopExitResult> exit = Lifecycle.ExitAsync();
            await _stop.CancelAsync();
            _stop.Dispose();
            using CancellationTokenSource cleanup = new(TestTimeout);
            await Dispatcher.RunUntilAsync(() => exit.IsCompleted, cleanup.Token);
            await exit;
        }
    }
}
