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
            () => Parallel.For(0, 12, _ => host.Activation.Deliver("--exit C:\\synthetic.txt")))).Outcome);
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
        old.Activation.Deliver("--exit");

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
    public async Task RefusedDispatchIsReportedAndDoesNotConsumeFutureOpens()
    {
        await using PrimaryHost host = new(new());
        await host.StartAsync();
        host.AcceptActivation = false;
        host.Activation.Deliver(null);
        Assert.Equal("DESKTOP_ACTIVATION_DISPATCH_UNAVAILABLE", Assert.Single(host.Errors));

        host.AcceptActivation = true;
        host.Activation.Deliver(null);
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
        public event Action<object?>? Activated;

        internal int Registrations { get; private set; }
        internal int Redirects { get; private set; }
        internal int Releases { get; private set; }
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

            Assert.IsType<Activation>(Volatile.Read(ref scope.Owner)).Deliver(null);
            return Task.CompletedTask;
        }

        public void UnregisterKey()
        {
            Assert.Same(this, Interlocked.CompareExchange(ref scope.Owner, null, this));
            Releases++;
        }

        internal void Deliver(object? payload) => Activated?.Invoke(payload);
    }

    private sealed class PrimaryHost(ActivationScope scope, bool blockRead = false) : IAsyncDisposable
    {
        private readonly TaskCompletionSource<DashboardReadOutcome> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TrayLifecycle? _lifecycle;

        internal Activation Activation { get; } = new(scope);
        internal List<string> Errors { get; } = [];
        internal TrayTestDispatcher Dispatcher { get; } = new();
        internal TrayTestShell Shell { get; } = new();
        internal TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TrayLifecycle Lifecycle => Assert.IsType<TrayLifecycle>(_lifecycle);
        internal bool AcceptActivation { get; set; } = true;

        internal Task<DesktopLaunchResult> StartAsync(Action? beforeReady = null)
        {
            DesktopInstanceCoordinator coordinator = new(
                Activation, action => AcceptActivation && Dispatcher.TryPost(action), TimeProvider.System, Errors.Add);
            return coordinator.StartAsync(release =>
            {
                Assert.Null(_lifecycle);
                beforeReady?.Invoke();
                _lifecycle = new(TrayTestDashboard.Create(ReadAsync, TimeProvider.System, Dispatcher),
                    Shell, Shell, Dispatcher.TryPost, TimeProvider.System, release, UnexpectedError);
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
