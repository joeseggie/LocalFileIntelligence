using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.Desktop.Dashboard;

internal enum DashboardPauseReason
{
    RetryExhausted,
    TerminalFailure,
}

internal sealed record DashboardState
{
    internal DashboardReadOutcome Outcome { get; init; } = new(DashboardReadState.Connecting);
    internal DashboardSnapshot? Snapshot { get; init; }
    internal bool IsStale { get; init; }
    internal bool IsRefreshing { get; init; }
    internal bool IsRefreshBusy { get; init; }
    internal string? RefreshNotice => IsRefreshBusy ? "Another owner read is in progress. Select Refresh to try again." : null;
    internal DateTimeOffset? LastAttemptAt { get; init; }
    internal DashboardPauseReason? PauseReason { get; init; }
}
