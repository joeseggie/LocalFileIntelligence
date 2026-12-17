using System.Text.Json.Serialization;

namespace LocalFileIntelligence.Contracts.V1;

public sealed class GetOwnerActivityRequest
{
    public required OwnerActivityView View { get; init; }
    public required OwnerActivityFilter Filter { get; init; }
    public long BeforeId { get; init; }
    public int Limit { get; init; } = 25;
}

public sealed class GetOwnerActivityResult
{
    public required OwnerActivityView View { get; init; }
    public required OwnerActivityFilter Filter { get; init; }
    public required OwnerActivityPage? Page { get; init; }
    public required OwnerActivityIssue? Unavailable { get; init; }
}

public sealed class OwnerActivityPage
{
    public required DateTimeOffset EvaluatedAt { get; init; }
    public required long? NextBeforeId { get; init; }
    public required IReadOnlyList<OwnerScanActivity>? Scans { get; init; }
    public required IReadOnlyList<OwnerJobActivity>? Jobs { get; init; }
}

public sealed class OwnerScanActivity
{
    public required long Id { get; init; }
    public required long RootId { get; init; }
    public required OwnerScanKind Kind { get; init; }
    public required OwnerScanStatus Status { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset? CompletedAt { get; init; }
    public required long FilesDiscovered { get; init; }
    public required long FilesProcessed { get; init; }
    public required long FilesFailed { get; init; }
    public required Guid? CorrelationId { get; init; }
    public required bool VerifiedEnd { get; init; }
    public required bool ClockSkew { get; init; }
    public required OwnerActivityReason Reason { get; init; }
}

public sealed class OwnerJobActivity
{
    public required long Id { get; init; }
    public required long RootId { get; init; }
    public required OwnerJobKind Kind { get; init; }
    public required OwnerJobState State { get; init; }
    public required int Attempts { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset? CompletedAt { get; init; }
    public required DateTimeOffset? NextRetryAt { get; init; }
    public required OwnerActivityReason Reason { get; init; }
}

public enum OwnerActivityView
{
    [JsonStringEnumMemberName("scans")] Scans,
    [JsonStringEnumMemberName("jobs")] Jobs,
}

public enum OwnerActivityFilter
{
    [JsonStringEnumMemberName("all")] All,
    [JsonStringEnumMemberName("recorded_failures")] RecordedFailures,
}

public enum OwnerActivityIssue
{
    [JsonStringEnumMemberName("not_ready")] NotReady,
    [JsonStringEnumMemberName("stopping")] Stopping,
    [JsonStringEnumMemberName("busy")] Busy,
    [JsonStringEnumMemberName("deadline")] Deadline,
    [JsonStringEnumMemberName("unreadable")] Unreadable,
}

public enum OwnerScanKind
{
    [JsonStringEnumMemberName("initial")] Initial,
    [JsonStringEnumMemberName("manual")] Manual,
    [JsonStringEnumMemberName("reconciliation")] Reconciliation,
}

public enum OwnerScanStatus
{
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("incomplete")] Incomplete,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
}

public enum OwnerJobKind
{
    [JsonStringEnumMemberName("scan")] Scan,
    [JsonStringEnumMemberName("hash")] Hash,
    [JsonStringEnumMemberName("extract")] Extract,
    [JsonStringEnumMemberName("reconcile")] Reconcile,
    [JsonStringEnumMemberName("purge")] Purge,
}

public enum OwnerJobState
{
    [JsonStringEnumMemberName("queued")] Queued,
    [JsonStringEnumMemberName("retry_waiting")] RetryWaiting,
    [JsonStringEnumMemberName("retry_due")] RetryDue,
    [JsonStringEnumMemberName("reserved")] Reserved,
    [JsonStringEnumMemberName("running_lease")] RunningLease,
    [JsonStringEnumMemberName("expired_lease")] ExpiredLease,
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("limited_coverage")] LimitedCoverage,
    [JsonStringEnumMemberName("superseded")] Superseded,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("resolved")] Resolved,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
}

public enum OwnerActivityReason
{
    [JsonStringEnumMemberName("none")] None,
    [JsonStringEnumMemberName("unknown")] Unknown,
    [JsonStringEnumMemberName("permission")] Permission,
    [JsonStringEnumMemberName("root_unavailable")] RootUnavailable,
    [JsonStringEnumMemberName("volume_unavailable")] VolumeUnavailable,
    [JsonStringEnumMemberName("changed_or_unverified")] ChangedOrUnverified,
    [JsonStringEnumMemberName("item_in_use")] ItemInUse,
    [JsonStringEnumMemberName("service_or_storage")] ServiceOrStorage,
    [JsonStringEnumMemberName("expected_coverage")] ExpectedCoverage,
    [JsonStringEnumMemberName("indexing_failure")] IndexingFailure,
    [JsonStringEnumMemberName("extraction")] Extraction,
}
