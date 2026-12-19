using LocalFileIntelligence.Application.Enumeration;

namespace LocalFileIntelligence.Application.Persistence;

public sealed record RootMarker(long Id, long RootId, long PolicyRevision, int Attempts, DateTimeOffset DueAt);

public readonly record struct RootMarkerPacing(DateTimeOffset? Until, DateTimeOffset? UnavailableUntil)
{
    public DateTimeOffset DueAt(RootMarker marker, bool expedite)
    {
        DateTimeOffset due = marker.DueAt;
        if (Until is { } floor && floor > due)
        {
            due = floor;
        }

        return !(expedite && marker.Attempts == 0) && UnavailableUntil is { } unavailable && unavailable > due
            ? unavailable : due;
    }
}

public sealed record RootReconciliationState(
    long RootId, long PolicyRevision, long? Generation, DateTimeOffset? FinishedAt,
    bool Blocked, RootMarker? Marker, RootMarkerPacing Pacing, long? ScanPolicyRevision);

public enum RootMarkerDisposition { Completed, CoverageOnly, RetryScheduled, Failed, Superseded, Stopped }

public enum RootProbeFailure { Unavailable, AccessDenied, Unverified }

public enum RootReconciliationIssue { ClockRegression, FinishDeadline, WriteFailed, StorageUnavailable, StorageBusy, SettlementRejected }

public readonly record struct RootMarkerOutcome(
    RootMarkerDisposition Disposition, ScanTerminalReason? ScanReason = null,
    RootProbeFailure? ProbeFailure = null, RootReconciliationIssue? Issue = null, RootBindingLoss? BindingLoss = null)
{
    public string ReasonCode => (ScanReason, ProbeFailure, Issue) switch
    {
        ({ } reason, _, _) => ScanDiagnostics.Describe(reason).Code,
        (_, RootProbeFailure.Unavailable, _) => "probe_unavailable",
        (_, RootProbeFailure.AccessDenied, _) => "probe_access_denied",
        (_, RootProbeFailure.Unverified, _) => "probe_unverified",
        (_, _, RootReconciliationIssue.ClockRegression) => "clock_regression",
        (_, _, RootReconciliationIssue.FinishDeadline) => "finish_deadline",
        (_, _, RootReconciliationIssue.WriteFailed) => "write_failed",
        (_, _, RootReconciliationIssue.StorageUnavailable) => "storage_unavailable",
        (_, _, RootReconciliationIssue.StorageBusy) => "storage_busy",
        (_, _, RootReconciliationIssue.SettlementRejected) => "settlement_rejected",
        (null, null, null) when Disposition == RootMarkerDisposition.Completed => "completed",
        _ => throw new InvalidOperationException("The reconciliation outcome has no reason code."),
    };
}

public interface IRootReconciliationJobs
{
    Task<IReadOnlyList<RootReconciliationState>> ReadRootWorkAsync(
        IReadOnlyCollection<long> eligibleRoots, CancellationToken cancellationToken);

    Task<bool> TryEnqueuePeriodicAsync(
        RootReconciliationState state, DateTimeOffset dueAt, CancellationToken cancellationToken);

    Task<ScanRun?> TryStartRootScanAsync(RootMarker marker, bool expedite, CancellationToken cancellationToken);

    Task<bool> RecordRootOutcomeAsync(
        RootMarker marker, ScanRun? run, bool expedite, RootMarkerOutcome outcome, CancellationToken cancellationToken);

    Task ResetRootPacingAsync(ScanRun verifiedRun, CancellationToken cancellationToken);
}
