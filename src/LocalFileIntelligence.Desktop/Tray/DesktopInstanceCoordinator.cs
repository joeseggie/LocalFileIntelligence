namespace LocalFileIntelligence.Desktop.Tray;

internal interface IDesktopActivation
{
    bool IsElevated { get; }
    event Action? Activated;

    // The adapter scopes the key to the interactive user and session.
    bool TryRegisterPrimary(string key);
    Task RedirectOpenAsync(CancellationToken cancellationToken);
    void UnregisterKey();
}

internal enum DesktopLaunchOutcome
{
    Primary,
    Redirected,
    ElevationUnsupported,
    RedirectFailed,
    RedirectTimedOut,
}

internal readonly record struct DesktopLaunchResult(DesktopLaunchOutcome Outcome)
{
    internal string? ErrorCode => Outcome switch
    {
        DesktopLaunchOutcome.ElevationUnsupported => "DESKTOP_ELEVATION_UNSUPPORTED",
        DesktopLaunchOutcome.RedirectFailed => "DESKTOP_ACTIVATION_REDIRECT_FAILED",
        DesktopLaunchOutcome.RedirectTimedOut => "DESKTOP_ACTIVATION_REDIRECT_TIMEOUT",
        _ => null,
    };

    internal string? ErrorMessage => Outcome switch
    {
        DesktopLaunchOutcome.ElevationUnsupported => "Open Local File Intelligence without elevation.",
        DesktopLaunchOutcome.RedirectFailed => "Could not open the existing Local File Intelligence window.",
        DesktopLaunchOutcome.RedirectTimedOut => "The existing Local File Intelligence window did not respond.",
        _ => null,
    };
}

// The activation error sink must be thread-safe and not touch UI: it can run when an off-thread post fails.
internal sealed class DesktopInstanceCoordinator(
    IDesktopActivation activation, Func<Action, bool> tryPost, TimeProvider clock, Action<string> reportError)
{
    private const string InstanceKey = "LocalFileIntelligence.Desktop";
    private readonly object _gate = new();
    private TrayLifecycle? _primary;
    private bool _accepting;
    private bool _pendingOpen;
    private int _started;

    internal async Task<DesktopLaunchResult> StartAsync(
        Func<Action, TrayLifecycle> createPrimary, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("The Desktop instance has already started.");
        }

        if (activation.IsElevated)
        {
            return new(DesktopLaunchOutcome.ElevationUnsupported);
        }

        lock (_gate)
        {
            _accepting = true;
        }

        bool ownsKey = false;
        bool started = false;
        try
        {
            activation.Activated += OnActivation;
            ownsKey = activation.TryRegisterPrimary(InstanceKey);
            if (ownsKey)
            {
                TrayLifecycle primary = createPrimary(ReleasePrimary);
                primary.Start();
                lock (_gate)
                {
                    if (_accepting)
                    {
                        // Startup itself opens the window, satisfying any redirects received before readiness.
                        _primary = primary;
                        _pendingOpen = false;
                    }
                }

                started = true;
                return new(DesktopLaunchOutcome.Primary);
            }
        }
        finally
        {
            if (!started)
            {
                StopAccepting(ownsKey);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        DesktopOperationOutcome result = await DesktopOperation.WaitAsync(
            RedirectAsync(cancellationToken), clock, cancellationToken).ConfigureAwait(false);
        return new(result switch
        {
            DesktopOperationOutcome.Completed => DesktopLaunchOutcome.Redirected,
            DesktopOperationOutcome.TimedOut => DesktopLaunchOutcome.RedirectTimedOut,
            _ => DesktopLaunchOutcome.RedirectFailed,
        });
    }

    private async Task RedirectAsync(CancellationToken cancellationToken) =>
        await activation.RedirectOpenAsync(cancellationToken).ConfigureAwait(false);

    private void OnActivation()
    {
        lock (_gate)
        {
            if (!_accepting || _pendingOpen)
            {
                return;
            }

            _pendingOpen = true;
            if (_primary is null)
            {
                return;
            }
        }

        if (!DesktopOperation.TryPost(tryPost, DeliverOpen))
        {
            lock (_gate)
            {
                _pendingOpen = false;
                if (!_accepting)
                {
                    return;
                }
            }

            reportError("DESKTOP_ACTIVATION_DISPATCH_UNAVAILABLE");
        }
    }

    private void DeliverOpen()
    {
        TrayLifecycle? primary;
        lock (_gate)
        {
            primary = _primary;
            _pendingOpen = false;
        }

        primary?.Process(TrayInput.Open);
    }

    private void ReleasePrimary() => StopAccepting(ownsKey: true);

    private void StopAccepting(bool ownsKey)
    {
        lock (_gate)
        {
            if (!_accepting)
            {
                return;
            }

            _accepting = false;
            _primary = null;
            _pendingOpen = false;
        }

        try
        {
            activation.Activated -= OnActivation;
        }
        finally
        {
            if (ownsKey)
            {
                activation.UnregisterKey();
            }
        }
    }
}
