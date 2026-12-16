using LocalFileIntelligence.Desktop.Dashboard;

namespace LocalFileIntelligence.Desktop.Tray;

internal interface ITrayWindow
{
    void ShowAndRestore();
    void Activate();
    void Hide();
    void Close();
}

internal interface ITrayEntry
{
    // Re-register the same entry if Explorer lost it; do not create a duplicate.
    bool TryRegister(string status);
    bool TryUpdate(string status);
    void Remove();
}

internal readonly record struct DesktopExitResult(DesktopOperationOutcome Outcome)
{
    internal string? ErrorCode => Outcome switch
    {
        DesktopOperationOutcome.Failed => "DESKTOP_SHUTDOWN_FAILED",
        DesktopOperationOutcome.TimedOut => "DESKTOP_SHUTDOWN_TIMEOUT",
        _ => null,
    };
}

// Inputs and effects run on the same serialized dispatcher as dashboard notifications.
internal sealed class TrayLifecycle(
    DashboardRefreshController dashboard, ITrayWindow window, ITrayEntry tray, Func<Action, bool> tryPost,
    TimeProvider clock, Action releaseInstance, Action<string> reportError)
{
    private readonly TaskCompletionSource<DesktopExitResult> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TrayState _state = new(TrayMode.Hidden);
    private DashboardState? _resumeBaseline;
    private string? _trayText;
    private bool _started;

    internal Task<DesktopExitResult> Completion => _exit.Task;

    internal void Start()
    {
        if (_started || _state.Mode is TrayMode.Exiting or TrayMode.Closed)
        {
            return;
        }

        _started = true;
        dashboard.StateChanged += OnDashboardStateChanged;
        Process(TrayInput.ShellRecreated);
        if (_state.Mode == TrayMode.Hidden)
        {
            Process(TrayInput.Open);
        }
    }

    // True means that the native Close request must be canceled.
    internal bool Process(TrayInput input)
    {
        TrayMode previous = _state.Mode;
        (_state, TrayEffect effects) = _state.Apply(input);
        if (effects.HasFlag(TrayEffect.BeginExit))
        {
            BeginExit(effects.HasFlag(TrayEffect.Hide));
        }
        else
        {
            if (previous != _state.Mode && _state.Mode == TrayMode.Hidden)
            {
                _resumeBaseline = null;
                dashboard.SetVisible(false);
            }

            if (effects.HasFlag(TrayEffect.Show))
            {
                window.ShowAndRestore();
            }

            if (effects.HasFlag(TrayEffect.Activate))
            {
                window.Activate();
            }

            if (effects.HasFlag(TrayEffect.Hide))
            {
                window.Hide();
            }

            if (previous != _state.Mode && _state.Mode == TrayMode.Visible)
            {
                DashboardState baseline = dashboard.State;
                _resumeBaseline = baseline;
                dashboard.SetVisible(true);
                if (baseline.PauseReason == DashboardPauseReason.TerminalFailure)
                {
                    dashboard.Refresh();
                }
            }

            if (effects.HasFlag(TrayEffect.RegisterIcon))
            {
                RegisterIcon();
            }
            else if (previous != _state.Mode)
            {
                UpdateStatus(dashboard.State);
            }
        }

        return effects.HasFlag(TrayEffect.CancelClose);
    }

    internal Task<DesktopExitResult> ExitAsync()
    {
        Process(TrayInput.ExitRequested);
        return Completion;
    }

    private void OnDashboardStateChanged(DashboardState state)
    {
        if (_state.Mode != TrayMode.Visible)
        {
            return;
        }

        // A hide notification can still be queued on resume. It is not a completed new read.
        if (!state.IsRefreshing && !ReferenceEquals(_resumeBaseline, state))
        {
            _resumeBaseline = null;
        }

        UpdateStatus(state);
    }

    private string ProjectStatus(DashboardState state) =>
        TrayStatusText.For(state, _state.Mode == TrayMode.Visible, _resumeBaseline is not null);

    private void RegisterIcon()
    {
        string status = ProjectStatus(dashboard.State);
        if (tray.TryRegister(status))
        {
            _trayText = status;
            Process(TrayInput.IconRegistered);
        }
        else
        {
            IconUnavailable();
        }
    }

    private void UpdateStatus(DashboardState state)
    {
        if (!_state.IconRegistered)
        {
            return;
        }

        string status = ProjectStatus(state);
        if (status != _trayText)
        {
            if (tray.TryUpdate(status))
            {
                _trayText = status;
            }
            else
            {
                IconUnavailable();
            }
        }
    }

    private void IconUnavailable()
    {
        tray.Remove();
        _trayText = null;
        Process(TrayInput.IconUnavailable);
        reportError("DESKTOP_TRAY_UNAVAILABLE");
    }

    private void BeginExit(bool hide)
    {
        dashboard.StateChanged -= OnDashboardStateChanged;
        tray.Remove();
        if (hide)
        {
            window.Hide();
        }

        Task drain = dashboard.DisposeAsync().AsTask();
        releaseInstance();
        _ = FinishExitAsync(drain);
    }

    private async Task FinishExitAsync(Task drain)
    {
        DesktopOperationOutcome outcome = await DesktopOperation.WaitAsync(drain, clock).ConfigureAwait(false);
        if (!DesktopOperation.TryPost(tryPost, () => CloseWindow(outcome)))
        {
            _exit.TrySetResult(new(DesktopOperationOutcome.Failed));
        }
    }

    private void CloseWindow(DesktopOperationOutcome outcome)
    {
        Process(TrayInput.ExitFinished);
        try
        {
            window.Close();
        }
        catch (InvalidOperationException)
        {
            outcome = DesktopOperationOutcome.Failed;
        }

        _exit.TrySetResult(new(outcome));
    }
}
