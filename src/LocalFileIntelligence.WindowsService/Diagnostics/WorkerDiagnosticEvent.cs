using System.Buffers;
using System.ComponentModel;
using System.Security;
using System.Text.Json;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.WindowsService.Diagnostics;

internal enum DiagnosticCode
{
    Invalid,
    Started,
    MigrationCompleted,
    RecoveryCompleted,
    StartupPass,
    Stopping,
    ScanCompleted,
    RootStorageOverlap,
    ScanRecoveryClockSkew,
    ScanTerminal,
    HostFailure,
    Segment,
    Rotated,
    RootWatchSuspended,
    RootWatchResumed,
    RootWatchOverflow,
    RootWatchHintRejected,
    RootWatchHintSaturated,
    RootReconcileScheduleFailed,
    WatchRootSnapshotFailed,
    PathJobResult,
    RootReconcileResult,
    RootReconcileProbeFailed,
    RootReconcileUncommitted,
    IndexMaintenanceDeferred,
    SettingsReadFailed,
    Ipc,
}

internal enum DiagnosticLevel
{
    Info,
    Warning,
    Error,
}

internal enum FailureCategory
{
    Unexpected,
    Io,
    Access,
    Win32,
    Sqlite,
    InvalidData,
}

internal readonly record struct DiagnosticFailure(
    FailureCategory Category, int? HResult = null, int? NativeError = null, int? SqliteExtendedError = null)
{
    internal static DiagnosticFailure Describe(Exception error) => error switch
    {
        WorkerStorageOpenException { InnerException: { } inner } => Describe(inner),
        InstalledStorageGuardException { InnerException: { } inner } => Describe(inner),
        ServiceIdentityException { InnerException: { } inner } => Describe(inner),
        SqliteException sqlite => new(FailureCategory.Sqlite, SqliteExtendedError: sqlite.SqliteExtendedErrorCode),
        Win32Exception native => new(FailureCategory.Win32, NativeError: native.NativeErrorCode),
        UnauthorizedAccessException or SecurityException => new(FailureCategory.Access, error.HResult),
        InvalidDataException or FormatException or ArgumentException => new(FailureCategory.InvalidData, error.HResult),
        IOException => new(FailureCategory.Io, error.HResult),
        _ => new(FailureCategory.Unexpected),
    };

    internal string? CategoryName => Category switch
    {
        FailureCategory.Unexpected => "unexpected",
        FailureCategory.Io => "io",
        FailureCategory.Access => "access",
        FailureCategory.Win32 => "win32",
        FailureCategory.Sqlite => "sqlite",
        FailureCategory.InvalidData => "invalid_data",
        _ => null,
    };
}

