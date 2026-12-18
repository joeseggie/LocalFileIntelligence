using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.Desktop.Tray;

internal enum TrayMode { Hidden, Visible, Exiting, Closed }

internal enum TrayInput
{
    Open,
    CloseRequested,
    WindowHidden,
    WindowVisible,
    ShellRecreated,
    IconRegistered,
    IconUnavailable,
    ExitRequested,
    SessionEndPending,
    SessionEndCanceled,
    SessionEndConfirmed,
    ExitFinished,
}

[Flags]
internal enum TrayEffect
{
    None = 0,
    CancelClose = 1,
    Show = 2,
    Activate = 4,
    Hide = 8,
    RegisterIcon = 16,
    BeginExit = 32,
}

internal readonly record struct TrayState(TrayMode Mode, bool IconRegistered = false, bool SessionEnding = false)
{
    internal (TrayState State, TrayEffect Effects) Apply(TrayInput input)
    {
        if (Mode == TrayMode.Closed)
        {
            return (this, TrayEffect.None);
        }

        if (Mode == TrayMode.Exiting)
        {
            return input switch
            {
                TrayInput.CloseRequested => (this, TrayEffect.CancelClose),
                TrayInput.ExitFinished => (this with { Mode = TrayMode.Closed }, TrayEffect.None),
                _ => (this, TrayEffect.None),
            };
        }

        return input switch
        {
            TrayInput.Open => (this with { Mode = TrayMode.Visible },
                Mode == TrayMode.Hidden ? TrayEffect.Show | TrayEffect.Activate : TrayEffect.Activate),
            TrayInput.CloseRequested when SessionEnding => (this, TrayEffect.CancelClose),
            TrayInput.CloseRequested when IconRegistered =>
                (this with { Mode = TrayMode.Hidden }, TrayEffect.CancelClose | TrayEffect.Hide),
            TrayInput.CloseRequested => Exit(TrayEffect.CancelClose | TrayEffect.Hide),
            TrayInput.WindowHidden => (this with { Mode = TrayMode.Hidden }, TrayEffect.None),
            TrayInput.WindowVisible => (this with { Mode = TrayMode.Visible }, TrayEffect.None),
            TrayInput.ShellRecreated => (this, TrayEffect.RegisterIcon),
            TrayInput.IconRegistered => (this with { IconRegistered = true }, TrayEffect.None),
            TrayInput.IconUnavailable when Mode == TrayMode.Hidden =>
                (this with { IconRegistered = false, Mode = TrayMode.Visible }, TrayEffect.Show | TrayEffect.Activate),
            TrayInput.IconUnavailable => (this with { IconRegistered = false }, TrayEffect.None),
            TrayInput.ExitRequested => Exit(SessionEnding ? TrayEffect.None : TrayEffect.Hide),
            TrayInput.SessionEndPending => (this with { SessionEnding = true }, TrayEffect.None),
            TrayInput.SessionEndCanceled => (this with { SessionEnding = false }, TrayEffect.None),
            TrayInput.SessionEndConfirmed => Exit(TrayEffect.None),
            _ => (this, TrayEffect.None),
        };
    }

    private (TrayState, TrayEffect) Exit(TrayEffect effects) =>
        (this with { Mode = TrayMode.Exiting, IconRegistered = false }, effects | TrayEffect.BeginExit);
}

internal static class TrayStatusText
{
    internal static string For(DashboardState state, bool visible, bool checkingAfterResume) =>
        "Local File Intelligence: " + Status(state, visible, checkingAfterResume);

    private static string Status(DashboardState state, bool visible, bool checkingAfterResume)
    {
        DashboardReadState outcome = state.Outcome.State;
        string status = outcome switch
        {
            DashboardReadState.Connecting => "Connecting",
            DashboardReadState.Ready when state.IsStale => "Status is stale",
            DashboardReadState.Ready when state.PauseReason is not null => "Status refresh paused",
            DashboardReadState.Ready => state.Snapshot?.Health switch
            {
                DashboardHealth.Healthy => "Service healthy",
                DashboardHealth.Degraded => "Service degraded",
                DashboardHealth.Unknown => "Service health unknown",
                _ => "Status unavailable",
            },
            DashboardReadState.Starting => "Service starting",
            DashboardReadState.Stopping => "Service stopping",
            DashboardReadState.StatusBusy => "Service busy",
            DashboardReadState.CountsDeadline or DashboardReadState.TimedOut => "Status check timed out",
            DashboardReadState.ServiceBusyOrUnavailable or DashboardReadState.ServiceNotReachable => "Service unavailable",
            DashboardReadState.AccessDenied => "Status access denied",
            DashboardReadState.CapabilityUnavailable => "Status access not configured",
            DashboardReadState.IdentityUnverified => "Service identity unverified",
            DashboardReadState.Incompatible => "Service version incompatible",
            DashboardReadState.StatusUnreadable or DashboardReadState.InvalidMessage
                or DashboardReadState.ClientStateError or DashboardReadState.UnexpectedResponse => "Status unavailable",
            _ => "Status unavailable",
        };

        bool routine = !state.IsStale && state.PauseReason is null
            && (outcome is DashboardReadState.Connecting or DashboardReadState.Starting
                || (outcome == DashboardReadState.Ready && state.Snapshot is not null));
        if (!visible)
        {
            return routine && (outcome != DashboardReadState.Ready || state.Snapshot?.Health == DashboardHealth.Healthy)
                ? "Background indexing is managed by the service. Open to check status."
                : $"Last check: {status}. Open to retry.";
        }

        if (state.IsRefreshBusy && state.PauseReason is not null)
        {
            return $"Last check: {status}. Use dashboard Refresh to retry.";
        }

        if (checkingAfterResume || (state.IsRefreshing && routine))
        {
            return "Checking status...";
        }

        if (state.PauseReason is not null)
        {
            return $"{status}. Use dashboard Refresh to retry.";
        }

        string freshness = state.IsStale && outcome != DashboardReadState.Ready ? ". Last status is stale" : "";
        return state.IsRefreshing ? $"{status}{freshness}. Checking again..." : status + freshness;
    }
}
