using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

public sealed partial class SqliteIndexJobRepository
{
    private const int RootPriority = 50;
    internal const string RootSuccess = "reconcile_completed";
    internal const string RootLimitedCoverage = "reconcile_coverage_only";
    internal const string RootFailurePrefix = "reconcile_failed:";
    // The marker and outcome predicates must match the partial index in migration 0009.
    private const string RootPacingPredicate =
        $"""
        (j.status = 'failed' AND j.error_message GLOB '{RootFailurePrefix}*'
            OR j.status = 'completed' AND j.error_message IN ('{RootSuccess}', '{RootLimitedCoverage}'))
        """;
    private const string UnavailableFloor =
        $"""
        j.error_message IN ('{RootFailurePrefix}probe_unavailable',
            '{RootFailurePrefix}root_missing', '{RootFailurePrefix}volume_unavailable')
        """;
    private static readonly string RootPacingWhere =
        $"""
        j.root_id = $root AND j.expected_policy_revision = $policy
        AND {IsRootMarker("j")} AND NOT {HasPathPayload("j")}
        AND {RootPacingPredicate}
        """;
    internal static readonly string RootWorkQuery =
        $"""
        SELECT r.policy_revision, s.generation, s.completed_at, s.status, j.id, j.status,
               j.attempts, j.next_attempt_at, s.expected_policy_revision
        FROM index_roots r
        LEFT JOIN scan_runs s ON s.id = (
            SELECT id FROM scan_runs WHERE root_id = r.id ORDER BY generation DESC LIMIT 1
        )
        LEFT JOIN index_jobs j INDEXED BY jobs_active_dedupe ON j.root_id = r.id AND j.status IN ('queued', 'running')
            AND {IsRootMarker("j")} AND NOT {HasPathPayload("j")} AND j.expected_policy_revision = r.policy_revision
        WHERE r.id = $root AND r.enabled = 1 AND r.cache_state <> 'pending'
          AND r.status IN ('pending', 'ready', 'scanning', 'error');
        """;
    internal static readonly string RootPacingQuery =
        $"""
        SELECT MAX(CASE WHEN NOT ({UnavailableFloor}) THEN j.next_attempt_at END),
               MAX(CASE WHEN ({UnavailableFloor}) THEN j.next_attempt_at END)
        FROM index_jobs j INDEXED BY jobs_root_pacing
        WHERE {RootPacingWhere} AND j.next_attempt_at > $now;
        """;
    internal static readonly string ResetRootPacingQuery =
        $"""
        UPDATE index_jobs AS j INDEXED BY jobs_root_pacing
        SET error_message = 'prior:' || error_message
        WHERE {RootPacingWhere} AND EXISTS (
            SELECT 1 FROM scan_runs s JOIN index_roots r ON r.id = s.root_id
            WHERE s.id = $scan AND s.root_id = $root AND s.generation = $generation
              AND s.expected_policy_revision = $policy AND s.verified_end = 1 AND s.status = 'completed'
              AND r.scan_generation = s.generation AND r.policy_revision = $policy
        );
        """;

    internal static string IsRootMarker(string alias) =>
        $"""
        {alias}.job_type = 'reconcile' AND {alias}.dedupe_key = '{IRootReconciliationScheduler.DedupeKey}'
        AND {alias}.file_id IS NULL AND {alias}.expected_file_revision IS NULL
        """;

    internal static async Task<bool> HasActiveMarkerAsync(
        SqliteTransaction tx, IndexRoot root, CancellationToken token)
    {
        await using SqliteCommand command = PathCommand(tx,
            $"""
            SELECT 1 FROM index_jobs j
            WHERE j.root_id = $root AND j.status IN ('queued', 'running')
              AND {IsRootMarker("j")} AND NOT {HasPathPayload("j")} AND j.expected_policy_revision = $policy;
            """, ("$root", root.Id), ("$policy", root.PolicyRevision));
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not null;
    }

