using LocalFileIntelligence.Application.Enumeration;

namespace LocalFileIntelligence.Application.Persistence;

public enum ScanType
{
    Initial,
    Manual,
    Reconciliation,
}

public enum ScanStatus
{
    Completed,
    Incomplete,
    Cancelled,
    Failed,
    Running,
}

public sealed record ScanRun(long Id, long RootId, long Generation, long ExpectedPolicyRevision, Guid CorrelationId);

public sealed record ScanProgress(long FilesDiscovered, long FilesProcessed, long FilesFailed);

public sealed record ScanRunSnapshot(
    long Id,
    long RootId,
    long Generation,
    ScanType Type,
    ScanStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    ScanProgress Progress,
    long? ExpectedPolicyRevision,
    Guid? CorrelationId,
    bool VerifiedEnd,
    ScanTerminalReason? Reason,
    IReadOnlyDictionary<RootEnumerationGap, long>? GapCounts)
{
    public string? ReasonCode => Reason switch
    {
        null => null,
        ScanTerminalReason.Legacy => ScanDiagnostics.LegacyCode,
        { } reason => ScanDiagnostics.Describe(reason).Code,
    };
}

public sealed class ScanCompletionEvidence
{
    internal ScanCompletionEvidence(ScanRun run, long firstObservations)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstObservations);
        Run = run;
        FirstObservations = firstObservations;
    }

    public ScanRun Run { get; }
    public long FirstObservations { get; }
}

public abstract record ScanFinishEvidence
{
    private ScanFinishEvidence() { }

    public sealed record BindingLoss(RootBindingLoss Proof) : ScanFinishEvidence;

    public sealed record ExpectedCoverage : ScanFinishEvidence
    {
        internal ExpectedCoverage(long firstObservations)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(firstObservations);
            FirstObservations = firstObservations;
        }

        public long FirstObservations { get; }
    }
}

public enum ScanCheckpointOutcome
{
    Recorded,
    Stale,
}

public enum ScanRecoveryOutcome
{
    NoRunningScan,
    Recovered,
    DeferredClockSkew,
}

// A null status means no terminal transition was committed by this operation.
public sealed record ScanFinishResult(ScanStatus? Status, ScanTerminalReason? Reason);

public sealed class ScanRunWriteException(Exception cause, ScanTerminalReason? terminalReason = null)
    : Exception("The scan state could not be written.", cause)
{
    public ScanTerminalReason? TerminalReason { get; } = terminalReason;
}

public sealed class ScanClockRegressionException()
    : InvalidOperationException("The scan completion time precedes its start.");

public interface IScanRunRepository
{
    Task<ScanRun> StartAsync(
        long rootId,
        ScanType scanType,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken = default);

    Task<ScanCheckpointOutcome> RecordGapsAsync(
        ScanRun run,
        IReadOnlyDictionary<RootEnumerationGap, long> gaps,
        CancellationToken cancellationToken = default);

    Task<ScanFinishResult> FinishAsync(
        ScanRun run,
        ScanTerminalReason reason,
        DateTimeOffset completedAt,
        IReadOnlyDictionary<RootEnumerationGap, long>? gaps = null,
        CancellationToken cancellationToken = default,
        ScanFinishEvidence? evidence = null);

    Task<ScanFinishResult> CompleteAsync(
        ScanCompletionEvidence evidence,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken = default);

    Task<ScanRunSnapshot?> GetLatestAsync(
        long rootId,
        CancellationToken cancellationToken = default);

    /// <summary>Closes an interrupted run only after its previous owner has stopped.</summary>
    Task<bool> RecoverInterruptedAsync(
        long rootId,
        DateTimeOffset recoveredAt,
        CancellationToken cancellationToken = default);

    /// <summary>Recovers an interrupted run once the previous owner has stopped, or defers a future start time.</summary>
    Task<ScanRecoveryOutcome> TryRecoverInterruptedAsync(
        long rootId,
        DateTimeOffset recoveredAt,
        CancellationToken cancellationToken = default);
}

public enum IndexJobType
{
    Scan,
    Hash,
    Extract,
    Reconcile,
    Purge,
}

public enum IndexJobStatus
{
    Queued,
    Running,
    Completed,
    Failed,
    Cancelled,
}

public sealed record IndexJobRequest(
    long RootId,
    long? FileId,
    IndexJobType JobType,
    string DedupeKey,
    int Priority,
    DateTimeOffset CreatedAt,
    DateTimeOffset NextAttemptAt,
    long? ExpectedFileRevision,
    long ExpectedPolicyRevision);

public sealed record IndexJob(
    long Id,
    long RootId,
    long? FileId,
    IndexJobType JobType,
    string DedupeKey,
    IndexJobStatus Status,
    int Priority,
    int Attempts,
    DateTimeOffset CreatedAt,
    DateTimeOffset NextAttemptAt,
    long? ExpectedFileRevision,
    long ExpectedPolicyRevision,
    string? LeaseOwner,
    DateTimeOffset? LeaseUntil);

public interface IIndexJobRepository
{
    Task<long> EnqueueAsync(
        IndexJobRequest request,
        CancellationToken cancellationToken = default);

    Task<IndexJob?> ClaimNextAsync(
        string leaseOwner,
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default);

    Task<int> RecoverExpiredLeasesAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task CompleteAsync(
        long jobId,
        string leaseOwner,
        int attemptNumber,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken = default);

    Task RetryAsync(
        long jobId,
        string leaseOwner,
        int attemptNumber,
        DateTimeOffset failedAt,
        DateTimeOffset nextAttemptAt,
        string? errorMessage = null,
        CancellationToken cancellationToken = default);

    Task CancelAsync(
        long jobId,
        DateTimeOffset cancelledAt,
        CancellationToken cancellationToken = default);
}

public enum ReconcileEnqueueOutcome
{
    NotAdmitted,
    Queued,
    AlreadyRunning,
}

public interface IRootReconciliationScheduler
{
    const string DedupeKey = "root-reconcile";

    Task<ReconcileEnqueueOutcome> TryEnqueueAsync(
        long rootId, long expectedPolicyRevision, DateTimeOffset requestedAt, CancellationToken cancellationToken);
}
