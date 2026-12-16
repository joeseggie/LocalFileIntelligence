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
    internal DateTimeOffset? LastAttemptAt { get; init; }
    internal DashboardPauseReason? PauseReason { get; init; }
}
