using System.Runtime.InteropServices;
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
        bool ready = false;
        try
        {
            dashboard.StateChanged += OnDashboardStateChanged;
            Process(TrayInput.ShellRecreated);
            if (_state.Mode == TrayMode.Hidden)
            {
                Process(TrayInput.Open);
            }

            ready = true;
        }
        finally
        {
            if (!ready)
            {
                _ = ExitAsync();
            }
        }
    }

    // True means that the native Close request must be canceled.
    internal bool Process(TrayInput input)
    {
        if (input == TrayInput.CloseRequested && Completion.IsCompleted)
        {
            return false;
        }

        TrayMode previous = _state.Mode;
        (_state, TrayEffect effects) = _state.Apply(input);
        if (effects.HasFlag(TrayEffect.BeginExit))
        {
            dashboard.StateChanged -= OnDashboardStateChanged;
            _ = FinishExitAsync(effects.HasFlag(TrayEffect.Hide));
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
        if (!state.IsRefreshing && !state.IsRefreshBusy && !ReferenceEquals(_resumeBaseline, state))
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
        bool registered;
        try
        {
            registered = tray.TryRegister(status);
        }
        catch (Exception failure) when (failure is InvalidOperationException or ExternalException or UnauthorizedAccessException)
        {
            registered = false;
        }

        if (registered)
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
            bool updated;
            try
            {
                updated = tray.TryUpdate(status);
            }
            catch (Exception failure) when (failure is InvalidOperationException or ExternalException or UnauthorizedAccessException)
            {
                updated = false;
            }

            if (updated)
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
        try
        {
            tray.Remove();
        }
        catch (Exception failure) when (failure is InvalidOperationException or ExternalException or UnauthorizedAccessException)
        {
            // The unavailable icon must not prevent restoring the window.
        }

        _trayText = null;
        Process(TrayInput.IconUnavailable);
        reportError("DESKTOP_TRAY_UNAVAILABLE");
    }

    private async Task<DesktopOperationOutcome> TearDownAsync(bool hide)
    {
        // A failed shell or window operation must not skip the read drain or key release.
        DesktopOperationOutcome outcome;
        try
        {
            try
            {
                tray.Remove();
            }
            finally
            {
                if (hide)
                {
                    window.Hide();
                }
            }
        }
        finally
        {
            Task drain = Task.CompletedTask;
            try
            {
                drain = dashboard.DisposeAsync().AsTask();
            }
            finally
            {
                try
                {
                    releaseInstance();
                }
                finally
                {
                    outcome = await DesktopOperation.WaitAsync(drain, clock).ConfigureAwait(false);
                }
            }
        }

        return outcome;
    }

    private async Task FinishExitAsync(bool hide)
    {
        Task<DesktopOperationOutcome> teardown = TearDownAsync(hide);
        // Await the non-generic task so adapter faults become a redacted Exit result.
        await ((Task)teardown).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        DesktopOperationOutcome outcome = teardown.IsCompletedSuccessfully
            ? teardown.Result : DesktopOperationOutcome.Failed;
        bool posted = false;
        try
        {
            posted = DesktopOperation.TryPost(tryPost, () => CloseWindow(outcome));
        }
        finally
        {
            if (!posted)
            {
                _exit.TrySetResult(new(DesktopOperationOutcome.Failed));
            }
        }
    }

    private void CloseWindow(DesktopOperationOutcome outcome)
    {
        Process(TrayInput.ExitFinished);
        bool closed = false;
        try
        {
            window.Close();
            closed = true;
        }
        catch (Exception failure) when (failure is InvalidOperationException or ExternalException or UnauthorizedAccessException)
        {
            // Report the adapter failure through Completion, without native error text.
        }
        finally
        {
            _exit.TrySetResult(new(closed ? outcome : DesktopOperationOutcome.Failed));
        }
    }
}