internal readonly record struct WorkerDiagnosticEvent(
    DiagnosticCode Code, Guid? PassId = null, Guid? ScanId = null, long? RootId = null,
    bool? HashCoverageComplete = null, StartupIndexingSummary? Summary = null, ScanTerminalReason? ScanReason = null,
    WorkerFailure? HostFailure = null, DiagnosticFailure? Failure = null, ServicePhase? Phase = null, long? Sequence = null,
    RootWatchFailureReason? WatchFailure = null, int SuppressedCount = 0, WatchStorageFailureReason? StorageFailure = null,
    long? JobId = null, PathJobOutcome? PathOutcome = null, PathJobDisposition? JobDisposition = null,
    RootMarkerOutcome? RootOutcome = null, RootReconciliationIssue? ReconciliationIssue = null,
    bool OutcomeUnrecorded = false, IndexMaintenanceIssue? MaintenanceIssue = null, PipeObservation? Pipe = null,
    LocalSettingsStatus? SettingsIssue = null)
{
    internal const int Version = 1;
    internal const string SegmentCode = "DIAGNOSTICS_SEGMENT";

    internal static WorkerDiagnosticEvent FromStartup(StartupIndexingEvent observation, Guid passId)
    {
        ScanTerminalReason? reason = observation.Code is { } code ? ScanDiagnostics.ParseTerminalCode(code) : null;
        return new(observation.Code switch
        {
            StartupIndexingDiagnostics.RootStorageOverlap => DiagnosticCode.RootStorageOverlap,
            StartupIndexingDiagnostics.ScanRecoveryClockSkew => DiagnosticCode.ScanRecoveryClockSkew,
            StartupIndexingDiagnostics.ScanCompleted => DiagnosticCode.ScanCompleted,
            _ when reason.HasValue => DiagnosticCode.ScanTerminal,
            _ => DiagnosticCode.Invalid,
        }, passId, observation.CorrelationId, observation.RootId, observation.HashCoverageComplete, ScanReason: reason);
    }

    internal static WorkerDiagnosticEvent FromWatch(RootWatchObservation observation) =>
        new(observation.Event switch
        {
            RootWatchEvent.Suspended => DiagnosticCode.RootWatchSuspended,
            RootWatchEvent.Resumed => DiagnosticCode.RootWatchResumed,
            RootWatchEvent.Overflow => DiagnosticCode.RootWatchOverflow,
            RootWatchEvent.HintRejected => DiagnosticCode.RootWatchHintRejected,
            RootWatchEvent.HintSaturated => DiagnosticCode.RootWatchHintSaturated,
            RootWatchEvent.ScheduleFailed => DiagnosticCode.RootReconcileScheduleFailed,
            RootWatchEvent.SnapshotFailed => DiagnosticCode.WatchRootSnapshotFailed,
            _ => DiagnosticCode.Invalid,
        }, RootId: observation.RootId, WatchFailure: observation.Failure?.Reason, SuppressedCount: observation.SuppressedCount,
            StorageFailure: observation.StorageFailure?.Reason,
            Failure: observation.StorageFailure?.SqliteExtendedError is int sqliteCode
                ? new(FailureCategory.Sqlite, SqliteExtendedError: sqliteCode)
                : observation.Failure?.NativeError is int win32Code ? new(FailureCategory.Win32, NativeError: win32Code) : null);

    internal static WorkerDiagnosticEvent FromPathJob(PathJobObservation observation, int suppressedCount = 0) =>
        new(DiagnosticCode.PathJobResult, RootId: observation.RootId, JobId: observation.JobId,
            PathOutcome: observation.Outcome, JobDisposition: observation.Disposition, SuppressedCount: suppressedCount);

    internal static WorkerDiagnosticEvent FromReconciliation(RootReconciliationObservation observation) =>
        new(observation.Event switch
        {
            RootReconciliationEvent.Result => DiagnosticCode.RootReconcileResult,
            RootReconciliationEvent.ProbeFailed => DiagnosticCode.RootReconcileProbeFailed,
            RootReconciliationEvent.Uncommitted or RootReconciliationEvent.OutcomeUnrecorded => DiagnosticCode.RootReconcileUncommitted,
            _ => DiagnosticCode.Invalid,
        }, ScanId: observation.CorrelationId, RootId: observation.RootId, HashCoverageComplete: observation.HashCoverageComplete,
            RootOutcome: observation.Outcome, ReconciliationIssue: observation.Issue,
            OutcomeUnrecorded: observation.Event == RootReconciliationEvent.OutcomeUnrecorded);

    internal (string? Code, DiagnosticLevel Level) Describe() => Code switch
    {
        DiagnosticCode.Started => ("WORKER_STARTED", DiagnosticLevel.Info),
        DiagnosticCode.MigrationCompleted => ("WORKER_MIGRATION_COMPLETED", DiagnosticLevel.Info),
        DiagnosticCode.RecoveryCompleted => ("WORKER_RECOVERY_COMPLETED", DiagnosticLevel.Info),
        DiagnosticCode.StartupPass => (StartupIndexingDiagnostics.PassSummary, DiagnosticLevel.Info),
        DiagnosticCode.Stopping => ("WORKER_STOPPING", DiagnosticLevel.Info),
        DiagnosticCode.ScanCompleted => (StartupIndexingDiagnostics.ScanCompleted, DiagnosticLevel.Info),
        DiagnosticCode.RootStorageOverlap => (StartupIndexingDiagnostics.RootStorageOverlap, DiagnosticLevel.Warning),
        DiagnosticCode.ScanRecoveryClockSkew => (StartupIndexingDiagnostics.ScanRecoveryClockSkew, DiagnosticLevel.Warning),
        DiagnosticCode.ScanTerminal when ScanReason is { } reason && reason != ScanTerminalReason.Legacy && Enum.IsDefined(reason)
            => DescribeScan(reason),
        DiagnosticCode.HostFailure when HostFailure is WorkerFailure.MigrationFailed or WorkerFailure.WorkerFailed
            => (WorkerCommand.DescribeFailure(HostFailure.Value).Code, DiagnosticLevel.Error),
        DiagnosticCode.Segment => (SegmentCode, DiagnosticLevel.Info),
        DiagnosticCode.Rotated => ("DIAGNOSTICS_ROTATED", DiagnosticLevel.Info),
        DiagnosticCode.RootWatchSuspended => ("ROOT_WATCH_SUSPENDED", DiagnosticLevel.Warning),
        DiagnosticCode.RootWatchResumed => ("ROOT_WATCH_RESUMED", DiagnosticLevel.Info),
        DiagnosticCode.RootWatchOverflow => ("ROOT_WATCH_OVERFLOW", DiagnosticLevel.Warning),
        DiagnosticCode.RootWatchHintRejected => ("ROOT_WATCH_HINT_REJECTED", DiagnosticLevel.Warning),
        DiagnosticCode.RootWatchHintSaturated => ("ROOT_WATCH_HINT_SATURATED", DiagnosticLevel.Info),
        DiagnosticCode.RootReconcileScheduleFailed => ("ROOT_RECONCILE_SCHEDULE_FAILED", DiagnosticLevel.Warning),
        DiagnosticCode.WatchRootSnapshotFailed => ("WATCH_ROOT_SNAPSHOT_FAILED", DiagnosticLevel.Warning),
        DiagnosticCode.PathJobResult when PathOutcome is { } outcome && Enum.IsDefined(outcome) =>
            ("PATH_JOB_RESULT", DescribePathJob(outcome, JobDisposition)),
        DiagnosticCode.RootReconcileResult when ScanId.HasValue && RootOutcome.HasValue =>
            ("ROOT_RECONCILE_RESULT", RootOutcome.Value.Disposition is RootMarkerDisposition.Failed or RootMarkerDisposition.RetryScheduled
                ? DiagnosticLevel.Warning : DiagnosticLevel.Info),
        DiagnosticCode.RootReconcileProbeFailed when RootOutcome?.ProbeFailure is not null =>
            ("ROOT_RECONCILE_PROBE_FAILED", DiagnosticLevel.Warning),
        DiagnosticCode.RootReconcileUncommitted when ScanId.HasValue && ReconciliationIssue.HasValue =>
            ("ROOT_RECONCILE_UNCOMMITTED", OutcomeUnrecorded && ReconciliationIssue == RootReconciliationIssue.SettlementRejected
                ? DiagnosticLevel.Info : DiagnosticLevel.Warning),
        DiagnosticCode.IndexMaintenanceDeferred when MaintenanceIssue == IndexMaintenanceIssue.StorageBusy =>
            ("INDEX_MAINTENANCE_BUSY", DiagnosticLevel.Warning),
        DiagnosticCode.IndexMaintenanceDeferred when MaintenanceIssue == IndexMaintenanceIssue.StorageUnavailable =>
            ("INDEX_MAINTENANCE_UNAVAILABLE", DiagnosticLevel.Warning),
        DiagnosticCode.IndexMaintenanceDeferred when MaintenanceIssue == IndexMaintenanceIssue.Deadline =>
            ("INDEX_MAINTENANCE_DEADLINE", DiagnosticLevel.Warning),
        DiagnosticCode.SettingsReadFailed => (SettingsIssue switch
        {
            LocalSettingsStatus.Busy => "SETTINGS_READ_BUSY",
            LocalSettingsStatus.Malformed => "SETTINGS_INVALID",
            LocalSettingsStatus.Unsupported => "SETTINGS_VERSION_UNSUPPORTED",
            _ => "SETTINGS_READ_UNAVAILABLE",
        }, DiagnosticLevel.Warning),
        DiagnosticCode.Ipc when Pipe is { Event: PipeEvent.Unavailable } => ("IPC_ENDPOINT_UNAVAILABLE", DiagnosticLevel.Warning),
        DiagnosticCode.Ipc when Pipe is { Event: PipeEvent.Available } => ("IPC_ENDPOINT_AVAILABLE", DiagnosticLevel.Info),
        DiagnosticCode.Ipc when Pipe is { Event: PipeEvent.RequestFailed } pipe =>
            ("IPC_REQUEST_FAILED", pipe.Reason is PipeReason.AuthenticationUnavailable or PipeReason.AuthenticationFailed
                or PipeReason.GrantRevoked or PipeReason.RootSettlementBusy
                ? DiagnosticLevel.Info : DiagnosticLevel.Warning),
        _ => (null, default),
    };

    private static DiagnosticLevel DescribePathJob(PathJobOutcome outcome, PathJobDisposition? disposition)
    {
        if (outcome == PathJobOutcome.PathUnsafe || disposition == PathJobDisposition.RetryScheduled)
        {
            return DiagnosticLevel.Info;
        }

        return disposition == PathJobDisposition.Failed || outcome is PathJobOutcome.HashReadFailed
            or PathJobOutcome.PathAccessDenied or PathJobOutcome.PathInvalidMetadata or PathJobOutcome.RootAccessDenied
            or PathJobOutcome.RootUnavailable or PathJobOutcome.RootUnverified or PathJobOutcome.NativeIoFailed
            or PathJobOutcome.NativeProtocolError or PathJobOutcome.StorageUnavailable
            ? DiagnosticLevel.Warning : DiagnosticLevel.Info;
    }

    internal ReadOnlyMemory<byte> Encode(Guid workerId, DateTimeOffset now, long lostRecords = 0)
    {
        (string? code, DiagnosticLevel level) = Describe();
        string? phaseName = Phase switch
        {
            ServicePhase.Starting => "starting",
            ServicePhase.Migrating => "migrating",
            ServicePhase.Recovering => "recovering",
            ServicePhase.Indexing => "indexing",
            ServicePhase.Idle => "idle",
            ServicePhase.Stopping => "stopping",
            ServicePhase.Stopped => "stopped",
            _ => null,
        };
        string? pipeReason = Pipe is { } pipe ? DescribePipeReason(pipe.Reason) : null;
        string? endpoint = Pipe?.Endpoint switch
        {
            IpcEndpoint.Query => "query",
            IpcEndpoint.Control => "control",
            _ => null,
        };
        if (code is null || (Phase.HasValue && phaseName is null) || (Failure.HasValue && Failure.Value.CategoryName is null)
            || (JobDisposition is { } disposition && (Code != DiagnosticCode.PathJobResult || JobId is null || !Enum.IsDefined(disposition)))
            || PassId == Guid.Empty || ScanId == Guid.Empty || RootId is <= 0 || JobId is <= 0
            || (Pipe is { } ipc && (Code != DiagnosticCode.Ipc || pipeReason is null || ipc.CorrelationId == Guid.Empty
                || (ipc.Endpoint.HasValue && endpoint is null))))
        {
            return default;
        }

        ArrayBufferWriter<byte> bytes = new();
        using (Utf8JsonWriter json = new(bytes))
        {
            json.WriteStartObject();
            json.WriteNumber("v", Version);
            json.WriteString("utc", UtcTimestamp.Format(now));
            json.WriteString("level", level switch
            {
                DiagnosticLevel.Warning => "warning",
                DiagnosticLevel.Error => "error",
                _ => "info",
            });
            json.WriteString("code", code);
            json.WriteString("worker_id", workerId);
            json.WriteString("correlation_id", Pipe?.CorrelationId ?? ScanId ?? PassId ?? workerId);
            if (pipeReason is not null)
            {
                json.WriteString("ipc_reason", pipeReason);
                if (endpoint is not null)
                {
                    json.WriteString("endpoint", endpoint);
                }
            }

            if (PassId is { } pass)
            {
                json.WriteString("pass_id", pass);
            }

            if (RootId is { } root)
            {
                json.WriteNumber("root_id", root);
            }

            if (JobId is { } job)
            {
                json.WriteNumber("job_id", job);
            }

            if (PathOutcome is { } outcome && Enum.IsDefined(outcome))
            {
                json.WriteString("job_result", PathJobDiagnostics.Code(outcome));
            }

            if (JobDisposition is { } jobDisposition)
            {
                json.WriteString("job_disposition", PathJobDiagnostics.Code(jobDisposition));
            }

            if (RootOutcome is { } rootOutcome)
            {
                json.WriteString("reconcile_reason", rootOutcome.ReasonCode);
                json.WriteString("reconcile_disposition", rootOutcome.Disposition switch
                {
                    RootMarkerDisposition.Completed => "completed",
                    RootMarkerDisposition.CoverageOnly => "coverage_only",
                    RootMarkerDisposition.RetryScheduled => "retry_scheduled",
                    RootMarkerDisposition.Failed => "failed",
                    RootMarkerDisposition.Superseded => "superseded",
                    RootMarkerDisposition.Stopped => "stopped",
                    _ => throw new InvalidOperationException("The diagnostic reconciliation disposition is invalid."),
                });
            }

            if (ReconciliationIssue is { } issue)
            {
                json.WriteString("reconcile_reason", new RootMarkerOutcome(RootMarkerDisposition.Failed, Issue: issue).ReasonCode);
                json.WriteString("reconcile_stage", OutcomeUnrecorded ? "outcome_unrecorded" : "scan_finish");
            }

            if (HashCoverageComplete is { } hash)
            {
                json.WriteString("hash_coverage", hash ? "complete" : "incomplete");
            }

            if (phaseName is not null)
            {
                json.WriteString("phase", phaseName);
            }

            if (Summary is { } summary)
            {
                json.WriteNumber("recovered_scans", summary.RecoveredScans);
                json.WriteNumber("recovered_leases", summary.RecoveredLeases);
                json.WriteNumber("scanned_roots", summary.ScannedRoots);
                json.WriteNumber("deferred_roots", summary.DeferredRoots);
                json.WriteNumber("overlapping_roots", summary.OverlappingRoots);
            }

            if (Failure is { } failure)
            {
                json.WriteString("failure_category", failure.CategoryName);
                WriteNumber("hresult", failure.HResult);
                WriteNumber("win32_error", failure.NativeError);
                WriteNumber("sqlite_extended_error", failure.SqliteExtendedError);
            }

            if (Sequence is { } sequence)
            {
                json.WriteNumber("segment", sequence);
            }

            string? watchReason = WatchFailure switch
            {
                RootWatchFailureReason.Missing => "missing",
                RootWatchFailureReason.Replaced => "replaced",
                RootWatchFailureReason.Unsafe => "unsafe",
                RootWatchFailureReason.AccessDenied => "access_denied",
                RootWatchFailureReason.Unavailable => "unavailable",
                RootWatchFailureReason.SharingViolation => "sharing_violation",
                RootWatchFailureReason.NativeFailure => "native_failure",
                RootWatchFailureReason.Deadline => "deadline",
                RootWatchFailureReason.CancellationFailed => "cancellation_failed",
                _ => null,
            };
            if (watchReason is not null)
            {
                json.WriteString("watch_reason", watchReason);
            }

            string? storageReason = StorageFailure switch
            {
                WatchStorageFailureReason.Contention => "contention",
                WatchStorageFailureReason.Unavailable => "unavailable",
                _ => null,
            };
            if (storageReason is not null)
            {
                json.WriteString("storage_reason", storageReason);
            }

            if (SuppressedCount > 0)
            {
                json.WriteNumber("suppressed_count", SuppressedCount);
            }

            if (lostRecords != 0)
            {
                json.WriteNumber("lost_records", lostRecords);
            }

            json.WriteEndObject();

            void WriteNumber(string name, int? value)
            {
                if (value is { } number)
                {
                    json.WriteNumber(name, number);
                }
            }
        }

        bytes.GetSpan(1)[0] = (byte)'\n';
        bytes.Advance(1);
        return bytes.WrittenMemory;
    }

    private static string? DescribePipeReason(PipeReason reason) => reason switch
    {
        PipeReason.FirstInstanceDenied => "first_instance_denied",
        PipeReason.BindFailed => "bind_failed",
        PipeReason.InstanceLost => "instance_lost",
        PipeReason.FastRetriesExhausted => "fast_retries_exhausted",
        PipeReason.Recovered => "recovered",
        PipeReason.InvalidLength => "invalid_length",
        PipeReason.TruncatedFrame => "truncated_frame",
        PipeReason.ConnectionFailed => "connection_failed",
        PipeReason.InvalidRequest => "invalid_request",
        PipeReason.PayloadTooLarge => "payload_too_large",
        PipeReason.UnknownOperation => "unknown_operation",
        PipeReason.VersionMismatch => "version_mismatch",
        PipeReason.AccessDenied => "access_denied",
        PipeReason.AuthenticationUnavailable => "authentication_unavailable",
        PipeReason.AuthenticationFailed => "authentication_failed",
        PipeReason.PeerRejected => "peer_rejected",
        PipeReason.AuthorizationStoreFailed => "authorization_store_failed",
        PipeReason.GrantRevoked => "grant_revoked",
        PipeReason.CodecFailed => "codec_failed",
        PipeReason.HandlerFailed => "handler_failed",
        PipeReason.OwnerActivityUnreadable => "owner_activity_unreadable",
        PipeReason.SettingsStorageFailed => "settings_storage_failed",
        PipeReason.InvalidReply => "invalid_reply",
        PipeReason.HandshakeTimeout => "handshake_timeout",
        PipeReason.IdleTimeout => "idle_timeout",
        PipeReason.RequestDeadline => "request_deadline",
        PipeReason.RootSettlementBusy => "root_settlement_busy",
        _ => null,
    };

    private static (string Code, DiagnosticLevel Level) DescribeScan(ScanTerminalReason reason)
    {
        ScanTermination scan = ScanDiagnostics.Describe(reason);
        return (scan.Code, scan.Status switch
        {
            ScanStatus.Cancelled => DiagnosticLevel.Info,
            ScanStatus.Failed => DiagnosticLevel.Error,
            _ => DiagnosticLevel.Warning,
        });
    }
}
