using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.Desktop.Activity;

internal sealed record ActivityState
{
    internal OwnerActivityView View { get; init; }
    internal OwnerActivityFilter Filter { get; init; }
    internal long RequestedBeforeId { get; init; }
    internal OwnerActivityReadOutcome? Outcome { get; init; }
    internal OwnerActivityPage? Page { get; init; }
    internal bool IsLoading { get; init; }
    internal bool IsStale { get; init; }
    internal bool HasOlder => !IsLoading && Page?.NextBeforeId is not null;
    internal string? StaleNotice => IsStale ? "Showing the last page read. Refresh for current records." : null;

    internal string StatusText => (IsLoading, Outcome?.State) switch
    {
        (true, _) => "Loading activity...",
        (_, OwnerActivityReadState.Ready) when Page is { } page && (page.Scans?.Count ?? page.Jobs?.Count) == 0 =>
            page.NextBeforeId is not null ? "No matches on this page. Older records are available." : "No matching activity.",
        (_, OwnerActivityReadState.Ready or null) => "",
        (_, OwnerActivityReadState.NotReady) => "The index is starting. Refresh when it is ready.",
        (_, OwnerActivityReadState.Stopping) => "The service is stopping. Retry the connection later.",
        (_, OwnerActivityReadState.Busy) => "Activity is busy. Retry this page.",
        (_, OwnerActivityReadState.Deadline or OwnerActivityReadState.TimedOut) => "The read timed out. Retry this page.",
        (_, OwnerActivityReadState.ServiceUnavailable or OwnerActivityReadState.Disconnected) =>
            "The local indexing service is unavailable. Retry the connection.",
        (_, OwnerActivityReadState.StartupSchemaFailure) =>
            "Last reported startup failure: index schema or migration. Check the service installation and index version.",
        (_, OwnerActivityReadState.StartupPermissionFailure) =>
            "Last reported startup failure: service data access or ownership. Check the enrolled account and data directory.",
        (_, OwnerActivityReadState.AccessDenied) => "The service denied access to owner activity.",
        (_, OwnerActivityReadState.CapabilityUnavailable) => "An owner control credential is unavailable.",
        (_, OwnerActivityReadState.IdentityUnverified) => "The local service identity could not be verified.",
        (_, OwnerActivityReadState.Incompatible) => "This service version does not support owner activity.",
        (_, OwnerActivityReadState.Unreadable) => "The service could not read activity.",
        (_, OwnerActivityReadState.InvalidMessage) => "The service sent an invalid activity response.",
        _ => "The local client could not load activity.",
    };
}

internal static class ActivityCopy
{
    internal const string HistoryNotice = "Recorded history. See the dashboard for current index health and scan state.";
    internal static string RootLabel(long rootId) => FormattableString.Invariant($"Root {rootId}");

    internal static string Describe(OwnerScanActivity scan) => scan.Status switch
    {
        OwnerScanStatus.Running => scan.ClockSkew ? "Recorded as running (clock skew)" : "Recorded as running",
        OwnerScanStatus.Completed => scan.VerifiedEnd ? "Completed (verified coverage)" : "Completed (coverage not verified)",
        OwnerScanStatus.Incomplete => "Incomplete scan",
        OwnerScanStatus.Failed => "Scan failed",
        OwnerScanStatus.Cancelled => "Scan cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(scan)),
    };

    internal static string Describe(OwnerJobActivity job) => job.State switch
    {
        OwnerJobState.Queued => "Queued",
        OwnerJobState.RetryWaiting => "Retry waiting",
        OwnerJobState.RetryDue => "Retry due (not confirmed running)",
        OwnerJobState.Reserved => "Pacing reservation (no pending work)",
        OwnerJobState.RunningLease => "Unexpired job lease",
        OwnerJobState.ExpiredLease => "Expired job lease",
        OwnerJobState.Completed when job.Kind == OwnerJobKind.Reconcile => "Reconciliation job closed. See Scans for scan outcomes.",
        OwnerJobState.Completed => "Completion recorded",
        OwnerJobState.LimitedCoverage => "Completed with limited coverage",
        OwnerJobState.Superseded => "Superseded work",
        OwnerJobState.Failed when job.Kind == OwnerJobKind.Extract => "Extraction job failed",
        OwnerJobState.Failed => "Job failed",
        OwnerJobState.Resolved => "Resolved by a later verified scan",
        OwnerJobState.Cancelled => "Job cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(job)),
    };

    internal static string Guidance(OwnerActivityReason reason) => reason switch
    {
        OwnerActivityReason.None => "",
        OwnerActivityReason.Permission => "Permission denied. Check access for the enrolled account.",
        OwnerActivityReason.RootUnavailable => "The selected root is offline or missing. Check that the original folder is available.",
        OwnerActivityReason.VolumeUnavailable => "The selected volume is offline. Reconnect the original volume.",
        OwnerActivityReason.ChangedOrUnverified => "A folder or item changed or could not be verified. Check the original folder and current dashboard.",
        OwnerActivityReason.ItemInUse => "An item was in use. A later scan can try again.",
        OwnerActivityReason.ServiceOrStorage => "The worker or index storage interrupted this work. Check the dashboard and refresh activity.",
        OwnerActivityReason.ExpectedCoverage => "Some items were skipped or no longer in scope.",
        OwnerActivityReason.IndexingFailure => "Indexing could not finish this work. See the dashboard for current health.",
        OwnerActivityReason.Extraction => "The extraction job did not finish. Check the current index state.",
        OwnerActivityReason.Unknown => "No safe failure detail is available.",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };
}
