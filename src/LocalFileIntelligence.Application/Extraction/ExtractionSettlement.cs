using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Extraction;

public enum ExtractionDisposition
{
    NotSettled,
    Completed,
    RetryScheduled,
    Failed,
    Cancelled,
}

public enum ExtractionFollowUp
{
    None,
    RequeueWithoutCharge,
    RecheckPathOrRoot,
    HoldUntilHostReady,
}

/// <summary>A settlement proposal; only an owned, fenced writer can commit it.</summary>
public sealed class ExtractionSettlement
{
    internal const int MaximumAttempts = 3;

    private ExtractionSettlement(ExtractionOutcome outcome, ExtractionDisposition disposition,
        string? jobErrorCode = null, ExtractionFollowUp followUp = ExtractionFollowUp.None,
        TimeSpan? retryDelay = null, FileEntryExtractionStatus? completedFileStatus = null)
    {
        Outcome = outcome;
        Disposition = disposition;
        JobErrorCode = jobErrorCode;
        FollowUp = followUp;
        RetryDelay = retryDelay;
        CompletedFileStatus = completedFileStatus;
    }

    public ExtractionOutcome Outcome { get; }
    public ExtractionDisposition Disposition { get; }
    public string? JobErrorCode { get; }
    public ExtractionFollowUp FollowUp { get; }
    public TimeSpan? RetryDelay { get; }
    public FileEntryExtractionStatus? CompletedFileStatus { get; }

    public static ExtractionSettlement For(ExtractionOutcome outcome, int attemptNumber)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attemptNumber);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(attemptNumber, MaximumAttempts);

        return outcome switch
        {
            ExtractionOutcome.Succeeded => new(outcome, ExtractionDisposition.Completed,
                completedFileStatus: FileEntryExtractionStatus.Extracted),
            ExtractionOutcome.UnsupportedFormat or ExtractionOutcome.NoRegisteredAdapter or ExtractionOutcome.InputLimitAtAdmission
                => new(outcome, ExtractionDisposition.Completed, completedFileStatus: FileEntryExtractionStatus.Unsupported),
            ExtractionOutcome.JobStale or ExtractionOutcome.PathTombstoned => new(outcome, ExtractionDisposition.Cancelled),
            ExtractionOutcome.Stopped or ExtractionOutcome.CallerCancelled => new(outcome, ExtractionDisposition.Cancelled,
                followUp: ExtractionFollowUp.RequeueWithoutCharge),
            ExtractionOutcome.FileChanged or ExtractionOutcome.PathAbsent or ExtractionOutcome.RootRecheckRequired
                => new(outcome, ExtractionDisposition.Completed, followUp: ExtractionFollowUp.RecheckPathOrRoot),
            ExtractionOutcome.LeaseLost or ExtractionOutcome.StorageUnavailable => new(outcome, ExtractionDisposition.NotSettled),
            ExtractionOutcome.PathBusy => Retry(PathJobDiagnostics.Code(PathJobOutcome.PathBusy)),
            ExtractionOutcome.RootUnavailable => Retry(PathJobDiagnostics.Code(PathJobOutcome.RootUnavailable)),
            ExtractionOutcome.RootUnverified => Retry(PathJobDiagnostics.Code(PathJobOutcome.RootUnverified)),
            ExtractionOutcome.StorageBusy => Retry(PathJobDiagnostics.Code(PathJobOutcome.StorageBusy)),
            ExtractionOutcome.JobDeadline => Retry(PathJobDiagnostics.Code(PathJobOutcome.JobDeadline)),
            ExtractionOutcome.PathAccessDenied => Fail(PathJobDiagnostics.Code(PathJobOutcome.PathAccessDenied)),
            ExtractionOutcome.RootAccessDenied => Fail(PathJobDiagnostics.Code(PathJobOutcome.RootAccessDenied)),
            ExtractionOutcome.PathUnsafe => Fail(PathJobDiagnostics.Code(PathJobOutcome.PathUnsafe)),
            ExtractionOutcome.PathInvalidMetadata => Fail(PathJobDiagnostics.Code(PathJobOutcome.PathInvalidMetadata)),
            ExtractionOutcome.NativeIoFailed => Fail(PathJobDiagnostics.Code(PathJobOutcome.NativeIoFailed)),
            ExtractionOutcome.NativeProtocolError => Fail(PathJobDiagnostics.Code(PathJobOutcome.NativeProtocolError)),
            ExtractionOutcome.HostUnavailable => Retry("extract_host_unavailable", ExtractionFollowUp.HoldUntilHostReady),
            ExtractionOutcome.DeadlineExceeded => Retry("extract_deadline"),
            ExtractionOutcome.WorkerCrashed => Retry("extract_worker_crashed"),
            ExtractionOutcome.InputLimitExceeded => Fail("extract_input_limit"),
            ExtractionOutcome.OutputLimitExceeded => Fail("extract_output_limit"),
            ExtractionOutcome.MemoryLimitExceeded => Fail("extract_memory_limit"),
            ExtractionOutcome.InvalidContent => Fail("extract_invalid_content"),
            ExtractionOutcome.ProtectedContent => Fail("extract_protected_content"),
            ExtractionOutcome.ReadFailed => Fail("extract_read_failed"),
            ExtractionOutcome.InvalidWorkerReply => Fail("extract_protocol_error"),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
        };

        ExtractionSettlement Retry(string code, ExtractionFollowUp followUp = ExtractionFollowUp.None)
            => attemptNumber < MaximumAttempts
                ? new(outcome, ExtractionDisposition.RetryScheduled, code, followUp,
                    TimeSpan.FromSeconds(attemptNumber == 1 ? 30 : 60))
                : new(outcome, ExtractionDisposition.Failed, code, followUp);

        ExtractionSettlement Fail(string code) => new(outcome, ExtractionDisposition.Failed, code);
    }
}