    internal static async Task QueueOwnerMarkerAsync(
        SqliteTransaction tx, IndexRoot root, DateTimeOffset now, CancellationToken token)
    {
        SqliteConnection connection = tx.Connection ?? throw new InvalidOperationException("The writer is not open.");
        if (await EnqueueCoreAsync(connection, tx, new(root.Id, null, IndexJobType.Reconcile,
                IRootReconciliationScheduler.DedupeKey, RootPriority, now, now, null, root.PolicyRevision),
                forRootReconciliation: true, token).ConfigureAwait(false) is not { IsRunning: false })
        {
            throw new InvalidOperationException("The verified root marker could not be admitted.");
        }
    }

    public async Task<IReadOnlyList<RootReconciliationState>> ReadRootWorkAsync(
        IReadOnlyCollection<long> eligibleRoots, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eligibleRoots);
        if (eligibleRoots.Count > IndexingConfiguration.MaximumSelectedFolders)
        {
            throw new ArgumentException("Too many roots for reconciliation.", nameof(eligibleRoots));
        }

        if (eligibleRoots.Count == 0)
        {
            return [];
        }

        await using SqliteConnectionLease reader = await _connectionFactory.OpenReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        await using SqliteTransaction tx = reader.Connection.BeginTransaction(deferred: true);
        string now = UtcTimestamp.Format(_clock.GetUtcNow());
        List<RootReconciliationState> result = new(eligibleRoots.Count);
        foreach (long id in eligibleRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await ReadRootWorkAsync(tx, id, now, cancellationToken).ConfigureAwait(false) is { } state)
            {
                result.Add(state);
            }
        }

        return result;
    }

    public async Task<bool> TryEnqueuePeriodicAsync(
        RootReconciliationState state, DateTimeOffset dueAt, CancellationToken cancellationToken)
    {
        await using SqliteConnectionLease writer = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        await using SqliteTransaction tx = writer.Connection.BeginTransaction(deferred: false);
        DateTimeOffset now = _clock.GetUtcNow();
        RootReconciliationState? current = await ReadRootWorkAsync(tx, state.RootId, UtcTimestamp.Format(now), cancellationToken)
            .ConfigureAwait(false);
        if (current is not { Blocked: false, Marker: null } || current.PolicyRevision != state.PolicyRevision
            || current.Generation != state.Generation)
        {
            return false;
        }

        EnqueuedJob? added = await EnqueueCoreAsync(writer.Connection, tx, new(state.RootId, null, IndexJobType.Reconcile,
            IRootReconciliationScheduler.DedupeKey, RootPriority, now, dueAt > now ? now : dueAt, null, state.PolicyRevision),
            forRootReconciliation: true, cancellationToken).ConfigureAwait(false);
        if (added is not { IsRunning: false })
        {
            return false;
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<ScanRun?> TryStartRootScanAsync(RootMarker marker, bool expedite, CancellationToken cancellationToken)
    {
        await using SqliteConnectionLease writer = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        await using SqliteTransaction tx = writer.Connection.BeginTransaction(deferred: false);
        DateTimeOffset instant = _clock.GetUtcNow();
        string now = UtcTimestamp.Format(instant);
        if (!await CanTakeRootMarkerAsync(tx, marker, expedite, instant, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await using SqliteCommand consume = PathCommand(tx,
            """
            UPDATE index_jobs
            SET status = 'completed', attempts = attempts + 1, started_at = $now, completed_at = $now, error_message = NULL
            WHERE id = $job AND status = 'queued';
            """, ("$now", now), ("$job", marker.Id));
        await RequirePathTransitionAsync(consume, cancellationToken).ConfigureAwait(false);

        IndexRoot root = await SqliteIndexRootRepository.GetByIdAsync(writer.Connection, tx, marker.RootId, cancellationToken)
            .ConfigureAwait(false) ?? throw new InvalidOperationException("The reconciliation root disappeared during dispatch.");
        ScanRun run = await SqliteScanRunRepository.StartInTransactionAsync(writer.Connection, tx, marker.RootId,
            root.LastScanAt is null ? ScanType.Initial : ScanType.Reconciliation, now, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return run;
    }

    public async Task<bool> RecordRootOutcomeAsync(
        RootMarker marker, ScanRun? run, bool expedite, RootMarkerOutcome outcome, CancellationToken cancellationToken)
    {
        await using SqliteConnectionLease writer = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        await using SqliteTransaction tx = writer.Connection.BeginTransaction(deferred: false);
        DateTimeOffset instant = _clock.GetUtcNow();
        string now = UtcTimestamp.Format(instant);
        if (run is null && !await CanTakeRootMarkerAsync(tx, marker, expedite, instant, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (outcome.BindingLoss is { } loss
            && (run is not null || loss.Root.Id != marker.RootId || loss.Root.PolicyRevision != marker.PolicyRevision
                || outcome.ProbeFailure != (loss.Kind == RootBindingLossKind.Missing
                    ? RootProbeFailure.Unavailable : RootProbeFailure.Unverified)
                || outcome.Disposition is not (RootMarkerDisposition.Failed or RootMarkerDisposition.RetryScheduled)))
        {
            throw new ArgumentException("The binding loss does not match the root probe outcome.", nameof(outcome));
        }

        DateTimeOffset finishedAt = instant;
        if (run is { } finished)
        {
            await using SqliteCommand time = PathCommand(tx,
                """
                SELECT s.completed_at FROM scan_runs s JOIN index_jobs j ON j.id = $job AND j.started_at = s.started_at
                WHERE s.id = $scan AND s.root_id = $root AND s.generation = $generation
                  AND s.expected_policy_revision = $policy AND s.correlation_id = $correlation AND s.status <> 'running';
                """, ("$job", marker.Id), ("$scan", finished.Id), ("$root", marker.RootId), ("$generation", finished.Generation),
                ("$policy", marker.PolicyRevision), ("$correlation", finished.CorrelationId.ToString("D")));
            if (await time.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string completed)
            {
                return false;
            }

            finishedAt = UtcTimestamp.Parse(completed);
        }

        int charged = checked(marker.Attempts + 1);
        (string status, TimeSpan delay, string code) = outcome.Disposition switch
        {
            RootMarkerDisposition.Completed => ("completed", TimeSpan.FromSeconds(30), RootSuccess),
            RootMarkerDisposition.CoverageOnly => ("completed", TimeSpan.FromMinutes(30), RootLimitedCoverage),
            RootMarkerDisposition.RetryScheduled when charged < MaximumAttempts =>
                (run is null ? "queued" : "completed", TimeSpan.FromSeconds(charged * 30), outcome.ReasonCode),
            RootMarkerDisposition.Failed => ("failed", TimeSpan.FromMinutes(30), RootFailurePrefix + outcome.ReasonCode),
            RootMarkerDisposition.Superseded or RootMarkerDisposition.Stopped => ("completed", TimeSpan.Zero, outcome.ReasonCode),
            _ => throw new InvalidOperationException("The reconciliation disposition is invalid for this attempt."),
        };

        if (outcome.Disposition == RootMarkerDisposition.Completed && run is { } verified)
        {
            await ResetRootPacingAsync(tx, verified, cancellationToken).ConfigureAwait(false);
        }

        bool retry = outcome.Disposition == RootMarkerDisposition.RetryScheduled;
        string completedAt = UtcTimestamp.Format(finishedAt);
        string due = UtcTimestamp.Format(finishedAt + delay);
        await using SqliteCommand update = PathCommand(tx,
            $"""
            UPDATE index_jobs AS j
            SET status = $status, attempts = $charged, started_at = COALESCE(started_at, $now),
                completed_at = CASE WHEN $status = 'queued' THEN NULL ELSE $finished_at END,
                next_attempt_at = $due, error_message = $code
            WHERE id = $job AND root_id = $root AND expected_policy_revision = $policy
              AND status = $previous_status AND attempts = $previous_attempts
              AND {IsRootMarker("j")} AND NOT {HasPathPayload("j")}
              AND ($previous_status = 'queued' OR error_message IS NULL);
            """, ("$status", status), ("$charged", charged), ("$now", now), ("$due", due), ("$code", code),
            ("$job", marker.Id), ("$root", marker.RootId), ("$policy", marker.PolicyRevision),
            ("$finished_at", completedAt),
            ("$previous_status", run is null ? "queued" : "completed"),
            ("$previous_attempts", run is null ? marker.Attempts : charged));
        if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            return false;
        }

        if (retry && run is not null)
        {
            EnqueuedJob? successor = await EnqueueCoreAsync(writer.Connection, tx, new(
                marker.RootId, null, IndexJobType.Reconcile, IRootReconciliationScheduler.DedupeKey, RootPriority,
                instant, finishedAt + delay, null, marker.PolicyRevision), forRootReconciliation: true, cancellationToken)
                .ConfigureAwait(false);
            if (successor is not { IsRunning: false })
            {
                return false;
            }

            await using SqliteCommand pace = PathCommand(tx,
                """
                UPDATE index_jobs SET attempts = MAX(attempts, $charged), next_attempt_at = MAX(next_attempt_at, $due),
                    error_message = $code
                WHERE id = $job AND status = 'queued';
                """, ("$charged", charged), ("$due", due), ("$code", code), ("$job", successor.Value.Id));
            await RequirePathTransitionAsync(pace, cancellationToken).ConfigureAwait(false);
        }

        if (outcome.BindingLoss is { } binding
            && !await SqliteRootCache.FenceAsync(tx, binding, now, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task ResetRootPacingAsync(ScanRun verifiedRun, CancellationToken cancellationToken)
    {
        await using SqliteConnectionLease writer = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        await using SqliteTransaction tx = writer.Connection.BeginTransaction(deferred: false);
        await ResetRootPacingAsync(tx, verifiedRun, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ResetRootPacingAsync(
        SqliteTransaction tx, ScanRun run, CancellationToken cancellationToken)
    {
        // The serial dispatcher (or startup) retires prior outcomes before another attempt can settle.
        // Include expired floors so a later UTC rollback cannot revive them.
        await using SqliteCommand reset = PathCommand(tx, ResetRootPacingQuery,
            ("$scan", run.Id), ("$generation", run.Generation),
            ("$root", run.RootId), ("$policy", run.ExpectedPolicyRevision));
        await reset.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> CanTakeRootMarkerAsync(
        SqliteTransaction tx, RootMarker marker, bool expedite, DateTimeOffset now, CancellationToken token)
    {
        RootReconciliationState? state = await ReadRootWorkAsync(tx, marker.RootId, UtcTimestamp.Format(now), token)
            .ConfigureAwait(false);
        return state is { Blocked: false } && state.Marker == marker && marker.Attempts < MaximumAttempts
            && state.Pacing.DueAt(marker, expedite) <= now;
    }

    private static async Task<RootReconciliationState?> ReadRootWorkAsync(
        SqliteTransaction tx, long rootId, string now, CancellationToken token)
    {
        await using SqliteCommand select = PathCommand(tx, RootWorkQuery, ("$root", rootId));
        long policy;
        long? generation;
        long? scanPolicy;
        DateTimeOffset? finish;
        bool blocked;
        RootMarker? marker = null;
        await using (SqliteDataReader reader = await select.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
            {
                return null;
            }

            policy = reader.GetInt64(0);
            generation = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            scanPolicy = reader.IsDBNull(8) ? null : reader.GetInt64(8);
            finish = ReadOptionalTimestamp(reader, 2);
            blocked = (!reader.IsDBNull(3) && reader.GetString(3) == "running")
                || (!reader.IsDBNull(5) && reader.GetString(5) == "running");
            if (!reader.IsDBNull(4) && !blocked)
            {
                marker = new(reader.GetInt64(4), rootId, policy, reader.GetInt32(6), UtcTimestamp.Parse(reader.GetString(7)));
            }
        }

        RootMarkerPacing pacing = blocked ? default
            : await ReadRootPacingAsync(tx, rootId, policy, now, token).ConfigureAwait(false);
        return new(rootId, policy, generation, finish, blocked, marker, pacing, scanPolicy);
    }

    private static async Task<RootMarkerPacing> ReadRootPacingAsync(
        SqliteTransaction tx, long rootId, long policy, string now, CancellationToken token)
    {
        await using SqliteCommand floors = PathCommand(tx, RootPacingQuery,
            ("$root", rootId), ("$policy", policy), ("$now", now));
        await using SqliteDataReader reader = await floors.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false))
        {
            throw new InvalidDataException("The reconciliation pacing query returned no result.");
        }

        return new(ReadOptionalTimestamp(reader, 0), ReadOptionalTimestamp(reader, 1));
    }

    private static DateTimeOffset? ReadOptionalTimestamp(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : UtcTimestamp.Parse(reader.GetString(ordinal));
}
