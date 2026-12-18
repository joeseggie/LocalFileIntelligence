using System.Runtime.InteropServices;
using System.Threading.Channels;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop;
using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Desktop.Tray;
using LocalFileIntelligence.Infrastructure.Ipc;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class TrayLifecycleTests
{
    [Fact]
    public void InteractiveInputsSelectWindowAndTrayEffects()
    {
        TrayState visible = new(TrayMode.Visible, IconRegistered: true);
        TrayState hidden = visible with { Mode = TrayMode.Hidden };
        TrayState noIcon = visible with { IconRegistered = false };
        TrayState pending = visible with { SessionEnding = true };
        TrayState exiting = new(TrayMode.Exiting);
        (TrayState Start, TrayInput Input, TrayState End, TrayEffect Effects)[] cases =
        [
            (hidden, TrayInput.Open, visible, TrayEffect.Show | TrayEffect.Activate),
            (visible, TrayInput.Open, visible, TrayEffect.Activate),
            (visible, TrayInput.WindowHidden, hidden, TrayEffect.None),
            (hidden, TrayInput.WindowVisible, visible, TrayEffect.None),
            (hidden, TrayInput.ShellRecreated, hidden, TrayEffect.RegisterIcon),
            (noIcon, TrayInput.IconRegistered, visible, TrayEffect.None),
            (hidden, TrayInput.IconUnavailable, noIcon, TrayEffect.Show | TrayEffect.Activate),
            (visible, TrayInput.IconUnavailable, noIcon, TrayEffect.None),
            (visible, TrayInput.CloseRequested, hidden, TrayEffect.CancelClose | TrayEffect.Hide),
            (noIcon, TrayInput.CloseRequested, exiting, TrayEffect.CancelClose | TrayEffect.Hide | TrayEffect.BeginExit),
            (visible, TrayInput.SessionEndPending, pending, TrayEffect.None),
            (pending, TrayInput.CloseRequested, pending, TrayEffect.CancelClose),
            (pending, TrayInput.SessionEndCanceled, visible, TrayEffect.None),
            (pending, TrayInput.SessionEndConfirmed, exiting with { SessionEnding = true }, TrayEffect.BeginExit),
            (pending, TrayInput.ExitRequested, exiting with { SessionEnding = true }, TrayEffect.BeginExit),
            (visible, TrayInput.ExitRequested, exiting, TrayEffect.Hide | TrayEffect.BeginExit),
        ];
        foreach (var (start, input, end, effects) in cases)
        {
            Assert.Equal((end, effects), start.Apply(input));
        }
    }

    [Fact]
    public void TeardownIgnoresEveryInputExceptThePendingAndFinalClose()
    {
        TrayState exiting = new(TrayMode.Exiting);
        TrayState closed = new(TrayMode.Closed);
        foreach (TrayInput input in Enum.GetValues<TrayInput>())
        {
            var expected = input switch
            {
                TrayInput.CloseRequested => (exiting, TrayEffect.CancelClose),
                TrayInput.ExitFinished => (closed, TrayEffect.None),
                _ => (exiting, TrayEffect.None),
            };
            Assert.Equal(expected, exiting.Apply(input));
            Assert.Equal((closed, TrayEffect.None), closed.Apply(input));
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
    public async Task ReopenWithBusyAdmissionKeepsThePreviousResultFromAppearingCurrent()
    {
        await using Harness harness = new();
        harness.Lifecycle.Start();
        (await harness.NextReadAsync()).Reply.SetResult(TrayTestDashboard.Ready());
        await harness.WaitForStatusAsync("Service healthy");
        Assert.Equal(TimeSpan.FromSeconds(10), await harness.NextTimerAsync());

        Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));
        using IDisposable held = Assert.IsAssignableFrom<IDisposable>(harness.Admission.TryReserveDashboardPoll());
        bool busyDelivered = false;
        harness.Dashboard.StateChanged += state => busyDelivered |= state.IsRefreshBusy;
        harness.Lifecycle.Process(TrayInput.Open);
        Assert.Equal(TimeSpan.FromSeconds(2), await harness.NextTimerAsync());
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        await harness.WaitForAsync(() => busyDelivered);

        Assert.False(harness.HasReadWaiting);
        Assert.Contains("Checking status...", harness.Shell.Status);
        held.Dispose();
        harness.Dashboard.Refresh();
        (await harness.NextReadAsync()).Reply.SetResult(TrayTestDashboard.Ready(DashboardHealth.Degraded));
        await harness.WaitForStatusAsync("Service degraded");
    }

    [Fact]
    public async Task ReopenWithTerminalFailureAndBusyAdmissionOffersRefresh()
    {
        await using Harness harness = new();
        harness.Lifecycle.Start();
        (await harness.NextReadAsync()).Reply.SetResult(new(DashboardReadState.AccessDenied));
        await harness.WaitForStatusAsync("Status access denied");
        Assert.Equal(DashboardPauseReason.TerminalFailure, harness.Dashboard.State.PauseReason);

        Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));
        using IDisposable held = Assert.IsAssignableFrom<IDisposable>(harness.Admission.TryReserveDashboardPoll());
        bool busyDelivered = false;
        harness.Dashboard.StateChanged += state => busyDelivered |= state.IsRefreshBusy;
        harness.Lifecycle.Process(TrayInput.Open);
        Assert.Equal(TimeSpan.FromSeconds(2), await harness.NextTimerAsync());
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        await harness.WaitForAsync(() => busyDelivered);

        Assert.False(harness.HasReadWaiting);
        Assert.Equal("Local File Intelligence: Last check: Status access denied. Use dashboard Refresh to retry.",
            harness.Shell.Status);
        held.Dispose();
        harness.Dashboard.Refresh();
        Attempt retry = await harness.NextReadAsync();
        harness.Dispatcher.RunPending();
        Assert.Contains("Checking status...", harness.Shell.Status);
        retry.Reply.SetResult(TrayTestDashboard.Ready());
        await harness.WaitForStatusAsync("Service healthy");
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
            Assert.Equal(3, harness.Shell.Calls.Count(call => call == "register"));
            Assert.DoesNotContain("remove", harness.Shell.Calls);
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

    [Theory]
    [InlineData(false, "invalid")]
    [InlineData(false, "external")]
    [InlineData(false, "unauthorized")]
    [InlineData(true, "invalid")]
    [InlineData(true, "external")]
    [InlineData(true, "unauthorized")]
    public async Task ThrowingIconRegistrationLeavesWindowReachable(bool afterExplorerRestart, string failureKind)
    {
        await using Harness harness = new();
        if (afterExplorerRestart)
        {
            harness.Lifecycle.Start();
            await harness.NextReadAsync();
            Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));
        }

        harness.Shell.BeforeEffect = effect =>
        {
            if (effect == "register")
            {
                throw failureKind switch
                {
                    "invalid" => new InvalidOperationException(),
                    "external" => new COMException(),
                    _ => new UnauthorizedAccessException(),
                };
            }
        };

        if (afterExplorerRestart)
        {
            harness.Lifecycle.Process(TrayInput.ShellRecreated);
        }
        else
        {
            harness.Lifecycle.Start();
        }

        Assert.False(harness.Shell.Registered);
        Assert.Equal(afterExplorerRestart ? 2 : 1, harness.Shell.Calls.Count(call => call == "show"));
        Assert.Equal("DESKTOP_TRAY_UNAVAILABLE", Assert.Single(harness.Errors));
        Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));
        Assert.Equal(DesktopOperationOutcome.Completed, (await harness.CompleteExitAsync()).Outcome);
        Assert.Single(harness.Shell.Calls, call => call == "close");
    }

    [Theory]
    [InlineData("none")]
    [InlineData("invalid")]
    [InlineData("external")]
    [InlineData("unauthorized")]
    public async Task FailedHideStatusUpdateMakesTheWindowReachableAgain(string removalFailure)
    {
        await using Harness harness = new();
        harness.Lifecycle.Start();
        (await harness.NextReadAsync()).Reply.SetResult(TrayTestDashboard.Ready());
        await harness.WaitForStatusAsync("Service healthy");
        harness.Shell.CanUpdate = false;
        harness.Shell.BeforeEffect = effect =>
        {
            if (effect == "remove")
            {
                Exception? failure = removalFailure switch
                {
                    "invalid" => new InvalidOperationException(),
                    "external" => new COMException(),
                    "unauthorized" => new UnauthorizedAccessException(),
                    _ => null,
                };
                if (failure is not null)
                {
                    throw failure;
                }
            }
        };

        Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));

        Assert.Equal(new[] { "hide", "remove", "show", "activate" }, harness.Shell.Calls.TakeLast(4));
        Assert.Equal("DESKTOP_TRAY_UNAVAILABLE", Assert.Single(harness.Errors));
        harness.Shell.BeforeEffect = null;
        Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));
        Assert.Equal(DesktopOperationOutcome.Completed, (await harness.CompleteExitAsync()).Outcome);
        Assert.False(harness.Shell.Registered);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("external")]
    [InlineData("unauthorized")]
    public async Task ThrowingHideStatusUpdateMakesTheWindowReachableAgain(string updateFailure)
    {
        await using Harness harness = new();
        harness.Lifecycle.Start();
        (await harness.NextReadAsync()).Reply.SetResult(TrayTestDashboard.Ready());
        await harness.WaitForStatusAsync("Service healthy");
        harness.Shell.BeforeEffect = effect =>
        {
            if (effect == "update")
            {
                throw updateFailure switch
                {
                    "invalid" => new InvalidOperationException(),
                    "external" => new COMException(),
                    _ => new UnauthorizedAccessException(),
                };
            }
        };

        Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));
        Assert.Equal(new[] { "hide", "remove", "show", "activate" }, harness.Shell.Calls.TakeLast(4));
        Assert.False(harness.Shell.Registered);
        Assert.Equal("DESKTOP_TRAY_UNAVAILABLE", Assert.Single(harness.Errors));
        harness.Shell.BeforeEffect = null;
        Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));
        Assert.Equal(DesktopOperationOutcome.Completed, (await harness.CompleteExitAsync()).Outcome);
    }

    [Fact]
    public async Task ThrowingInitialStatusUpdateKeepsWindowReachable()
    {
        await using Harness harness = new();
        harness.Shell.BeforeEffect = effect =>
        {
            if (effect == "update")
            {
                throw new InvalidOperationException();
            }
        };

        harness.Lifecycle.Start();

        Assert.False(harness.Shell.Registered);
        Assert.Equal("DESKTOP_TRAY_UNAVAILABLE", Assert.Single(harness.Errors));
        Assert.Single(harness.Shell.Calls, call => call == "show");
        harness.Shell.BeforeEffect = null;
        Assert.True(harness.Lifecycle.Process(TrayInput.CloseRequested));
        Assert.Equal(DesktopOperationOutcome.Completed, (await harness.CompleteExitAsync()).Outcome);
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("hide")]
    [InlineData("release")]
    [InlineData("close")]
    public async Task AdapterFaultDoesNotPreventTheRestOfExit(string failingEffect)
    {
        await using Harness harness = new();
        harness.Lifecycle.Start();
        Attempt attempt = await harness.NextReadAsync();
        harness.Shell.BeforeEffect = FailSelectedEffect;
        harness.Releasing = () => FailSelectedEffect("release");

        Task<DesktopExitResult> exit = harness.Lifecycle.ExitAsync();
        Assert.Same(exit, harness.Lifecycle.ExitAsync());
        Assert.True(attempt.Token.IsCancellationRequested);
        Assert.Equal(new[] { "remove", "hide", "release" }, harness.Shell.Calls.TakeLast(3));

        DesktopExitResult result = await harness.CompleteExitAsync();
        Assert.Equal(DesktopOperationOutcome.Failed, result.Outcome);
        Assert.Equal("DESKTOP_SHUTDOWN_FAILED", result.ErrorCode);
        Assert.Single(harness.Shell.Calls, call => call == "close");
        Assert.False(harness.Lifecycle.Process(TrayInput.CloseRequested));

        void FailSelectedEffect(string effect)
        {
            if (effect == failingEffect)
            {
                throw new COMException("private synthetic exception");
            }
        }
    }

    [Fact]
    public async Task RefusedFinalDispatchDoesNotKeepCancelingClose()
    {
        await using Harness harness = new();
        harness.Lifecycle.Start();
        await harness.NextReadAsync();
        harness.AcceptExitDispatch = false;

        DesktopExitResult result = await harness.Lifecycle.ExitAsync().WaitAsync(TestTimeout);

        Assert.Equal("DESKTOP_SHUTDOWN_FAILED", result.ErrorCode);
        Assert.False(harness.Shell.Registered);
        Assert.False(harness.Lifecycle.Process(TrayInput.CloseRequested));
        Assert.DoesNotContain("close", harness.Shell.Calls);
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
        await using Harness harness = new(ignoreCancellation: true);
        harness.Lifecycle.Start();
        (await harness.NextReadAsync()).Reply.SetException(new TimeoutException("private synthetic exception"));
        await Assert.ThrowsAsync<TimeoutException>(() => harness.Dashboard.DisposeAsync().AsTask());

        _ = harness.Lifecycle.ExitAsync();
        DesktopExitResult result = await harness.CompleteExitAsync();
        harness.Dispatcher.RunPending();
        Assert.Equal(DesktopOperationOutcome.Failed, result.Outcome);
        Assert.Equal("DESKTOP_SHUTDOWN_FAILED", result.ErrorCode);
        Assert.Single(harness.Shell.Calls, call => call == "close");
        Assert.DoesNotContain(harness.Shell.StatusHistory, text =>
            text.Contains("healthy", StringComparison.OrdinalIgnoreCase) || text.Contains("private", StringComparison.Ordinal));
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

    [Theory]
    [InlineData(null, "Status unavailable")]
    [InlineData(DashboardHealth.Degraded, "Service degraded")]
    [InlineData(DashboardHealth.Unknown, "Service health unknown")]
    public void HiddenTrayQualifiesHealthThatIsNotKnownToBeGood(DashboardHealth? health, string expected)
    {
        DashboardReadOutcome ready = TrayTestDashboard.Ready(health ?? DashboardHealth.Healthy);
        DashboardState state = new() { Outcome = ready, Snapshot = health is null ? null : ready.Snapshot };

        Assert.Equal($"Local File Intelligence: {expected}", TrayStatusText.For(state, visible: true, checkingAfterResume: false));
        Assert.Equal($"Local File Intelligence: Last check: {expected}. Open to retry.",
            TrayStatusText.For(state, visible: false, checkingAfterResume: false));
    }

    [Theory]
    [InlineData(DashboardReadState.StatusBusy, "Service busy")]
    [InlineData(DashboardReadState.ServiceNotReachable, "Service unavailable")]
    [InlineData(DashboardReadState.TimedOut, "Status check timed out")]
    [InlineData(DashboardReadState.AccessDenied, "Status access denied")]
    [InlineData(DashboardReadState.CapabilityUnavailable, "Status access not configured")]
    [InlineData(DashboardReadState.IdentityUnverified, "Service identity unverified")]
    [InlineData(DashboardReadState.Incompatible, "Service version incompatible")]
    public void VisibleTrayDistinguishesServiceAndAccessFailures(DashboardReadState outcome, string expected) =>
        Assert.Equal($"Local File Intelligence: {expected}",
            TrayStatusText.For(new() { Outcome = new(outcome) }, visible: true, checkingAfterResume: false));

    [Fact]
    public void StatusStaysBoundedAndRedactedAcrossEveryReadOutcome()
    {
        const string prefix = "Local File Intelligence: ";
        bool[] options = [false, true];
        DashboardHealth?[] healthCases = [null, DashboardHealth.Healthy, DashboardHealth.Degraded, DashboardHealth.Unknown];
        DashboardPauseReason?[] pauses = [null, DashboardPauseReason.RetryExhausted, DashboardPauseReason.TerminalFailure];
        var cases = from outcome in Enum.GetValues<DashboardReadState>().Append((DashboardReadState)int.MaxValue)
                    from health in healthCases
                    from visible in options
                    from stale in options
                    from refreshing in options
                    from checking in options
                    from pause in pauses
                    select (outcome, health, visible, stale, refreshing, checking, pause);
        foreach (var (outcome, health, visible, stale, refreshing, checking, pause) in cases)
        {
            DashboardReadOutcome ready = TrayTestDashboard.Ready(health ?? DashboardHealth.Healthy);
            DashboardState state = new()
            {
                Outcome = ready with { State = outcome },
                Snapshot = health is null ? null : ready.Snapshot,
                LastAttemptAt = ready.Snapshot?.EvaluatedAt,
                IsStale = stale,
                IsRefreshing = refreshing,
                PauseReason = pause,
            };
            string text = TrayStatusText.For(state, visible, checking);
            Assert.StartsWith(prefix, text);
            Assert.InRange(text.Length, prefix.Length + 1, 127);
            Assert.DoesNotContain("867539", text);
            Assert.DoesNotContain("921486", text);
            Assert.DoesNotContain("2026", text);
            Assert.DoesNotContain("69f029e0", text);
            if (visible && checking)
            {
                Assert.Equal(prefix + "Checking status...", text);
            }

            if (!visible || outcome != DashboardReadState.Ready || health != DashboardHealth.Healthy
                || stale || refreshing || checking || pause is not null)
            {
                Assert.DoesNotContain("healthy", text);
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
            Dashboard = TrayTestDashboard.Create(ReadAsync, Clock, Dispatcher, Admission);
            Lifecycle = new(Dashboard, Shell, Shell, action => AcceptExitDispatch && Dispatcher.TryPost(action), Clock, () =>
            {
                Shell.Calls.Add("release");
                Releasing?.Invoke();
            }, Errors.Add);
        }

        internal TrayTestDispatcher Dispatcher { get; } = new();
        internal OwnerControlAdmission Admission { get; } = new();
        internal TrayTestShell Shell { get; } = new();
        internal List<string> Errors { get; } = [];
        internal DashboardRefreshController Dashboard { get; }
        internal TrayLifecycle Lifecycle { get; }
        internal TestClock Clock { get; }
        internal Action? Releasing { get; set; }
        internal bool AcceptExitDispatch { get; set; } = true;
        internal bool HasReadWaiting => _attempts.Reader.TryPeek(out _);

        internal ValueTask<Attempt> NextReadAsync() => _attempts.Reader.ReadAsync(_stop.Token);

        internal ValueTask<TimeSpan> NextTimerAsync() => _timers.Reader.ReadAsync(_stop.Token);

        internal Task WaitForStatusAsync(string status) =>
            Dispatcher.RunUntilAsync(() => Shell.Status?.Contains(status, StringComparison.Ordinal) == true, _stop.Token);

        internal Task WaitForAsync(Func<bool> done) => Dispatcher.RunUntilAsync(done, _stop.Token);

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
