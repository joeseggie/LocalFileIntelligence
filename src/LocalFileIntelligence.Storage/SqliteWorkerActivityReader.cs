using System.Collections.Frozen;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

public sealed class SqliteWorkerActivityReader(
    SqliteConnectionFactory factory, Func<CancellationToken, ValueTask>? checkpoint = null) : IWorkerActivityQueries
{
    private const int CandidateFactor = 4;
    private const string Prior = "prior:";
    private static readonly FrozenDictionary<string, PathJobOutcome> PathCodes = Enum.GetValues<PathJobOutcome>()
        .ToFrozenDictionary(PathJobDiagnostics.Code, StringComparer.Ordinal);

    internal static string PageSql(ActivityQuery query)
    {
        string index = (query.View, query.Filter) switch
        {
            (ActivityView.Scans, ActivityFilter.RecordedFailures) => "INDEXED BY scan_runs_activity_candidates",
            (ActivityView.Jobs, ActivityFilter.RecordedFailures) => "INDEXED BY jobs_activity_candidates",
            _ => "",
        };
        string where = (query.View, query.Filter) switch
        {
            (ActivityView.Scans, ActivityFilter.RecordedFailures) => "WHERE status IN ('incomplete', 'failed')",
            (ActivityView.Jobs, ActivityFilter.RecordedFailures) => "WHERE j.status = 'failed'",
            _ => "",
        };
        if (query.BeforeId > 0)
        {
            where += where.Length == 0 ? "WHERE " : " AND ";
            where += query.View == ActivityView.Scans ? "id < $beforeId" : "j.id < $beforeId";
        }

        return query.View switch
        {
            ActivityView.Scans => $"""
                SELECT id, root_id, scan_type, status, started_at, completed_at, files_discovered, files_processed,
                       files_failed, correlation_id, verified_end, reason_code, expected_policy_revision
                FROM scan_runs {index} {where}
                ORDER BY id DESC LIMIT $take;
                """,
            ActivityView.Jobs => $"""
                SELECT j.id, j.root_id, j.job_type, j.status, j.attempts, j.created_at, j.completed_at,
                       j.next_attempt_at, j.lease_until, COALESCE(p.pacing_only, 0),
                       j.expected_policy_revision, r.policy_revision,
                       ({SqliteIndexJobRepository.IsRootMarker("j")}) AND p.job_id IS NULL,
                       CASE WHEN j.status IN ('queued', 'completed', 'failed')
                                 AND octet_length(j.error_message) BETWEEN 1 AND 64
                            THEN CASE WHEN instr(CAST(j.error_message AS BLOB), X'00') = 0 THEN j.error_message END
                       END
                FROM index_jobs AS j {index}
                LEFT JOIN path_recheck_jobs AS p ON p.job_id = j.id
                LEFT JOIN index_roots AS r ON r.id = j.root_id
                {where}
                ORDER BY j.id DESC LIMIT $take;
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(query)),
        };
    }

    public async Task<ActivityPage> ReadAsync(ActivityQuery query, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!query.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(query));
        }

        await using SqliteConnectionLease lease = await factory.OpenHealthReaderAsync(cancellationToken).ConfigureAwait(false);
        if (checkpoint is not null)
        {
            await checkpoint(cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = PageSql(query);
        bool filtered = query.Filter == ActivityFilter.RecordedFailures;
        int window = filtered ? query.Limit * CandidateFactor : query.Limit;
        command.Parameters.AddWithValue("$take", window + 1);
        if (query.BeforeId > 0)
        {
            command.Parameters.AddWithValue("$beforeId", query.BeforeId);
        }

        List<ActivityEntry> entries = new(query.Limit);
        long lastExamined = 0;
        bool more = false;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        bool hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        DateTimeOffset evaluatedAt = UtcTimestamp.Parse(UtcTimestamp.Format(clock.GetUtcNow()));
        for (int examined = 0; hasRow; examined++, hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (examined == window || entries.Count == query.Limit)
            {
                more = true;
                break;
            }

            long id = reader.GetInt64(0), rootId = reader.GetInt64(1);
            if (id <= 0 || rootId <= 0 || (lastExamined != 0 && id >= lastExamined))
            {
                throw new InvalidDataException("Invalid activity row identity or order.");
            }

            (ActivityEntry Entry, bool RecordedFailure) projected = query.View == ActivityView.Scans
                ? await ReadScanAsync(connection, transaction, reader, id, rootId, evaluatedAt, cancellationToken).ConfigureAwait(false)
                : ReadJob(reader, id, rootId, evaluatedAt);
            lastExamined = id;
            if (!filtered || projected.RecordedFailure)
            {
                entries.Add(projected.Entry);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new(evaluatedAt, entries.AsReadOnly(), more ? lastExamined : null);
    }

    private static async ValueTask<(ScanActivity Entry, bool RecordedFailure)> ReadScanAsync(
        SqliteConnection connection, SqliteTransaction transaction, SqliteDataReader reader, long id, long rootId,
        DateTimeOffset now, CancellationToken token)
    {
        ScanType type = SqliteScanRunRepository.ParseScanType(reader.GetString(2));
        ScanStatus status = SqliteScanRunRepository.ParseScanStatus(reader.GetString(3));
        DateTimeOffset started = UtcTimestamp.Parse(reader.GetString(4));
        DateTimeOffset? completed = ReadTime(reader, 5);
        ScanProgress progress = new(reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8));
        Guid? correlation = reader.IsDBNull(9) ? null : SqliteScanRunRepository.ParseCorrelationId(reader.GetString(9));
        bool verifiedEnd = ReadFlag(reader, 10);
        ScanTerminalReason? reason = reader.IsDBNull(11) ? null
            : ScanDiagnostics.ParseTerminalCode(reader.GetString(11)) ?? throw new InvalidDataException("Invalid activity scan reason.");
        if ((status == ScanStatus.Running) != (completed is null) || completed < started
            || progress is { FilesDiscovered: < 0 } or { FilesProcessed: < 0 } or { FilesFailed: < 0 }
            || (verifiedEnd && (status != ScanStatus.Completed || correlation is null || reader.IsDBNull(12) || reader.GetInt64(12) <= 0))
            || (reason is { } terminal && ScanDiagnostics.Describe(terminal).Status != status))
        {
            throw new InvalidDataException("Invalid activity scan state.");
        }

        IEnumerable<RootEnumerationGap> gaps = reason == ScanTerminalReason.CoverageGaps
            ? (await SqliteScanRunRepository.ReadGapsAsync(connection, transaction, id, token).ConfigureAwait(false)).Keys
            : [];
        (ActivityReason category, bool failure) = WorkerActivityClassifier.Scan(status, reason, gaps);
        return (new(id, rootId, type, status, started, completed, progress, correlation, verifiedEnd,
            status == ScanStatus.Running && started > now, category), failure);
    }

    private static (JobActivity Entry, bool RecordedFailure) ReadJob(SqliteDataReader reader, long id, long rootId, DateTimeOffset now)
    {
        IndexJobType type = reader.GetString(2) switch
        {
            "scan" => IndexJobType.Scan,
            "hash" => IndexJobType.Hash,
            "extract" => IndexJobType.Extract,
            "reconcile" => IndexJobType.Reconcile,
            "purge" => IndexJobType.Purge,
            _ => throw new InvalidDataException("Invalid activity job type."),
        };
        string status = reader.GetString(3);
        int attempts = checked((int)reader.GetInt64(4));
        DateTimeOffset created = UtcTimestamp.Parse(reader.GetString(5));
        DateTimeOffset? completed = ReadTime(reader, 6);
        DateTimeOffset? retry = null;
        DateTimeOffset? leaseUntil = ReadTime(reader, 8);
        bool reserved = ReadFlag(reader, 9);
        long revision = reader.GetInt64(10);
        long currentRevision = reader.IsDBNull(11) ? 0 : reader.GetInt64(11);
        bool rootMarker = ReadFlag(reader, 12);
        string? code = reader.IsDBNull(13) ? null : reader.GetString(13);
        if (attempts < 0 || (status == "running") != leaseUntil.HasValue || (reserved && status != "queued")
            || (status is "queued" or "running" && completed.HasValue) || revision <= 0 || revision > currentRevision)
        {
            throw new InvalidDataException("Invalid activity job state.");
        }

        ActivityReason reason = ActivityReason.None;
        ActivityJobState state;
        switch (status)
        {
            case "queued" when reserved:
                state = ActivityJobState.Reserved;
                break;
            case "queued" when attempts == 0:
                state = ActivityJobState.Queued;
                break;
            case "queued":
                retry = UtcTimestamp.Parse(reader.GetString(7));
                state = retry > now ? ActivityJobState.RetryWaiting : ActivityJobState.RetryDue;
                (reason, _) = DecodeReason(code, rootMarker, failed: false);
                break;
            case "running":
                state = leaseUntil <= now ? ActivityJobState.ExpiredLease : ActivityJobState.RunningLease;
                break;
            case "completed":
                state = rootMarker ? code switch
                {
                    SqliteIndexJobRepository.RootLimitedCoverage or Prior + SqliteIndexJobRepository.RootLimitedCoverage =>
                        ActivityJobState.LimitedCoverage,
                    "root_ineligible" or "root_not_found" or "policy_changed" or "scan_context_stale" => ActivityJobState.Superseded,
                    _ => ActivityJobState.Completed,
                } : ActivityJobState.Completed;
                break;
            case "failed":
                state = ActivityJobState.Failed;
                bool resolved;
                (reason, resolved) = DecodeReason(code, rootMarker, failed: true);
                if (revision < currentRevision)
                {
                    state = ActivityJobState.Superseded;
                }
                else if (resolved)
                {
                    state = ActivityJobState.Resolved;
                }
                else if (reason == ActivityReason.ExpectedCoverage && rootMarker)
                {
                    state = ActivityJobState.Superseded;
                }

                if (reason is ActivityReason.None or ActivityReason.Unknown)
                {
                    reason = type == IndexJobType.Extract ? ActivityReason.Extraction : ActivityReason.Unknown;
                }

                break;
            case "cancelled":
                state = ActivityJobState.Cancelled;
                break;
            default:
                throw new InvalidDataException("Invalid activity job status.");
        }

        return (new(id, rootId, type, state, attempts, created, completed, retry, reason), state == ActivityJobState.Failed);
    }

    internal static (ActivityReason Reason, bool Resolved) DecodeReason(string? code, bool rootMarker, bool failed)
    {
        if (code is null)
        {
            return (ActivityReason.Unknown, false);
        }

        if (!rootMarker)
        {
            return (code switch
            {
                SqliteIndexJobRepository.LeaseExpiredError => ActivityReason.ServiceOrStorage,
                _ when PathCodes.TryGetValue(code, out PathJobOutcome outcome) => WorkerActivityClassifier.Path(outcome),
                _ => ActivityReason.Unknown,
            }, false);
        }

        bool prior = false;
        if (failed)
        {
            const string prefix = SqliteIndexJobRepository.RootFailurePrefix;
            prior = code.StartsWith(Prior + prefix, StringComparison.Ordinal);
            if (!prior && !code.StartsWith(prefix, StringComparison.Ordinal))
            {
                return (ActivityReason.Unknown, false);
            }

            code = code[(prefix.Length + (prior ? Prior.Length : 0))..];
        }

        // A matched failure token can still have an unknown cause, e.g. coverage_gaps without the scan's gap set.
        ActivityReason? category = ScanDiagnostics.ParseTerminalCode(code) is { } scan and not ScanTerminalReason.Legacy
            ? WorkerActivityClassifier.ScanReason(scan)
            : code switch
            {
                "probe_unavailable" => WorkerActivityClassifier.Probe(RootProbeFailure.Unavailable),
                "probe_access_denied" => WorkerActivityClassifier.Probe(RootProbeFailure.AccessDenied),
                "probe_unverified" => WorkerActivityClassifier.Probe(RootProbeFailure.Unverified),
                "clock_regression" => WorkerActivityClassifier.Reconciliation(RootReconciliationIssue.ClockRegression),
                "finish_deadline" => WorkerActivityClassifier.Reconciliation(RootReconciliationIssue.FinishDeadline),
                "storage_unavailable" => WorkerActivityClassifier.Reconciliation(RootReconciliationIssue.StorageUnavailable),
                "storage_busy" => WorkerActivityClassifier.Reconciliation(RootReconciliationIssue.StorageBusy),
                "settlement_rejected" => WorkerActivityClassifier.Reconciliation(RootReconciliationIssue.SettlementRejected),
                "completed" => ActivityReason.None,
                _ => null,
            };
        return (category ?? ActivityReason.Unknown, prior && category is not (null or ActivityReason.None));
    }

    private static DateTimeOffset? ReadTime(SqliteDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : UtcTimestamp.Parse(reader.GetString(column));

    private static bool ReadFlag(SqliteDataReader reader, int column) => reader.GetInt64(column) switch
    {
        0 => false,
        1 => true,
        _ => throw new InvalidDataException("Invalid activity row flag."),
    };
}
