using System.Collections.Concurrent;
using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Desktop.Tray;
using LocalFileIntelligence.Infrastructure.Ipc;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class DesktopInstanceCoordinatorTests
{
    [Fact]
    public async Task ElevationIsRefusedBeforeRegistrationOrUiConstruction()
    {
        Activation activation = new(new()) { IsElevated = true };
        DesktopInstanceCoordinator coordinator = new(activation, _ => false, TimeProvider.System, UnexpectedError);

        DesktopLaunchResult result = await coordinator.StartAsync(UnexpectedPrimary);

        Assert.Equal(DesktopLaunchOutcome.ElevationUnsupported, result.Outcome);
        Assert.Equal("DESKTOP_ELEVATION_UNSUPPORTED", result.ErrorCode);
        Assert.Equal(0, activation.Registrations);
        Assert.Equal(0, activation.Redirects);
    }

    [Fact]
    public async Task OnlyThePrimaryCreatesUiAndActivationBurstsCoalesceToAnOpen()
    {
        ActivationScope scope = new();
        await using PrimaryHost host = new(scope);
        Assert.Equal(DesktopLaunchOutcome.Primary, (await host.StartAsync(
            () => Parallel.For(0, 12, _ => host.Activation.Deliver()))).Outcome);
        using CancellationTokenSource timeout = new(TestTimeout);
        await host.ReadStarted.Task.WaitAsync(timeout.Token);
        host.Dispatcher.RunPending();
        Assert.Equal(new[] { "register", "show", "activate" }, host.Shell.Calls);

        Activation[] secondaries = Enumerable.Range(0, 8).Select(_ => new Activation(scope)).ToArray();
        Task<DesktopLaunchResult>[] launched = secondaries.Select(activation => Task.Run(() =>
            new DesktopInstanceCoordinator(activation, _ => false, TimeProvider.System, UnexpectedError)
                .StartAsync(UnexpectedPrimary, timeout.Token), timeout.Token)).ToArray();
        Assert.All(await Task.WhenAll(launched), result => Assert.Equal(DesktopLaunchOutcome.Redirected, result.Outcome));
        Assert.All(secondaries, activation => Assert.Equal(1, activation.Redirects));
        host.Dispatcher.RunPending();
        Assert.Equal(new[] { "register", "show", "activate", "activate" }, host.Shell.Calls);
        Assert.True(host.Shell.Registered);
    }

    [Theory]
    [InlineData(false, "DESKTOP_ACTIVATION_REDIRECT_FAILED")]
    [InlineData(true, "DESKTOP_ACTIVATION_REDIRECT_TIMEOUT")]
    public async Task SecondaryReturnsABoundedRedactedRedirectFailure(bool timeOut, string expectedCode)
    {
        ActivationScope scope = new();
        Assert.True(new Activation(scope).TryRegisterPrimary("fixture"));
        TaskCompletionSource unfinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Activation activation = new(scope)
        {
            Redirect = _ => timeOut ? unfinished.Task : throw new IOException("private synthetic exception"),
        };
        TestClock clock = new();
        DesktopInstanceCoordinator coordinator = new(activation, _ => false, clock, UnexpectedError);
        Task<DesktopLaunchResult> start = coordinator.StartAsync(UnexpectedPrimary);
        if (timeOut)
        {
            Assert.False(start.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(3));
        }

        DesktopLaunchResult result = await start.WaitAsync(TestTimeout);
        Assert.Equal(timeOut ? DesktopLaunchOutcome.RedirectTimedOut : DesktopLaunchOutcome.RedirectFailed, result.Outcome);
        Assert.Equal(expectedCode, result.ErrorCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.DoesNotContain("private", result.ErrorMessage);
        Assert.Equal(1, activation.Redirects);
        if (timeOut)
        {
            unfinished.SetException(new IOException("late synthetic exception"));
        }
    }

    [Fact]
    public async Task SecondaryCancellationPropagatesWithoutStartingUi()
    {
        ActivationScope scope = new();
        Assert.True(new Activation(scope).TryRegisterPrimary("fixture"));
        TaskCompletionSource unfinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stop = new();
        Activation activation = new(scope)
        {
            Redirect = token =>
            {
                Assert.Equal(stop.Token, token);
                return unfinished.Task.WaitAsync(token);
            },
        };
        DesktopInstanceCoordinator coordinator = new(activation, _ => false, TimeProvider.System, UnexpectedError);
        Task<DesktopLaunchResult> start = coordinator.StartAsync(UnexpectedPrimary, stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TestTimeout));
        Assert.Equal(1, activation.Redirects);
    }

    [Fact]
    public async Task ExitingInstanceIgnoresQueuedOpenAndReleasesKeyBeforeDrain()
    {
        ActivationScope scope = new();
        await using PrimaryHost old = new(scope, blockRead: true);
        await using PrimaryHost replacement = new(scope);
        Assert.Equal(DesktopLaunchOutcome.Primary, (await old.StartAsync()).Outcome);
        await old.ReadStarted.Task.WaitAsync(TestTimeout);
        old.Activation.Deliver();

        Task<DesktopExitResult> exit = old.Lifecycle.ExitAsync();
        Assert.False(exit.IsCompleted);
        Assert.False(old.Shell.Registered);
        Assert.Equal(DesktopLaunchOutcome.Primary, (await replacement.StartAsync()).Outcome);
        Assert.True(replacement.Shell.Registered);
        old.Dispatcher.RunPending();
        Assert.Single(old.Shell.Calls, call => call == "activate");
        Assert.Equal(0, replacement.Activation.Redirects);

        old.ReleaseRead();
        Assert.Equal(DesktopOperationOutcome.Completed, (await old.CompleteExitAsync()).Outcome);
        Assert.Equal(1, old.Activation.Releases);
    }

    [Fact]
    public async Task FailedPrimaryFactoryUnsubscribesAndReleasesTheKey()
    {
        ActivationScope scope = new();
        Activation activation = new(scope);
        DesktopInstanceCoordinator coordinator = new(activation, _ => false, TimeProvider.System, UnexpectedError);
        IOException expected = new("Synthetic factory failure.");

        Assert.Same(expected, await Assert.ThrowsAsync<IOException>(() => coordinator.StartAsync(_ => throw expected)));
        Assert.Equal(1, activation.Releases);
        Assert.Equal(0, activation.SubscriberCount);

        await using PrimaryHost replacement = new(scope);
        Assert.Equal(DesktopLaunchOutcome.Primary, (await replacement.StartAsync()).Outcome);
    }

    [Fact]
    public async Task FailedTrayStartupRemovesTheIconAndCancelsTheStartedRead()
    {
        ActivationScope scope = new();
        Activation activation = new(scope);
        TrayTestDispatcher dispatcher = new();
        using ManualResetEventSlim readStarted = new();
        using CancellationTokenSource timeout = new(TestTimeout);
        TaskCompletionSource<DashboardReadOutcome> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken readToken = default;
        TestClock clock = new();
        DashboardRefreshController dashboard = TrayTestDashboard.Create(token =>
        {
            readToken = token;
            readStarted.Set();
            return pending.Task.WaitAsync(TestTimeout, token);
        }, clock, dispatcher);
        InvalidOperationException expected = new("Synthetic initial tray update failure.");
        TrayTestShell shell = new()
        {
            BeforeEffect = effect =>
            {
                if (effect == "update")
                {
                    Assert.True(readStarted.Wait(TestTimeout));
                    throw expected;
                }
            },
        };
        DesktopInstanceCoordinator coordinator = new(activation, dispatcher.TryPost, clock, UnexpectedError);
        TrayLifecycle? attempted = null;

        Assert.Same(expected, await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.StartAsync(release =>
            attempted = new(dashboard, shell, shell, dispatcher.TryPost, clock, release, UnexpectedError))));
        Assert.True(readToken.IsCancellationRequested);
        Assert.False(shell.Registered);
        Assert.Equal(1, activation.Releases);
        Assert.Equal(0, activation.SubscriberCount);

        TrayLifecycle lifecycle = Assert.IsType<TrayLifecycle>(attempted);
        await dispatcher.RunUntilAsync(() => lifecycle.Completion.IsCompleted, timeout.Token);
        Assert.Equal(DesktopOperationOutcome.Completed, (await lifecycle.Completion).Outcome);
        Assert.Single(shell.Calls, call => call == "close");

        await using PrimaryHost replacement = new(scope);
        Assert.Equal(DesktopLaunchOutcome.Primary, (await replacement.StartAsync()).Outcome);
    }

    [Fact]
    public async Task RefusedDispatchIsReportedAndDoesNotConsumeFutureOpens()
    {
        await using PrimaryHost host = new(new());
        await host.StartAsync();
        host.AcceptActivation = false;
        host.Activation.Deliver();
        Assert.Equal("DESKTOP_ACTIVATION_DISPATCH_UNAVAILABLE", Assert.Single(host.Errors));

        host.AcceptActivation = true;
        host.Activation.Deliver();
        host.Dispatcher.RunPending();
        Assert.Equal(2, host.Shell.Calls.Count(call => call == "activate"));
    }

    private static TrayLifecycle UnexpectedPrimary(Action _) =>
        throw new InvalidOperationException("Secondary launch must not construct UI.");

    private static void UnexpectedError(string error) => Assert.Fail(error);

    private sealed class ActivationScope
    {
        internal Activation? Owner;
    }

    private sealed class Activation(ActivationScope scope) : IDesktopActivation
    {
        public bool IsElevated { get; init; }
        public event Action? Activated;

        internal int Registrations { get; private set; }
        internal int Redirects { get; private set; }
        internal int Releases { get; private set; }
        internal int SubscriberCount => Activated?.GetInvocationList().Length ?? 0;
        internal Func<CancellationToken, Task>? Redirect { get; init; }

        public bool TryRegisterPrimary(string key)
        {
            Registrations++;
            return Interlocked.CompareExchange(ref scope.Owner, this, null) is null;
        }

        public Task RedirectOpenAsync(CancellationToken cancellationToken)
        {
            Redirects++;
            if (Redirect is { } redirect)
            {
                return redirect(cancellationToken);
            }

            Assert.IsType<Activation>(Volatile.Read(ref scope.Owner)).Deliver();
            return Task.CompletedTask;
        }

        public void UnregisterKey()
        {
            Assert.Same(this, Interlocked.CompareExchange(ref scope.Owner, null, this));
            Releases++;
        }

        internal void Deliver() => Activated?.Invoke();
    }

    private sealed class PrimaryHost(ActivationScope scope, bool blockRead = false) : IAsyncDisposable
    {
        private readonly TaskCompletionSource<DashboardReadOutcome> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TestClock _clock = new();
        private TrayLifecycle? _lifecycle;

        internal Activation Activation { get; } = new(scope);
        internal ConcurrentQueue<string> Errors { get; } = new();
        internal TrayTestDispatcher Dispatcher { get; } = new();
        internal TrayTestShell Shell { get; } = new();
        internal TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TrayLifecycle Lifecycle => Assert.IsType<TrayLifecycle>(_lifecycle);
        internal bool AcceptActivation { get; set; } = true;

        internal Task<DesktopLaunchResult> StartAsync(Action? beforeReady = null)
        {
            DesktopInstanceCoordinator coordinator = new(
                Activation, action => AcceptActivation && Dispatcher.TryPost(action), _clock, Errors.Enqueue);
            return coordinator.StartAsync(release =>
            {
                Assert.Null(_lifecycle);
                beforeReady?.Invoke();
                _lifecycle = new(TrayTestDashboard.Create(ReadAsync, _clock, Dispatcher),
                    Shell, Shell, Dispatcher.TryPost, _clock, release, UnexpectedError);
                return _lifecycle;
            });
        }

        internal void ReleaseRead() => _read.TrySetResult(TrayTestDashboard.Ready());

        private Task<DashboardReadOutcome> ReadAsync(CancellationToken token)
        {
            ReadStarted.TrySetResult();
            return blockRead ? _read.Task : Task.FromResult(TrayTestDashboard.Ready());
        }

        internal async Task<DesktopExitResult> CompleteExitAsync()
        {
            using CancellationTokenSource timeout = new(TestTimeout);
            await Dispatcher.RunUntilAsync(() => Lifecycle.Completion.IsCompleted, timeout.Token);
            return await Lifecycle.Completion;
        }

        public async ValueTask DisposeAsync()
        {
            if (_lifecycle is not null)
            {
                _ = _lifecycle.ExitAsync();
                ReleaseRead();
                await CompleteExitAsync();
            }
        }
    }
}
