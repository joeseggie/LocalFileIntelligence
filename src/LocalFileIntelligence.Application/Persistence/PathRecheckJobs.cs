using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Application.Persistence;

public enum PathBatchOutcome
{
    NotAdmitted,
    Queued,
    RootQueued,
    RootAlreadyRunning,
    CapacityDeferred,
}

public static class PathRecheckLimits
{
    public const int BatchKeys = 32;
    public const int BatchCharacters = 32768;
    public const int SlotsPerRoot = 32;
    public const int MaximumActiveJobs = 1024;
    public const int TotalSlots = MaximumActiveJobs - IndexingConfiguration.MaximumSelectedFolders;
}

public sealed record PathRecheckLease(
    long Id, long RootId, long PolicyRevision, string PathKey, string Owner, int Attempt, DateTimeOffset LeaseUntil);

public sealed record PathRecheckContext(
    IndexRoot Root, RootExclusionSnapshot Exclusions, long Generation, FileEntry? Entry);

public enum PathObservationGate { Stale, Reconcile, Eligible, CurrentDigest }

public enum PathJobOutcome
{
    HashVerified,
    HashCurrent,
    HashRecent,
    HashDeferred,
    HashBusy,
    HashReadFailed,
    FileChanged,
    RootRecheckRequired,
    PathAccessDenied,
    PathUnsafe,
    PathInvalidMetadata,
    PathBusy,
    RootUnavailable,
    RootUnverified,
    NativeIoFailed,
    NativeProtocolError,
    JobStale,
    LeaseLost,
    JobDeadline,
    ReconciliationDeferred,
    StorageBusy,
    StorageUnavailable,
    Stopped,
    RootAccessDenied,
    PathTombstoned,
    PathAbsent,
}

public enum PathJobDisposition { Completed, RetryScheduled, Failed, Cancelled, NotSettled }

public readonly record struct PathJobSettlement(PathJobOutcome Outcome, PathJobDisposition Disposition);

public static class PathJobDiagnostics
{
    public static string Code(PathJobOutcome outcome) => outcome switch
    {
        PathJobOutcome.HashVerified => "hash_verified",
        PathJobOutcome.HashCurrent => "hash_current",
        PathJobOutcome.HashRecent => "hash_recent",
        PathJobOutcome.HashDeferred => "hash_deferred",
        PathJobOutcome.HashBusy => "hash_busy",
        PathJobOutcome.HashReadFailed => "hash_read_failed",
        PathJobOutcome.FileChanged => "file_changed",
        PathJobOutcome.RootRecheckRequired => "root_recheck_required",
        PathJobOutcome.PathAccessDenied => "path_access_denied",
        PathJobOutcome.PathUnsafe => "path_unsafe",
        PathJobOutcome.PathInvalidMetadata => "path_invalid_metadata",
        PathJobOutcome.PathBusy => "path_busy",
        PathJobOutcome.RootUnavailable => "root_unavailable",
        PathJobOutcome.RootUnverified => "root_unverified",
        PathJobOutcome.NativeIoFailed => "native_io_failed",
        PathJobOutcome.NativeProtocolError => "native_protocol_error",
        PathJobOutcome.JobStale => "job_stale",
        PathJobOutcome.LeaseLost => "lease_lost",
        PathJobOutcome.JobDeadline => "job_deadline",
        PathJobOutcome.ReconciliationDeferred => "reconciliation_deferred",
        PathJobOutcome.StorageBusy => "storage_busy",
        PathJobOutcome.StorageUnavailable => "storage_unavailable",
        PathJobOutcome.Stopped => "stopped",
        PathJobOutcome.RootAccessDenied => "root_access_denied",
        PathJobOutcome.PathTombstoned => "path_tombstoned",
        PathJobOutcome.PathAbsent => "path_absent",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
    };

    public static string Code(PathJobDisposition disposition) => disposition switch
    {
        PathJobDisposition.Completed => "completed",
        PathJobDisposition.RetryScheduled => "retry_scheduled",
        PathJobDisposition.Failed => "failed",
        PathJobDisposition.Cancelled => "cancelled",
        PathJobDisposition.NotSettled => "not_settled",
        _ => throw new ArgumentOutOfRangeException(nameof(disposition)),
    };
}

public sealed record PathRecheckResult(PathJobOutcome Outcome, VerifiedPathObservation? Observation = null,
    string? Sha256 = null, VerifiedPathAbsence? Absence = null);

public interface IPathRecheckScheduler
{
    Task<PathBatchOutcome> TryEnqueuePathsAsync(
        long rootId, long policyRevision, IReadOnlyList<string> keys, DateTimeOffset requestedAt, CancellationToken token);
}

public interface IPathRecheckJobRepository : IPathRecheckScheduler
{
    Task<PathRecheckLease?> ClaimPathAsync(
        string owner, TimeSpan duration, IReadOnlyCollection<long> deferredRoots, CancellationToken token);

    Task<PathRecheckContext?> ReadPathContextAsync(PathRecheckLease lease, CancellationToken token);

    Task<bool> IsPathCurrentAsync(PathRecheckLease lease, PathRecheckContext context, CancellationToken token);

    Task<PathObservationGate> CheckPathObservationAsync(
        PathRecheckLease lease, PathRecheckContext context, VerifiedPathObservation observation, CancellationToken token);

    Task<PathJobSettlement> SettlePathAsync(
        PathRecheckLease lease, PathRecheckContext? context, PathRecheckResult result, CancellationToken token);
}
