using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Health;

public interface IWorkerActivityQueries
{
    Task<ActivityPage> ReadAsync(ActivityQuery query, DateTimeOffset evaluatedAt, CancellationToken cancellationToken);
}

public readonly record struct ActivityQuery(ActivityView View, ActivityFilter Filter, long BeforeId, int Limit)
{
    public const int MaximumLimit = 50;

    public bool IsValid => Enum.IsDefined(View) && Enum.IsDefined(Filter)
        && BeforeId >= 0 && Limit is >= 1 and <= MaximumLimit;
}

public enum ActivityView { Scans, Jobs }
public enum ActivityFilter { All, RecordedFailures }

public sealed record ActivityPage(DateTimeOffset EvaluatedAt, IReadOnlyList<ActivityEntry> Entries, long? NextBeforeId);
public abstract record ActivityEntry(long Id, long RootId, ActivityReason Reason);

public sealed record ScanActivity(
    long Id, long RootId, ScanType Type, ScanStatus Status, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt,
    ScanProgress Progress, Guid? CorrelationId, bool VerifiedEnd, bool ClockSkew, ActivityReason Reason)
    : ActivityEntry(Id, RootId, Reason);

public sealed record JobActivity(
    long Id, long RootId, IndexJobType Type, ActivityJobState State, int Attempts, DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt, DateTimeOffset? NextRetryAt, ActivityReason Reason)
    : ActivityEntry(Id, RootId, Reason);

public enum ActivityJobState
{
    Queued, RetryWaiting, RetryDue, Reserved, RunningLease, ExpiredLease,
    Completed, LimitedCoverage, Superseded, Failed, Resolved, Cancelled,
}

public enum ActivityReason
{
    None, Unknown, Permission, RootUnavailable, VolumeUnavailable, ChangedOrUnverified, ItemInUse,
    ServiceOrStorage, ExpectedCoverage, IndexingFailure, Extraction,
}
