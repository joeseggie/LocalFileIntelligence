using System.Text.Json.Serialization;

namespace LocalFileIntelligence.Contracts.V1;

public sealed class ListManagedRootsRequest
{
    public long AfterRootId { get; init; }
    public int Limit { get; init; } = 8;
}

public sealed class ListManagedRootsResult
{
    public required IReadOnlyList<ManagedRoot> Roots { get; init; }
    public required long? NextAfterRootId { get; init; }
}

public sealed class ManagedRoot
{
    public required long RootId { get; init; }
    public required string CanonicalPath { get; init; }
    public required string DisplayName { get; init; }
    public required bool Enabled { get; init; }
    public required RootStatus Status { get; init; }
    public required long PolicyRevision { get; init; }
    public required long IndexRevision { get; init; }
    public required DateTimeOffset? LastScanAt { get; init; }
}

public sealed class EnrollRootRequest
{
    public required string SelectedPath { get; init; }
}

public sealed class SetRootEnabledRequest
{
    public required long RootId { get; init; }
    public required bool Enabled { get; init; }
}

public sealed class SetRootPausedRequest
{
    public required long RootId { get; init; }
    public required bool Paused { get; init; }
}

public sealed class RootIdRequest
{
    public required long RootId { get; init; }
}

public sealed class RemoveRootResult
{
    public required long RootId { get; init; }
}

public sealed class ReindexRootResult
{
    public required long RootId { get; init; }
    public required ReindexDisposition Disposition { get; init; }
}

public enum ReindexDisposition
{
    [JsonStringEnumMemberName("queued")] Queued,
    [JsonStringEnumMemberName("coalesced")] Coalesced,
}

public sealed class GetDashboardStatusRequest;

public sealed class GetDashboardStatusResult
{
    public required DashboardServicePhase Phase { get; init; }
    public required DashboardSnapshot? Snapshot { get; init; }
    public required DashboardSnapshotIssue? SnapshotUnavailable { get; init; }
}

public sealed class DashboardSnapshot
{
    public required DateTimeOffset EvaluatedAt { get; init; }
    public required DashboardHealth Health { get; init; }
    public required DashboardTotals Totals { get; init; }
    public required IReadOnlyList<DashboardRootSummary> Roots { get; init; }
}

public sealed class DashboardTotals
{
    public required long RegisteredRoots { get; init; }
    public required long EnabledRoots { get; init; }
    public required long CountedRoots { get; init; }
    public required DashboardInventory Inventory { get; init; }
    public required DashboardJobCounts Jobs { get; init; }
}

public sealed class DashboardRootSummary
{
    public required long RootId { get; init; }
    public required bool Enabled { get; init; }
    public required RootStatus Status { get; init; }
    public required DashboardHealth Health { get; init; }
    public required DashboardInventory? Inventory { get; init; }
    public required DashboardInventoryOmission? InventoryOmission { get; init; }
    public required DashboardJobCounts Jobs { get; init; }
    public required DashboardScanSummary? LatestScan { get; init; }
}

public sealed class DashboardInventory
{
    public required long Files { get; init; }
    public required long Directories { get; init; }
}

public sealed class DashboardJobCounts
{
    public required long Queued { get; init; }
    public required long Running { get; init; }
    public required long ExpiredRunning { get; init; }
}

public sealed class DashboardScanSummary
{
    public required long Generation { get; init; }
    public required DashboardScanStatus Status { get; init; }
    public required DashboardScanCoverage Coverage { get; init; }
    public required DashboardRunningState? RunningState { get; init; }
    public required long FilesDiscovered { get; init; }
    public required long FilesProcessed { get; init; }
    public required long FilesFailed { get; init; }
}

public enum DashboardServicePhase
{
    [JsonStringEnumMemberName("starting")] Starting,
    [JsonStringEnumMemberName("migrating")] Migrating,
    [JsonStringEnumMemberName("recovering")] Recovering,
    [JsonStringEnumMemberName("indexing")] Indexing,
    [JsonStringEnumMemberName("idle")] Idle,
    [JsonStringEnumMemberName("stopping")] Stopping,
}

public enum DashboardSnapshotIssue
{
    [JsonStringEnumMemberName("not_ready")] NotReady,
    [JsonStringEnumMemberName("stopping")] Stopping,
    [JsonStringEnumMemberName("busy")] Busy,
    [JsonStringEnumMemberName("deadline")] Deadline,
    [JsonStringEnumMemberName("unreadable")] Unreadable,
}

public enum DashboardHealth
{
    [JsonStringEnumMemberName("healthy")] Healthy,
    [JsonStringEnumMemberName("unknown")] Unknown,
    [JsonStringEnumMemberName("degraded")] Degraded,
}

public enum DashboardInventoryOmission
{
    [JsonStringEnumMemberName("disabled")] Disabled,
    [JsonStringEnumMemberName("offline")] Offline,
    [JsonStringEnumMemberName("access_denied")] AccessDenied,
    [JsonStringEnumMemberName("error")] Error,
    [JsonStringEnumMemberName("cache_fenced")] CacheFenced,
}

public enum DashboardScanStatus
{
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("incomplete")] Incomplete,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("running")] Running,
}

public enum DashboardScanCoverage
{
    [JsonStringEnumMemberName("unknown")] Unknown,
    [JsonStringEnumMemberName("in_progress")] InProgress,
    [JsonStringEnumMemberName("incomplete")] Incomplete,
    [JsonStringEnumMemberName("verified")] Verified,
}

public enum DashboardRunningState
{
    [JsonStringEnumMemberName("observed")] Observed,
    [JsonStringEnumMemberName("active")] Active,
    [JsonStringEnumMemberName("clock_skew")] ClockSkew,
    [JsonStringEnumMemberName("stranded")] Stranded,
}
