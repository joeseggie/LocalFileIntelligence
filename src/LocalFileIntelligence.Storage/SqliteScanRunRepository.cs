using System.Collections.Frozen;
using System.Globalization;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

public sealed class SqliteScanRunRepository : IScanRunRepository
{
    internal const string BoundRunningRun =
        """
        scan.id = $run_id AND scan.root_id = $root_id AND scan.generation = $generation
        AND scan.status = 'running' AND scan.expected_policy_revision = $policy_revision
        AND scan.correlation_id = $correlation_id
        """;

    private readonly SqliteConnectionFactory _connectionFactory;

    public SqliteScanRunRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public async Task<ScanRun> StartAsync(
        long rootId, ScanType scanType, DateTimeOffset startedAt, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rootId);
        if (!Enum.IsDefined(scanType))
        {
            throw new ArgumentOutOfRangeException(nameof(scanType));
        }

        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        ScanRun run = await StartInTransactionAsync(connection, transaction, rootId, scanType,
            UtcTimestamp.Format(startedAt), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return run;
    }

    internal static async Task<ScanRun> StartInTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction, long rootId, ScanType scanType,
        string timestamp, CancellationToken cancellationToken)
    {
        Guid correlationId = Guid.NewGuid();
        await using SqliteCommand generationCommand = connection.CreateCommand();
        generationCommand.Transaction = transaction;
        generationCommand.CommandText =
            """
            UPDATE index_roots
            SET scan_generation = scan_generation + 1, status = 'scanning', updated_at = $started_at,
                index_revision = index_revision + 1
            WHERE id = $root_id
              AND enabled = 1
              AND status IN ('pending', 'ready', 'scanning', 'error')
              AND cache_state <> 'pending'
              AND NOT EXISTS (
                  SELECT 1 FROM scan_runs WHERE root_id = $root_id AND status = 'running'
              )
            RETURNING scan_generation, policy_revision;
            """;
        generationCommand.Parameters.AddWithValue("$root_id", rootId);
        generationCommand.Parameters.AddWithValue("$started_at", timestamp);
        await using SqliteDataReader generationReader = await generationCommand.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!await generationReader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            await generationReader.DisposeAsync().ConfigureAwait(false);
            throw await InactiveReasonAsync(connection, transaction, rootId, cancellationToken).ConfigureAwait(false)
                == ScanTerminalReason.RootNotFound
                ? new KeyNotFoundException("The selected scan root is not registered.")
                : new InvalidOperationException("The root is unavailable or already has an active scan.");
        }

        long generation = generationReader.GetInt64(0);
        long policyRevision = generationReader.GetInt64(1);
        await generationReader.DisposeAsync().ConfigureAwait(false);

        await using SqliteCommand insertCommand = connection.CreateCommand();
        insertCommand.Transaction = transaction;
        insertCommand.CommandText =
            """
            INSERT INTO scan_runs (root_id, generation, scan_type, status, started_at, expected_policy_revision, correlation_id)
            VALUES ($root_id, $generation, $scan_type, 'running', $started_at, $policy_revision, $correlation_id)
            RETURNING id;
            """;
        insertCommand.Parameters.AddWithValue("$root_id", rootId);
        insertCommand.Parameters.AddWithValue("$generation", generation);
        insertCommand.Parameters.AddWithValue("$scan_type", scanType.ToString().ToLowerInvariant());
        insertCommand.Parameters.AddWithValue("$started_at", timestamp);
        insertCommand.Parameters.AddWithValue("$policy_revision", policyRevision);
        insertCommand.Parameters.AddWithValue("$correlation_id", correlationId.ToString("D"));
        long id = Convert.ToInt64(
            await insertCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The scan run was not inserted."),
            CultureInfo.InvariantCulture);

        return new ScanRun(id, rootId, generation, policyRevision, correlationId);
    }

    public async Task<ScanCheckpointOutcome> RecordGapsAsync(
        ScanRun run, IReadOnlyDictionary<RootEnumerationGap, long> gaps, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(gaps);
        try
        {
            await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
                .ConfigureAwait(false);
            SqliteConnection connection = lease.Connection;
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            if (await ReadRunningAsync(connection, transaction, run, cancellationToken).ConfigureAwait(false) is null)
            {
                return ScanCheckpointOutcome.Stale;
            }

            await ApplyGapsAsync(connection, transaction, run.Id, gaps, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return ScanCheckpointOutcome.Recorded;
        }
        catch (SqliteException error)
        {
            throw new ScanRunWriteException(error);
        }
    }

    public Task<ScanFinishResult> FinishAsync(
        ScanRun run, ScanTerminalReason reason, DateTimeOffset completedAt,
        IReadOnlyDictionary<RootEnumerationGap, long>? gaps = null, CancellationToken cancellationToken = default,
        ScanFinishEvidence? evidence = null)
    {
        _ = ScanDiagnostics.Describe(reason);
        if (evidence is ScanFinishEvidence.BindingLoss binding
                && (binding.Proof.Reason != reason || binding.Proof.Root.Id != run.RootId
                    || binding.Proof.Root.PolicyRevision != run.ExpectedPolicyRevision || binding.Proof.Root.ScanGeneration != run.Generation)
            || evidence is ScanFinishEvidence.ExpectedCoverage && (reason != ScanTerminalReason.CoverageGaps
                || gaps is null || !ScanHealthClassifier.HasOnlyExpectedGaps(gaps)))
        {
            throw new ArgumentException("The terminal evidence does not match the scan.", nameof(evidence));
        }

        return FinishCoreAsync(run, completedAt, reason, firstObservations: null, gaps, evidence, cancellationToken);
    }

    public Task<ScanFinishResult> CompleteAsync(
        ScanCompletionEvidence evidence, DateTimeOffset completedAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        return FinishCoreAsync(evidence.Run, completedAt, reason: null, evidence.FirstObservations,
            gaps: null, evidence: null, cancellationToken);
    }

    private async Task<ScanFinishResult> FinishCoreAsync(
        ScanRun run, DateTimeOffset completedAt, ScanTerminalReason? reason, long? firstObservations,
        IReadOnlyDictionary<RootEnumerationGap, long>? gaps, ScanFinishEvidence? evidence, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        string timestamp = UtcTimestamp.Format(completedAt);
        try
        {
            await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
                .ConfigureAwait(false);
            SqliteConnection connection = lease.Connection;
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            RunningScan? current = await ReadRunningAsync(connection, transaction, run, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return new(null, await InactiveReasonAsync(connection, transaction, run.RootId, cancellationToken)
                    .ConfigureAwait(false));
            }

            if (string.CompareOrdinal(current.StartedAt, timestamp) > 0)
            {
                throw new ScanClockRegressionException();
            }
            if (reason == ScanTerminalReason.RootNotFound)
            {
                throw new InvalidOperationException("A registered root cannot finish as an absent registration.");
            }

            bool reopen = false;
            if (firstObservations is { } count)
            {
                reason = GetCompletionRejection(current, count);
                if (reason is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await SweepUnseenAsync(connection, transaction, run, timestamp, cancellationToken).ConfigureAwait(false);
                    reopen = current.CacheCanReopen;
                }
            }
            else if (gaps is not null)
            {
                await ApplyGapsAsync(connection, transaction, run.Id, gaps, cancellationToken).ConfigureAwait(false);
                if (evidence is ScanFinishEvidence.ExpectedCoverage coverage && current.CacheCanReopen
                    && current.RootCurrent && current.PolicyCurrent)
                {
                    if (!await CoveredProgressMatchesAsync(connection, transaction, run, gaps, coverage, cancellationToken)
                        .ConfigureAwait(false))
                    {
                        reason = ScanTerminalReason.ProgressMismatch;
                    }
                    else
                    {
                        reopen = true;
                    }
                }
            }

            ScanStatus status = await WriteTerminalStateAsync(connection, transaction, run.Id, run.RootId, run.Generation,
                timestamp, reason, cancellationToken).ConfigureAwait(false);
            if (reopen)
            {
                await SqliteRootCache.ReopenAsync(transaction, run, cancellationToken).ConfigureAwait(false);
            }
            else if (evidence is ScanFinishEvidence.BindingLoss binding && current.RootCurrent && current.PolicyCurrent
                && !await SqliteRootCache.FenceAsync(transaction, binding.Proof, timestamp, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The scan could not fence the root cache.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new(status, reason);
        }
        catch (SqliteException error)
        {
            throw new ScanRunWriteException(error, reason);
        }
    }

    public async Task<ScanRunSnapshot?> GetLatestAsync(long rootId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rootId);
        await using SqliteConnectionLease lease = await _connectionFactory.OpenReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        return await ReadLatestAsync(connection, transaction, rootId, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<ScanRunSnapshot?> ReadLatestAsync(
        SqliteConnection connection, SqliteTransaction transaction, long rootId, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT id, generation, scan_type, status, started_at, completed_at, files_discovered, files_processed,
                   files_failed, expected_policy_revision, correlation_id, verified_end, reason_code, error_message IS NOT NULL
            FROM scan_runs WHERE root_id = $root_id ORDER BY generation DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$root_id", rootId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        ScanTerminalReason? reason = reader.IsDBNull(12)
            ? reader.GetBoolean(13) ? ScanTerminalReason.Legacy : null
            : ScanDiagnostics.ParseTerminalCode(reader.GetString(12))
                ?? throw new InvalidDataException("The scan contains an unknown terminal code.");
        ScanType type = ParseScanType(reader.GetString(2));
        bool verifiedEnd = reader.GetInt64(11) switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("The scan contains an invalid verified-end marker."),
        };
        ScanRunSnapshot snapshot = new(reader.GetInt64(0), rootId, reader.GetInt64(1),
            type, ParseScanStatus(reader.GetString(3)), UtcTimestamp.Parse(reader.GetString(4)),
            reader.IsDBNull(5) ? null : UtcTimestamp.Parse(reader.GetString(5)),
            new ScanProgress(reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8)),
            reader.IsDBNull(9) ? null : reader.GetInt64(9),
            reader.IsDBNull(10) ? null : ParseCorrelationId(reader.GetString(10)),
            verifiedEnd, reason, GapCounts: null);
        await reader.DisposeAsync().ConfigureAwait(false);

        return snapshot.ExpectedPolicyRevision is null || snapshot.CorrelationId is null ? snapshot : snapshot with
        {
            GapCounts = await ReadGapsAsync(connection, transaction, snapshot.Id, cancellationToken).ConfigureAwait(false),
        };
    }

    internal static ScanType ParseScanType(string type) => type switch
    {
        "initial" => ScanType.Initial,
        "manual" => ScanType.Manual,
        "reconciliation" => ScanType.Reconciliation,
        _ => throw new InvalidDataException("The scan contains an unknown type."),
    };

    internal static ScanStatus ParseScanStatus(string status) => status switch
    {
        "running" => ScanStatus.Running,
        "completed" => ScanStatus.Completed,
        "incomplete" => ScanStatus.Incomplete,
        "cancelled" => ScanStatus.Cancelled,
        "failed" => ScanStatus.Failed,
        _ => throw new InvalidDataException("The scan contains an unknown status."),
    };

    public async Task<bool> RecoverInterruptedAsync(
        long rootId, DateTimeOffset recoveredAt, CancellationToken cancellationToken = default)
    {
        ScanRecoveryOutcome outcome = await TryRecoverInterruptedAsync(rootId, recoveredAt, cancellationToken)
            .ConfigureAwait(false);
        return outcome switch
        {
            ScanRecoveryOutcome.NoRunningScan => false,
            ScanRecoveryOutcome.Recovered => true,
            _ => throw new InvalidOperationException("The recovery time precedes the running scan's start."),
        };
    }

    public async Task<ScanRecoveryOutcome> TryRecoverInterruptedAsync(
        long rootId, DateTimeOffset recoveredAt, CancellationToken cancellationToken = default)
    {
        try
        {
            return await RecoverCoreAsync(rootId, recoveredAt, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException error)
        {
            throw new ScanRunWriteException(error, ScanTerminalReason.Interrupted);
        }
    }

    private async Task<ScanRecoveryOutcome> RecoverCoreAsync(
        long rootId, DateTimeOffset recoveredAt, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rootId);
        string timestamp = UtcTimestamp.Format(recoveredAt);
        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT id, generation, started_at FROM scan_runs WHERE root_id = $root_id AND status = 'running' LIMIT 2;";
        command.Parameters.AddWithValue("$root_id", rootId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return ScanRecoveryOutcome.NoRunningScan;
        }

        long id = reader.GetInt64(0);
        long generation = reader.GetInt64(1);
        DateTimeOffset startedAt = UtcTimestamp.Parse(reader.GetString(2));
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("More than one scan is running for the root.");
        }

        if (startedAt > recoveredAt)
        {
            return ScanRecoveryOutcome.DeferredClockSkew;
        }

        await reader.DisposeAsync().ConfigureAwait(false);
        await WriteTerminalStateAsync(connection, transaction, id, rootId, generation, timestamp,
            ScanTerminalReason.Interrupted, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ScanRecoveryOutcome.Recovered;
    }

    internal static void AddRunParameters(SqliteCommand command, ScanRun run)
    {
        command.Parameters.AddWithValue("$run_id", run.Id);
        command.Parameters.AddWithValue("$root_id", run.RootId);
        command.Parameters.AddWithValue("$generation", run.Generation);
        command.Parameters.AddWithValue("$policy_revision", run.ExpectedPolicyRevision);
        command.Parameters.AddWithValue("$correlation_id", run.CorrelationId.ToString("D"));
    }

    private static async Task<RunningScan?> ReadRunningAsync(
        SqliteConnection connection, SqliteTransaction transaction, ScanRun run, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            SELECT scan.started_at, scan.files_discovered, scan.files_processed, scan.files_failed,
                   root.enabled = 1 AND root.status = 'scanning' AND root.scan_generation = scan.generation
                       AND root.cache_state <> 'pending',
                   root.policy_revision = scan.expected_policy_revision,
                   EXISTS (SELECT 1 FROM scan_run_gaps AS gap WHERE gap.scan_run_id = scan.id),
                   CASE WHEN root.cache_state = 'invalidated' AND root.cache_fence_generation < scan.generation THEN 1 ELSE 0 END
            FROM scan_runs AS scan JOIN index_roots AS root ON root.id = scan.root_id
            WHERE {BoundRunningRun};
            """;
        AddRunParameters(command, run);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new(reader.GetString(0), new(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)),
                reader.GetBoolean(4), reader.GetBoolean(5), reader.GetBoolean(6), reader.GetBoolean(7))
            : null;
    }

    private static async Task<ScanTerminalReason> InactiveReasonAsync(
        SqliteConnection connection, SqliteTransaction transaction, long rootId, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM index_roots WHERE id = $root_id;";
        command.Parameters.AddWithValue("$root_id", rootId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null
            ? ScanTerminalReason.RootNotFound : ScanTerminalReason.ScanContextStale;
    }

    private static async Task ApplyGapsAsync(
        SqliteConnection connection, SqliteTransaction transaction, long id,
        IReadOnlyDictionary<RootEnumerationGap, long> gaps, CancellationToken cancellationToken)
    {
        if (gaps.Count == 0)
        {
            return;
        }

        await using SqliteCommand total = connection.CreateCommand();
        total.Transaction = transaction;
        total.CommandText = "SELECT COALESCE(SUM(gap_count), 0) FROM scan_run_gaps WHERE scan_run_id = $id;";
        total.Parameters.AddWithValue("$id", id);
        long before = Convert.ToInt64(await total.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);

        await using SqliteCommand upsert = connection.CreateCommand();
        upsert.Transaction = transaction;
        upsert.CommandText =
            """
            INSERT INTO scan_run_gaps (scan_run_id, reason_code, gap_count) VALUES ($id, $reason, $count)
            ON CONFLICT(scan_run_id, reason_code) DO UPDATE SET gap_count = excluded.gap_count
            WHERE scan_run_gaps.gap_count < excluded.gap_count;
            """;
        upsert.Parameters.AddWithValue("$id", id);
        SqliteParameter code = upsert.Parameters.Add("$reason", SqliteType.Text);
        SqliteParameter count = upsert.Parameters.Add("$count", SqliteType.Integer);
        foreach (var (gap, occurrences) in gaps)
        {
            if (occurrences <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(gaps), "Gap counts must be positive.");
            }

            code.Value = ScanDiagnostics.GapCode(gap);
            count.Value = occurrences;
            await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        long after = Convert.ToInt64(await total.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        if (after > before)
        {
            await AddProgressAsync(connection, transaction, id, processed: 0, failed: after - before, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    internal static async Task AddProgressAsync(
        SqliteConnection connection, SqliteTransaction transaction, long id, long processed, long failed,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE scan_runs
            SET files_discovered = files_discovered + $processed + $failed,
                files_processed = files_processed + $processed, files_failed = files_failed + $failed
            WHERE id = $id AND status = 'running';
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$processed", processed);
        command.Parameters.AddWithValue("$failed", failed);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("The running scan's progress could not be updated.");
        }
    }

    internal static async Task<FrozenDictionary<RootEnumerationGap, long>> ReadGapsAsync(
        SqliteConnection connection, SqliteTransaction transaction, long id, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT reason_code, gap_count FROM scan_run_gaps WHERE scan_run_id = $id;";
        command.Parameters.AddWithValue("$id", id);
        Dictionary<RootEnumerationGap, long> gaps = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            RootEnumerationGap gap = ScanDiagnostics.ParseGapCode(reader.GetString(0))
                ?? throw new InvalidDataException("The scan contains an unknown gap code.");
            long count = reader.GetInt64(1);
            if (count <= 0)
            {
                throw new InvalidDataException("The scan contains an invalid gap count.");
            }

            gaps.Add(gap, count);
        }

        return gaps.ToFrozenDictionary();
    }

    private static async Task SweepUnseenAsync(
        SqliteConnection connection, SqliteTransaction transaction, ScanRun run, string timestamp,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            UPDATE file_entries AS f
            SET {SqliteFileEntryRepository.TombstoneAssignments}
            WHERE f.root_id = $root_id
              AND f.is_deleted = 0
              AND f.indexing_status <> 'excluded'
              AND f.last_seen_generation < $generation
              AND NOT {SqliteExclusionPolicy.Matches("f.root_id", "f.path_key")};
            """;
        command.Parameters.AddWithValue("$deleted_at", timestamp);
        command.Parameters.AddWithValue("$root_id", run.RootId);
        command.Parameters.AddWithValue("$generation", run.Generation);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ScanStatus> WriteTerminalStateAsync(
        SqliteConnection connection, SqliteTransaction transaction, long id, long rootId, long generation,
        string timestamp, ScanTerminalReason? reason, CancellationToken cancellationToken)
    {
        ScanTermination? termination = reason is { } value ? ScanDiagnostics.Describe(value) : null;
        ScanStatus status = termination?.Status ?? ScanStatus.Completed;
        string statusText = status.ToString().ToLowerInvariant();
        object reasonCode = (object?)termination?.Code ?? DBNull.Value;
        await using SqliteCommand finish = connection.CreateCommand();
        finish.Transaction = transaction;
        finish.CommandText =
            """
            UPDATE scan_runs
            SET status = $status, completed_at = $completed_at, reason_code = $reason, verified_end = $verified_end
            WHERE id = $id AND status = 'running';
            """;
        finish.Parameters.AddWithValue("$id", id);
        finish.Parameters.AddWithValue("$status", statusText);
        finish.Parameters.AddWithValue("$completed_at", timestamp);
        finish.Parameters.AddWithValue("$reason", reasonCode);
        finish.Parameters.AddWithValue("$verified_end", status == ScanStatus.Completed);
        if (await finish.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("The running scan could not be closed.");
        }

        string? rootStatus = termination?.RootEffect switch
        {
            null => "ready",
            ScanRootEffect.Pending => "pending",
            ScanRootEffect.Error => "error",
            ScanRootEffect.ReadyOrPending => null,
            _ => throw new InvalidOperationException("The persisted scan has no root transition."),
        };
        await using SqliteCommand root = connection.CreateCommand();
        root.Transaction = transaction;
        root.CommandText =
            """
            UPDATE index_roots
            SET status = COALESCE($root_status, CASE WHEN last_scan_at IS NULL THEN 'pending' ELSE 'ready' END),
                updated_at = $completed_at,
                last_scan_at = CASE WHEN $completed THEN $completed_at ELSE last_scan_at END,
                last_error = $reason, index_revision = index_revision + 1
            WHERE id = $root_id AND enabled = 1 AND status = 'scanning' AND scan_generation = $generation;
            """;
        root.Parameters.AddWithValue("$root_id", rootId);
        root.Parameters.AddWithValue("$generation", generation);
        root.Parameters.AddWithValue("$root_status", (object?)rootStatus ?? DBNull.Value);
        root.Parameters.AddWithValue("$completed_at", timestamp);
        root.Parameters.AddWithValue("$completed", status == ScanStatus.Completed);
        root.Parameters.AddWithValue("$reason", reasonCode);
        if (await root.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1 && status == ScanStatus.Completed)
        {
            throw new InvalidOperationException("The scanned root could not be updated.");
        }

        return status;
    }

    private static ScanTerminalReason? GetCompletionRejection(RunningScan scan, long firstObservations)
    {
        if (!scan.RootCurrent)
        {
            return ScanTerminalReason.ScanContextStale;
        }

        if (!scan.PolicyCurrent)
        {
            return ScanTerminalReason.PolicyChanged;
        }

        return scan.HasGaps || scan.Progress.FilesFailed != 0
            || scan.Progress.FilesDiscovered != firstObservations || scan.Progress.FilesProcessed != firstObservations
            ? ScanTerminalReason.ProgressMismatch : null;
    }

    private static async Task<bool> CoveredProgressMatchesAsync(SqliteConnection connection, SqliteTransaction transaction,
        ScanRun run, IReadOnlyDictionary<RootEnumerationGap, long> gaps, ScanFinishEvidence.ExpectedCoverage evidence,
        CancellationToken token)
    {
        RunningScan? scan = await ReadRunningAsync(connection, transaction, run, token).ConfigureAwait(false);
        long missed = gaps.Values.Sum();
        if (scan is not { RootCurrent: true, PolicyCurrent: true, HasGaps: true, CacheCanReopen: true }
            || scan.Progress.FilesProcessed != evidence.FirstObservations || scan.Progress.FilesFailed != missed
            || scan.Progress.FilesDiscovered != checked(evidence.FirstObservations + missed))
        {
            return false;
        }

        FrozenDictionary<RootEnumerationGap, long> recorded = await ReadGapsAsync(connection, transaction, run.Id, token)
            .ConfigureAwait(false);
        return recorded.Count == gaps.Count && recorded.All(pair => gaps.TryGetValue(pair.Key, out long count) && pair.Value == count);
    }

    internal static Guid ParseCorrelationId(string value)
    {
        if (!Guid.TryParseExact(value, "D", out Guid id) || id == Guid.Empty || id.ToString("D") != value)
        {
            throw new InvalidDataException("The scan correlation ID is not a canonical UUID.");
        }

        return id;
    }

    private sealed record RunningScan(
        string StartedAt, ScanProgress Progress, bool RootCurrent, bool PolicyCurrent, bool HasGaps, bool CacheCanReopen);
}
