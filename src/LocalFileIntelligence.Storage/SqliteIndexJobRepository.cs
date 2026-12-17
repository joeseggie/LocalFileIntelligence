using System.Globalization;
using LocalFileIntelligence.Application.Persistence;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

public sealed partial class SqliteIndexJobRepository : IIndexJobRepository, IRootReconciliationScheduler,
    IPathRecheckJobRepository, IRootReconciliationJobs
{
    public const int MaximumAttempts = 3;
    internal const string LeaseExpiredError = "lease_expired";
    private const string ClaimableRootStatuses = "'pending', 'scanning', 'ready'";
    internal const string RetainedRootStatuses = "'pending', 'scanning', 'ready', 'paused'";
    private static readonly TimeSpan MinimumLeaseDuration = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan MaximumLeaseDuration = TimeSpan.FromHours(1);
    private static readonly string ClaimableJobPredicate = CurrentWorkPredicate("j", ClaimableRootStatuses);
    private static readonly string RetainedJobPredicate = CurrentWorkPredicate("index_jobs", RetainedRootStatuses);
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly TimeProvider _clock;

    public SqliteIndexJobRepository(SqliteConnectionFactory connectionFactory, TimeProvider? clock = null)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<long> EnqueueAsync(
        IndexJobRequest request,
        CancellationToken cancellationToken = default)
    {
        EnqueuedJob? job = await EnqueueCoreAsync(request, forRootReconciliation: false, cancellationToken)
            .ConfigureAwait(false);
        return job?.Id ?? throw new InvalidOperationException("The root or file is unavailable or its revision has changed.");
    }

    public async Task<ReconcileEnqueueOutcome> TryEnqueueAsync(
        long rootId, long expectedPolicyRevision, DateTimeOffset requestedAt, CancellationToken cancellationToken)
    {
        IndexJobRequest request = new(rootId, null, IndexJobType.Reconcile, IRootReconciliationScheduler.DedupeKey,
            RootPriority, requestedAt, requestedAt, null, expectedPolicyRevision);
        EnqueuedJob? job = await EnqueueCoreAsync(request, forRootReconciliation: true, cancellationToken)
            .ConfigureAwait(false);
        return ReconcileOutcome(job);
    }

    internal static bool CanAdmitRootMarker(IndexRoot root) =>
        root.Enabled && root.Status is IndexRootStatus.Pending or IndexRootStatus.Scanning or IndexRootStatus.Ready or IndexRootStatus.Error;

    internal static async Task<ReconcileEnqueueOutcome> AdmitRootMarkerAsync(
        SqliteTransaction tx, long rootId, long expectedPolicyRevision, DateTimeOffset now, CancellationToken token) =>
        ReconcileOutcome(await EnqueueCoreAsync(PathConnection(tx), tx, new(rootId, null, IndexJobType.Reconcile,
            IRootReconciliationScheduler.DedupeKey, RootPriority, now, now, null, expectedPolicyRevision),
            forRootReconciliation: true, token).ConfigureAwait(false));

    private static ReconcileEnqueueOutcome ReconcileOutcome(EnqueuedJob? job) =>
        job is null ? ReconcileEnqueueOutcome.NotAdmitted
            : job.Value.IsRunning ? ReconcileEnqueueOutcome.AlreadyRunning : ReconcileEnqueueOutcome.Queued;

    private readonly record struct EnqueuedJob(long Id, bool IsRunning);

    private async Task<EnqueuedJob?> EnqueueCoreAsync(
        IndexJobRequest request, bool forRootReconciliation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);
        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction();
        EnqueuedJob? result = await EnqueueCoreAsync(connection, transaction, request, forRootReconciliation, cancellationToken)
            .ConfigureAwait(false);
        if (result is not null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    private static async Task<EnqueuedJob?> EnqueueCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, IndexJobRequest request,
        bool forRootReconciliation, CancellationToken cancellationToken)
    {
        string createdAt = SqliteRepositoryValues.FormatTimestamp(request.CreatedAt);
        string nextAttemptAt = SqliteRepositoryValues.FormatTimestamp(request.NextAttemptAt);

        await using SqliteCommand retireCommand = connection.CreateCommand();
        retireCommand.Transaction = transaction;
        retireCommand.CommandText =
            $"""
            UPDATE index_jobs
            SET status = 'cancelled', completed_at = $created_at, lease_owner = NULL, lease_until = NULL
            WHERE root_id = $root_id AND job_type = $job_type AND dedupe_key = $dedupe_key
              AND status IN ('queued', 'running')
              AND NOT {HasPathPayload("index_jobs")}
              AND NOT (
                  file_id IS $file_id
                  AND expected_file_revision IS $file_revision
                  AND expected_policy_revision = $policy_revision
              );
            """;
        AddRequestParameters(retireCommand, request, createdAt);
        await retireCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            INSERT INTO index_jobs (
                root_id, file_id, job_type, dedupe_key, status, priority, created_at, next_attempt_at,
                expected_file_revision, expected_policy_revision
            )
            SELECT $root_id, $file_id, $job_type, $dedupe_key, 'queued', $priority, $created_at, $next_attempt_at,
                   $file_revision, $policy_revision
            FROM index_roots AS r
            WHERE r.id = $root_id
              AND r.enabled = 1
              AND (r.status IN ({ClaimableRootStatuses})
                   OR ($root_reconciliation AND r.status = 'error' AND $job_type = 'reconcile' AND $file_id IS NULL))
              AND (r.cache_state <> 'pending' OR $root_reconciliation)
              AND r.policy_revision = $policy_revision
              AND (
                  $file_id IS NULL
                  OR r.cache_state = 'current' AND EXISTS (
                      SELECT 1 FROM file_entries AS f
                      WHERE f.id = $file_id AND f.root_id = r.id
                        AND f.revision = $file_revision AND f.is_deleted = 0 AND f.entry_type = 'file'
                        AND f.last_seen_generation >= r.visible_generation_floor
                        AND f.indexing_status <> 'excluded'
                        AND NOT {SqliteExclusionPolicy.Matches("f.root_id", "f.path_key")}
                  )
              )
            ON CONFLICT(root_id, job_type, dedupe_key) WHERE status IN ('queued', 'running')
            DO UPDATE SET priority = MAX(index_jobs.priority, excluded.priority)
            WHERE NOT {HasPathPayload("index_jobs")}
            RETURNING id, status;
            """;
        AddRequestParameters(command, request, createdAt);
        command.Parameters.AddWithValue("$root_reconciliation", forRootReconciliation ? 1 : 0);
        command.Parameters.AddWithValue("$priority", request.Priority);
        command.Parameters.AddWithValue("$next_attempt_at", nextAttemptAt);
        EnqueuedJob result;
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // Disposing without commit also rolls back the stale-job retirement.
                return null;
            }

            result = new(reader.GetInt64(0), reader.GetString(1) switch
            {
                "queued" => false,
                "running" => true,
                _ => throw new InvalidDataException("Enqueue returned an invalid active job state."),
            });
        }

        return result;
    }

    public async Task<IndexJob?> ClaimNextAsync(
        string leaseOwner,
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        ValidateLeaseOwner(leaseOwner);
        ValidateLeaseDuration(leaseDuration);
        string timestamp = SqliteRepositoryValues.FormatTimestamp(now);
        string leaseUntil = SqliteRepositoryValues.FormatTimestamp(now.Add(leaseDuration));
        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction();
        _ = await RecoverExpiredLeasesAsync(connection, transaction, timestamp, cancellationToken).ConfigureAwait(false);
        await CancelStaleQueuedJobsAsync(connection, transaction, timestamp, cancellationToken).ConfigureAwait(false);

        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            UPDATE index_jobs
            SET status = 'running', attempts = attempts + 1, started_at = $now, completed_at = NULL,
                lease_owner = $lease_owner, lease_until = $lease_until
            WHERE id = (
                SELECT j.id
                FROM index_jobs AS j
                WHERE j.status = 'queued' AND j.next_attempt_at <= $now
                  AND NOT {HasPathPayload("j")} AND NOT ({IsRootMarker("j")})
                  AND {ClaimableJobPredicate}
                ORDER BY j.priority DESC, j.next_attempt_at, j.created_at, j.id
                LIMIT 1
            )
            RETURNING id, root_id, file_id, job_type, dedupe_key, status, priority, attempts, created_at,
                      next_attempt_at, expected_file_revision, expected_policy_revision, lease_owner, lease_until;
            """;
        command.Parameters.AddWithValue("$now", timestamp);
        command.Parameters.AddWithValue("$lease_owner", leaseOwner);
        command.Parameters.AddWithValue("$lease_until", leaseUntil);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        IndexJob? job = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadJob(reader)
            : null;
        await reader.DisposeAsync().ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return job;
    }

    public async Task<int> RecoverExpiredLeasesAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        string timestamp = SqliteRepositoryValues.FormatTimestamp(now);
        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        await using SqliteTransaction transaction = lease.Connection.BeginTransaction();
        int recovered = await RecoverExpiredLeasesAsync(
            lease.Connection,
            transaction,
            timestamp,
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return recovered;
    }

    public async Task CompleteAsync(
        long jobId,
        string leaseOwner,
        int attemptNumber,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken = default)
    {
        ValidateJobId(jobId);
        ValidateLeaseOwner(leaseOwner);
        ValidateAttemptNumber(attemptNumber);
        string timestamp = SqliteRepositoryValues.FormatTimestamp(completedAt);
        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        await RequireLegacyJobAsync(lease.Connection, jobId, cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = lease.Connection.CreateCommand();
        command.CommandText =
            $"""
            UPDATE index_jobs
            SET status = CASE WHEN {RetainedJobPredicate} THEN 'completed' ELSE 'cancelled' END,
                completed_at = $completed_at, lease_owner = NULL, lease_until = NULL
            WHERE id = $job_id AND status = 'running' AND lease_owner = $lease_owner
              AND attempts = $attempt_number AND started_at <= $completed_at AND lease_until > $completed_at
              AND NOT {HasPathPayload("index_jobs")}
            RETURNING status;
            """;
        command.Parameters.AddWithValue("$completed_at", timestamp);
        command.Parameters.AddWithValue("$job_id", jobId);
        command.Parameters.AddWithValue("$lease_owner", leaseOwner);
        command.Parameters.AddWithValue("$attempt_number", attemptNumber);
        object? status = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        EnsureWorkerTransitionSucceeded(status);
    }

    public async Task RetryAsync(
        long jobId,
        string leaseOwner,
        int attemptNumber,
        DateTimeOffset failedAt,
        DateTimeOffset nextAttemptAt,
        string? errorMessage = null,
        CancellationToken cancellationToken = default)
    {
        ValidateJobId(jobId);
        ValidateLeaseOwner(leaseOwner);
        ValidateAttemptNumber(attemptNumber);
        SqliteRepositoryValues.ValidateErrorMessage(errorMessage);
        string failedTimestamp = SqliteRepositoryValues.FormatTimestamp(failedAt);
        string nextAttemptTimestamp = SqliteRepositoryValues.FormatTimestamp(nextAttemptAt);
        if (string.CompareOrdinal(nextAttemptTimestamp, failedTimestamp) < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(nextAttemptAt), "A retry cannot be scheduled before the failure.");
        }

        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        await RequireLegacyJobAsync(lease.Connection, jobId, cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = lease.Connection.CreateCommand();
        string canRequeue = $"attempts < $maximum_attempts AND {RetainedJobPredicate}";
        command.CommandText =
            $"""
            UPDATE index_jobs
            SET status = CASE
                    WHEN NOT {RetainedJobPredicate} THEN 'cancelled'
                    WHEN attempts < $maximum_attempts THEN 'queued'
                    ELSE 'failed'
                END,
                next_attempt_at = CASE WHEN {canRequeue} THEN $next_attempt_at ELSE next_attempt_at END,
                completed_at = CASE WHEN {canRequeue} THEN NULL ELSE $failed_at END,
                error_message = $error_message, lease_owner = NULL, lease_until = NULL
            WHERE id = $job_id AND status = 'running' AND lease_owner = $lease_owner
              AND attempts = $attempt_number AND started_at <= $failed_at AND lease_until > $failed_at
              AND NOT {HasPathPayload("index_jobs")}
            RETURNING status;
            """;
        command.Parameters.AddWithValue("$maximum_attempts", MaximumAttempts);
        command.Parameters.AddWithValue("$next_attempt_at", nextAttemptTimestamp);
        command.Parameters.AddWithValue("$failed_at", failedTimestamp);
        command.Parameters.AddWithValue("$error_message", (object?)errorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$job_id", jobId);
        command.Parameters.AddWithValue("$lease_owner", leaseOwner);
        command.Parameters.AddWithValue("$attempt_number", attemptNumber);
        object? status = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        EnsureWorkerTransitionSucceeded(status);
    }

    public async Task CancelAsync(
        long jobId,
        DateTimeOffset cancelledAt,
        CancellationToken cancellationToken = default)
    {
        ValidateJobId(jobId);
        string timestamp = SqliteRepositoryValues.FormatTimestamp(cancelledAt);
        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        await using SqliteCommand command = lease.Connection.CreateCommand();
        command.CommandText =
            """
            UPDATE index_jobs
            SET status = 'cancelled', completed_at = $cancelled_at, lease_owner = NULL, lease_until = NULL
            WHERE id = $job_id AND status IN ('queued', 'running');
            """;
        command.Parameters.AddWithValue("$cancelled_at", timestamp);
        command.Parameters.AddWithValue("$job_id", jobId);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("Only a queued or running job can be cancelled.");
        }
    }

    private static async Task<int> RecoverExpiredLeasesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string timestamp,
        CancellationToken cancellationToken)
    {
        int pathRecovered = await RecoverExpiredPathsAsync(transaction, timestamp, cancellationToken)
            .ConfigureAwait(false);
        await using SqliteCommand recoverCommand = connection.CreateCommand();
        recoverCommand.Transaction = transaction;
        recoverCommand.CommandText =
            $"""
            UPDATE index_jobs
            SET status = CASE WHEN attempts < $maximum_attempts THEN 'queued' ELSE 'failed' END,
                next_attempt_at = CASE WHEN attempts < $maximum_attempts THEN $now ELSE next_attempt_at END,
                completed_at = CASE WHEN attempts < $maximum_attempts THEN NULL ELSE $now END,
                error_message = CASE WHEN attempts < $maximum_attempts THEN error_message ELSE $lease_expired END,
                lease_owner = NULL, lease_until = NULL
            WHERE status = 'running' AND lease_until <= $now
              AND NOT {HasPathPayload("index_jobs")}
              AND {RetainedJobPredicate};
            """;
        recoverCommand.Parameters.AddWithValue("$maximum_attempts", MaximumAttempts);
        recoverCommand.Parameters.AddWithValue("$now", timestamp);
        recoverCommand.Parameters.AddWithValue("$lease_expired", LeaseExpiredError);
        int recovered = await recoverCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await using SqliteCommand cancelCommand = connection.CreateCommand();
        cancelCommand.Transaction = transaction;
        cancelCommand.CommandText =
            $"""
            UPDATE index_jobs
            SET status = 'cancelled', completed_at = $now, lease_owner = NULL, lease_until = NULL
            WHERE status = 'running' AND lease_until <= $now AND NOT {HasPathPayload("index_jobs")};
            """;
        cancelCommand.Parameters.AddWithValue("$now", timestamp);
        return pathRecovered + recovered + await cancelCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task CancelStaleQueuedJobsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string timestamp,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            UPDATE index_jobs
            SET status = 'cancelled', completed_at = $now
            WHERE status = 'queued'
              AND NOT {RetainedJobPredicate};
            """;
        command.Parameters.AddWithValue("$now", timestamp);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // Root-level scan/reconcile work stays current on error roots so bounded retries can rescan them;
    // file-specific work is never current there.
    private static string CurrentWorkPredicate(string job, string rootStatuses)
    {
        return $"""
            EXISTS (
                SELECT 1 FROM index_roots AS r
                WHERE r.id = {job}.root_id AND r.enabled = 1
                  AND (
                      r.status IN ({rootStatuses})
                      OR (r.status = 'error' AND {job}.file_id IS NULL AND {job}.job_type IN ('scan', 'reconcile')
                          AND NOT {HasPathPayload(job)})
                  )
                  AND r.policy_revision = {job}.expected_policy_revision
                  AND (r.cache_state <> 'pending' OR ({IsRootMarker(job)} AND NOT {HasPathPayload(job)}))
                  AND NOT EXISTS (
                      SELECT 1 FROM path_recheck_jobs AS path WHERE path.job_id = {job}.id
                        AND (r.cache_state <> 'current' OR r.status NOT IN ({ClaimableRootStatuses})
                             OR {SqliteExclusionPolicy.Matches("path.root_id", "path.path_key")})
                  )
                  AND (
                      {job}.file_id IS NULL
                      OR r.cache_state = 'current' AND EXISTS (
                          SELECT 1 FROM file_entries AS f
                          WHERE f.id = {job}.file_id AND f.root_id = {job}.root_id
                            AND f.revision = {job}.expected_file_revision
                            AND f.is_deleted = 0 AND f.entry_type = 'file'
                            AND f.last_seen_generation >= r.visible_generation_floor
                            AND f.indexing_status <> 'excluded'
                            AND NOT {SqliteExclusionPolicy.Matches("f.root_id", "f.path_key")}
                      )
                  )
            )
            """;
    }

    internal static string HasPathPayload(string job) =>
        $"EXISTS (SELECT 1 FROM path_recheck_jobs AS path WHERE path.job_id = {job}.id)";

    private static async Task RequireLegacyJobAsync(SqliteConnection connection, long jobId, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM path_recheck_jobs WHERE job_id = $id;";
        command.Parameters.AddWithValue("$id", jobId);
        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not null)
        {
            throw new InvalidOperationException("A path recheck must be settled through the typed job repository.");
        }
    }

    private static void AddRequestParameters(SqliteCommand command, IndexJobRequest request, string createdAt)
    {
        command.Parameters.AddWithValue("$root_id", request.RootId);
        command.Parameters.AddWithValue("$file_id", (object?)request.FileId ?? DBNull.Value);
        command.Parameters.AddWithValue("$job_type", request.JobType.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$dedupe_key", request.DedupeKey);
        command.Parameters.AddWithValue("$created_at", createdAt);
        command.Parameters.AddWithValue("$file_revision", (object?)request.ExpectedFileRevision ?? DBNull.Value);
        command.Parameters.AddWithValue("$policy_revision", request.ExpectedPolicyRevision);
    }

    private static IndexJob ReadJob(SqliteDataReader reader)
    {
        return new IndexJob(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetInt64(2),
            Enum.Parse<IndexJobType>(reader.GetString(3), ignoreCase: true),
            reader.GetString(4),
            Enum.Parse<IndexJobStatus>(reader.GetString(5), ignoreCase: true),
            reader.GetInt32(6),
            reader.GetInt32(7),
            ParseTimestamp(reader.GetString(8)),
            ParseTimestamp(reader.GetString(9)),
            reader.IsDBNull(10) ? null : reader.GetInt64(10),
            reader.GetInt64(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.IsDBNull(13) ? null : ParseTimestamp(reader.GetString(13)));
    }

    private static DateTimeOffset ParseTimestamp(string value)
    {
        return DateTimeOffset.ParseExact(
            value,
            "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    }

    private static void EnsureWorkerTransitionSucceeded(object? status)
    {
        switch (status)
        {
            case "completed" or "queued" or "failed":
                return;
            case "cancelled":
                throw new InvalidOperationException(
                    "The job's root, policy, or file revision changed while it ran; the stale job was cancelled.");
            case null:
                throw new InvalidOperationException("The job does not have a valid lease for this owner.");
            default:
                throw new InvalidOperationException("The job transition returned an unexpected status.");
        }
    }

    private static void ValidateRequest(IndexJobRequest request)
    {
        if (request.RootId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "A positive root ID is required.");
        }

        if (string.IsNullOrWhiteSpace(request.DedupeKey) || request.DedupeKey.Length > 256)
        {
            throw new ArgumentException("The deduplication key must contain between 1 and 256 characters.", nameof(request));
        }

        if (request.Priority is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Priority must be between 0 and 100.");
        }

        if (request.ExpectedPolicyRevision <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "A positive policy revision is required.");
        }

        bool fileJob = request.JobType is IndexJobType.Hash or IndexJobType.Extract;
        if (fileJob != (request.FileId is not null && request.ExpectedFileRevision is > 0)
            || (!fileJob && (request.FileId is not null || request.ExpectedFileRevision is not null)))
        {
            throw new ArgumentException("File jobs require a file ID and positive file revision only.", nameof(request));
        }
    }

    private static void ValidateLeaseOwner(string leaseOwner)
    {
        if (string.IsNullOrWhiteSpace(leaseOwner) || leaseOwner.Length > 256)
        {
            throw new ArgumentException("A lease owner between 1 and 256 characters is required.", nameof(leaseOwner));
        }
    }

    private static void ValidateLeaseDuration(TimeSpan leaseDuration)
    {
        if (leaseDuration < MinimumLeaseDuration || leaseDuration > MaximumLeaseDuration)
        {
            throw new ArgumentOutOfRangeException(
                nameof(leaseDuration),
                $"Lease duration must be at least one millisecond and at most {MaximumLeaseDuration}.");
        }
    }

    private static void ValidateJobId(long jobId)
    {
        if (jobId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(jobId));
        }
    }

    private static void ValidateAttemptNumber(int attemptNumber)
    {
        if (attemptNumber <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attemptNumber));
        }
    }
}
