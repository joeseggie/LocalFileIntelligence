using System.Collections.Immutable;
using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Health;

public interface IServiceHealthQueries
{
    ServiceLifecycle GetLifecycle();

    Task<IndexStatusResult> GetIndexStatusAsync(CancellationToken cancellationToken = default);

    Task<DashboardStatusResult> GetDashboardStatusAsync(CancellationToken cancellationToken = default);
}

public enum ServicePhase
{
    Starting,
    Migrating,
    Recovering,
    Indexing,
    Idle,
    Stopping,
    Stopped,
}

/// <remarks>
/// <c>FatalCode</c> preserves the first fatal cause unless stop times out.
/// The CLI can report a later cleanup failure instead.
/// </remarks>
public sealed record ServiceLifecycle(ServicePhase Phase, string? FatalCode = null, ServicePhase? FailurePhase = null)
{
    public bool IsReady => FatalCode is null && Phase is ServicePhase.Indexing or ServicePhase.Idle;
}

public abstract record IndexStatusResult(ServiceLifecycle Lifecycle)
{
    public sealed record Success(
        ServiceLifecycle Lifecycle, DateTimeOffset EvaluatedAt, IndexHealth Health,
        ImmutableArray<RootIndexHealth> Roots, IndexStatusTotals Totals) : IndexStatusResult(Lifecycle);

    public sealed record Failure(
        ServiceLifecycle Lifecycle, string Code, Guid CorrelationId) : IndexStatusResult(Lifecycle);
}

public static class IndexStatusErrors
{
    public const string Unavailable = "INDEX_STATUS_UNAVAILABLE";
    public const string Busy = "INDEX_STATUS_BUSY";
    public const string Deadline = "INDEX_STATUS_DEADLINE";
    public const string ReadFailed = "INDEX_STATUS_READ_FAILED";
}

public enum IndexHealth
{
    Healthy,
    Unknown,
    Degraded,
}

public enum RootStartupState
{
    NotObserved,
    Skipped,
    StorageOverlap,
    ClockSkewDeferred,
    ScanStarted,
    ScanFinished,
    FinishUncommitted,
}

public enum RunningScanState
{
    Observed,
    Active,
    ClockSkew,
    Stranded,
}

public enum ScanCoverage
{
    Unknown,
    InProgress,
    Incomplete,
    Verified,
}

public sealed record RootIndexHealth(
    RootIndexStatus Index, RootStartupState StartupState, IndexHealth Health,
    ScanCoverage MetadataCoverage, RunningScanState? RunningScan,
    bool? HashCoverageComplete, ScanTerminalReason? UncommittedReason,
    RootProbeFailure? TerminalProbeFailure = null, RootReconciliationIssue? UncommittedIssue = null);

public sealed record RootIndexStatus(
    long RootId, bool Enabled, IndexRootStatus Status, long IndexRevision,
    RootInventory Inventory, ScanRunSnapshot? LatestScan, IndexJobCounts Jobs, long PolicyRevision);

public enum InventoryOmission
{
    Disabled,
    Offline,
    AccessDenied,
    Error,
    CacheFenced,
}

public abstract record RootInventory
{
    private RootInventory() { }

    public sealed record Counted(IndexEntryCounts Files, IndexEntryCounts Directories) : RootInventory;
    public sealed record NotCounted(InventoryOmission Reason) : RootInventory;
}

public readonly record struct IndexEntryCounts(long Pending, long Indexed, long Failed, long Inaccessible)
{
    public long Total => checked(Pending + Indexed + Failed + Inaccessible);

    public IndexEntryCounts Add(IndexEntryCounts other) => checked(new(
        Pending + other.Pending, Indexed + other.Indexed, Failed + other.Failed, Inaccessible + other.Inaccessible));
}

public readonly record struct IndexJobCounts(
    long Queued, long Running, long Completed, long Failed, long Cancelled, long ExpiredRunning, long FailedLeaseExpired)
{
    public long FailedOther => checked(Failed - FailedLeaseExpired);

    public IndexJobCounts Add(IndexJobCounts other) => checked(new(
        Queued + other.Queued, Running + other.Running, Completed + other.Completed, Failed + other.Failed,
        Cancelled + other.Cancelled, ExpiredRunning + other.ExpiredRunning, FailedLeaseExpired + other.FailedLeaseExpired));
}

public sealed record IndexStatusTotals(
    int RegisteredRoots, int EnabledRoots, int DisabledRoots, int PausedRoots, int CountedRoots, int NotCountedRoots,
    RootInventory.Counted CountedInventory, IndexJobCounts Jobs);

public abstract record DashboardStatusResult(ServiceLifecycle Lifecycle)
{
    public sealed record Available(
        ServiceLifecycle Lifecycle, DateTimeOffset EvaluatedAt, IndexHealth Health,
        ImmutableArray<DashboardRootHealth> Roots, DashboardStatusTotals Totals) : DashboardStatusResult(Lifecycle);

    public sealed record Unavailable(
        ServiceLifecycle Lifecycle, DashboardStatusIssue Issue, Guid CorrelationId) : DashboardStatusResult(Lifecycle);
}

public enum DashboardStatusIssue
{
    NotReady,
    Stopping,
    Busy,
    Deadline,
    Unreadable,
    ServiceUnavailable,
}

public sealed record DashboardRootHealth(
    long RootId, bool Enabled, IndexRootStatus Status, IndexHealth Health, RootInventory Inventory,
    DashboardActiveJobs Jobs, DashboardScanProgress? LatestScan);

public sealed record DashboardScanProgress(
    long Generation, ScanStatus Status, ScanCoverage Coverage, RunningScanState? RunningState, ScanProgress Progress);

public readonly record struct DashboardActiveJobs(long Queued, long Running, long ExpiredRunning)
{
    public static DashboardActiveJobs From(IndexJobCounts counts) => new(counts.Queued, counts.Running, counts.ExpiredRunning);
}

public sealed record DashboardStatusTotals(
    int RegisteredRoots, int EnabledRoots, int CountedRoots, RootInventory.Counted CountedInventory, DashboardActiveJobs Jobs);
