using System.Collections.Immutable;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

/// <summary>Reads committed index state on the service's existing connection factory.</summary>
/// <param name="connectionFactory">The service-owned factory.</param>
/// <param name="checkpoint">Optional test gate after acquiring the lease and between batches.</param>
public sealed class SqliteIndexStatusReader(
    SqliteConnectionFactory connectionFactory, Func<CancellationToken, ValueTask>? checkpoint = null)
{
    private const int BatchSize = 1024;
    internal const string RunningScansSql =
        "SELECT id, root_id FROM scan_runs WHERE status = 'running' LIMIT $limit;";
    internal const string QueuedJobsSql =
        "SELECT id, root_id, lease_until FROM index_jobs WHERE status = 'queued' LIMIT $limit;";
    internal const string RunningJobsSql =
        "SELECT id, root_id, lease_until FROM index_jobs WHERE status = 'running' LIMIT $limit;";
    private static readonly string EntryCountsSql =
        $"""
        WITH batch AS MATERIALIZED (
            SELECT id, entry_type, indexing_status, is_deleted, path_key, last_seen_generation
            FROM file_entries WHERE root_id = $root_id AND id >= $start ORDER BY id LIMIT $batch_size
        ), classified AS MATERIALIZED (
            SELECT id, entry_type, CASE
                WHEN id <= 0 OR entry_type NOT IN ('file', 'directory') OR is_deleted NOT IN (0, 1)
                    OR indexing_status NOT IN ('pending', 'indexed', 'failed', 'inaccessible', 'excluded') THEN 'invalid'
                WHEN is_deleted = 0 AND indexing_status <> 'excluded' AND last_seen_generation >= $floor
                    AND NOT {SqliteExclusionPolicy.Matches("$root_id", "batch.path_key")} THEN indexing_status
                END AS state
            FROM batch
        )
        SELECT COUNT(*), COALESCE(MAX(id), 0), COUNT(*) FILTER (WHERE state = 'invalid'),
               COUNT(*) FILTER (WHERE entry_type = 'file' AND state = 'pending'),
               COUNT(*) FILTER (WHERE entry_type = 'file' AND state = 'indexed'),
               COUNT(*) FILTER (WHERE entry_type = 'file' AND state = 'failed'),
               COUNT(*) FILTER (WHERE entry_type = 'file' AND state = 'inaccessible'),
               COUNT(*) FILTER (WHERE entry_type = 'directory' AND state = 'pending'),
               COUNT(*) FILTER (WHERE entry_type = 'directory' AND state = 'indexed'),
               COUNT(*) FILTER (WHERE entry_type = 'directory' AND state = 'failed'),
               COUNT(*) FILTER (WHERE entry_type = 'directory' AND state = 'inaccessible')
        FROM classified;
        """;

    public Task<ImmutableArray<RootIndexStatus>> ReadAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        ReadAsync(now, activeOnly: false, cancellationToken);

    public Task<ImmutableArray<RootIndexStatus>> ReadForDashboardAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        ReadAsync(now, activeOnly: true, cancellationToken);

    private async Task<ImmutableArray<RootIndexStatus>> ReadAsync(
        DateTimeOffset now, bool activeOnly, CancellationToken cancellationToken)
    {
        await using SqliteConnectionLease lease = await connectionFactory.OpenHealthReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        await CheckpointAsync(cancellationToken).ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        Dictionary<long, RootProjection> roots = await ReadRootsAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);
        foreach (RootProjection root in roots.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            root.Latest = await SqliteScanRunRepository.ReadLatestAsync(connection, transaction, root.Id, cancellationToken)
                .ConfigureAwait(false);
            ValidateLatest(root.Latest);
        }

        string cutoff = UtcTimestamp.Format(now);
        if (activeOnly)
        {
            await ValidateActiveScansAsync(connection, transaction, roots, cancellationToken).ConfigureAwait(false);
            await ReadActiveJobsAsync(connection, transaction, roots, cutoff, running: false, cancellationToken).ConfigureAwait(false);
            await ReadActiveJobsAsync(connection, transaction, roots, cutoff, running: true, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ValidateRunningScansAsync(connection, transaction, roots, cancellationToken).ConfigureAwait(false);
            await ReadJobCountsAsync(connection, transaction, roots, cutoff, cancellationToken).ConfigureAwait(false);
        }

        ImmutableArray<RootIndexStatus>.Builder result = ImmutableArray.CreateBuilder<RootIndexStatus>(roots.Count);
        foreach (RootProjection root in roots.Values.OrderBy(static root => root.Id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            RootInventory inventory = root.Omission is { } reason
                ? new RootInventory.NotCounted(reason)
                : await ReadInventoryAsync(connection, transaction, root.Id, root.GenerationFloor, cancellationToken).ConfigureAwait(false);
            result.Add(new(root.Id, root.Enabled, root.Status, root.IndexRevision, inventory, root.Latest, root.Jobs, root.PolicyRevision));
        }

        cancellationToken.ThrowIfCancellationRequested();
        return result.MoveToImmutable();
    }

    private static async Task<Dictionary<long, RootProjection>> ReadRootsAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            SELECT id, enabled, status, index_revision, status IN ({SqliteIndexJobRepository.RetainedRootStatuses}),
                   policy_revision, cache_state <> 'current', visible_generation_floor
            FROM index_roots ORDER BY id LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", IndexingConfiguration.MaximumSelectedFolders + 1);
        Dictionary<long, RootProjection> roots = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (roots.Count == IndexingConfiguration.MaximumSelectedFolders)
            {
                throw new InvalidDataException("The persisted root count exceeds the supported limit.");
            }

            long id = reader.GetInt64(0);
            long enabled = reader.GetInt64(1);
            IndexRootStatus status = SqliteIndexRootRepository.ParseDatabaseStatus(reader.GetString(2));
            long revision = reader.GetInt64(3);
            long policyRevision = reader.GetInt64(5);
            if (id <= 0 || enabled is not (0 or 1) || revision < 0 || policyRevision <= 0)
            {
                throw new InvalidDataException("A root contains invalid index state.");
            }

            InventoryOmission? omission = enabled == 0 ? InventoryOmission.Disabled
                : reader.GetBoolean(6) ? InventoryOmission.CacheFenced
                : reader.GetBoolean(4) ? null : status switch
                {
                    IndexRootStatus.Offline => InventoryOmission.Offline,
                    IndexRootStatus.AccessDenied => InventoryOmission.AccessDenied,
                    IndexRootStatus.Error => InventoryOmission.Error,
                    _ => throw new InvalidDataException("A root has no inventory classification."),
                };
            roots.Add(id, new(id, enabled == 1, status, revision, policyRevision, reader.GetInt64(7), omission));
        }

        return roots;
    }

    private async Task<RootInventory.Counted> ReadInventoryAsync(
        SqliteConnection connection, SqliteTransaction transaction, long rootId, long generationFloor, CancellationToken cancellationToken)
    {
        _ = await SqliteIndexRootRepository.ReadExclusionsAsync(connection, transaction, rootId, cancellationToken)
            .ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = EntryCountsSql;
        command.Parameters.AddWithValue("$root_id", rootId);
        command.Parameters.AddWithValue("$floor", generationFloor);
        command.Parameters.AddWithValue("$batch_size", BatchSize);
        SqliteParameter start = command.Parameters.AddWithValue("$start", long.MinValue);
        IndexEntryCounts files = default;
        IndexEntryCounts directories = default;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.GetInt64(2) != 0)
            {
                throw new InvalidDataException("A file entry contains invalid index state.");
            }

            files = files.Add(new(reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6)));
            directories = directories.Add(new(reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10)));
            long lastId = reader.GetInt64(1);
            if (reader.GetInt64(0) < BatchSize || lastId == long.MaxValue)
            {
                return new(files, directories);
            }

            await reader.DisposeAsync().ConfigureAwait(false);
            start.Value = lastId + 1;
            await CheckpointAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ValidateActiveScansAsync(SqliteConnection connection, SqliteTransaction transaction,
        Dictionary<long, RootProjection> roots, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = RunningScansSql;
        command.Parameters.AddWithValue("$limit", IndexingConfiguration.MaximumSelectedFolders + 1);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        int rows = 0;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            long id = reader.GetInt64(0);
            if (++rows > IndexingConfiguration.MaximumSelectedFolders || id <= 0
                || !roots.TryGetValue(reader.GetInt64(1), out RootProjection? root) || root.Latest?.Id != id)
            {
                throw new InvalidDataException("The scan history contains invalid running state.");
            }
        }
    }

    private static async Task ReadActiveJobsAsync(SqliteConnection connection, SqliteTransaction transaction,
        Dictionary<long, RootProjection> roots, string now, bool running, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = running ? RunningJobsSql : QueuedJobsSql;
        command.Parameters.AddWithValue("$limit", PathRecheckLimits.MaximumActiveJobs + 1);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        int rows = 0;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (++rows > PathRecheckLimits.MaximumActiveJobs || reader.GetInt64(0) <= 0
                || !roots.TryGetValue(reader.GetInt64(1), out RootProjection? root)
                || running == reader.IsDBNull(2))
            {
                throw new InvalidDataException("The active job queue contains invalid or excessive state.");
            }

            IndexJobCounts jobs = root.Jobs;
            if (running)
            {
                string lease = reader.GetString(2);
                _ = UtcTimestamp.Parse(lease);
                root.Jobs = jobs with
                {
                    Running = jobs.Running + 1,
                    ExpiredRunning = jobs.ExpiredRunning + (string.CompareOrdinal(lease, now) <= 0 ? 1 : 0),
                };
            }
            else
            {
                root.Jobs = jobs with { Queued = jobs.Queued + 1 };
            }
        }
    }

    private async Task ReadJobCountsAsync(SqliteConnection connection, SqliteTransaction transaction,
        Dictionary<long, RootProjection> roots, string now, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            WITH batch AS MATERIALIZED (
                SELECT id, root_id, status, lease_until, status = 'failed' AND error_message = $lease_expired AS failed_expired
                FROM index_jobs WHERE id >= $start ORDER BY id LIMIT $batch_size
            )
            SELECT root_id, COUNT(*), MAX(id),
                   COUNT(*) FILTER (WHERE id <= 0 OR status NOT IN ('queued', 'running', 'completed', 'failed', 'cancelled')
                       OR (status = 'running' AND (lease_until IS NULL
                           OR strftime('%Y-%m-%dT%H:%M:%fZ', lease_until, '+0 seconds') IS NOT lease_until))
                       OR (status <> 'running' AND lease_until IS NOT NULL)),
                   COUNT(*) FILTER (WHERE status = 'queued'), COUNT(*) FILTER (WHERE status = 'running'),
                   COUNT(*) FILTER (WHERE status = 'completed'), COUNT(*) FILTER (WHERE status = 'failed'),
                   COUNT(*) FILTER (WHERE status = 'cancelled'),
                   COUNT(*) FILTER (WHERE status = 'running' AND lease_until <= $now),
                   COUNT(*) FILTER (WHERE failed_expired)
            FROM batch GROUP BY root_id;
            """;
        command.Parameters.AddWithValue("$batch_size", BatchSize);
        command.Parameters.AddWithValue("$lease_expired", SqliteIndexJobRepository.LeaseExpiredError);
        command.Parameters.AddWithValue("$now", now);
        SqliteParameter start = command.Parameters.AddWithValue("$start", long.MinValue);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long rows = 0;
            long lastId = 0;
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.GetInt64(3) != 0 || !roots.TryGetValue(reader.GetInt64(0), out RootProjection? root))
                {
                    throw new InvalidDataException("A job contains invalid index state.");
                }

                rows += reader.GetInt64(1);
                lastId = Math.Max(lastId, reader.GetInt64(2));
                root.Jobs = root.Jobs.Add(new(reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6),
                    reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10)));
            }

            if (rows < BatchSize || lastId == long.MaxValue)
            {
                return;
            }

            await reader.DisposeAsync().ConfigureAwait(false);
            start.Value = lastId + 1;
            await CheckpointAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ValidateRunningScansAsync(SqliteConnection connection, SqliteTransaction transaction,
        Dictionary<long, RootProjection> roots, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT id, root_id, status FROM scan_runs WHERE id >= $start ORDER BY id LIMIT $batch_size;";
        command.Parameters.AddWithValue("$batch_size", BatchSize);
        SqliteParameter start = command.Parameters.AddWithValue("$start", long.MinValue);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int rows = 0;
            long lastId = 0;
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows++;
                lastId = reader.GetInt64(0);
                ScanStatus status = SqliteScanRunRepository.ParseScanStatus(reader.GetString(2));
                if (lastId <= 0 || !roots.TryGetValue(reader.GetInt64(1), out RootProjection? root)
                    || (status == ScanStatus.Running && root.Latest?.Id != lastId))
                {
                    throw new InvalidDataException("The scan history contains invalid running state.");
                }
            }

            if (rows < BatchSize || lastId == long.MaxValue)
            {
                return;
            }

            await reader.DisposeAsync().ConfigureAwait(false);
            start.Value = lastId + 1;
            await CheckpointAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ValidateLatest(ScanRunSnapshot? scan)
    {
        if (scan is null)
        {
            return;
        }

        if (scan.Generation <= 0 || scan.ExpectedPolicyRevision <= 0
            || scan.Progress is { FilesDiscovered: < 0 } or { FilesProcessed: < 0 } or { FilesFailed: < 0 }
            || (scan.Status == ScanStatus.Running) != (scan.CompletedAt is null) || scan.CompletedAt < scan.StartedAt
            || (scan.VerifiedEnd && (scan.Status != ScanStatus.Completed
                || scan.ExpectedPolicyRevision is null || scan.CorrelationId is null))
            || (scan.Reason is { } reason and not ScanTerminalReason.Legacy && ScanDiagnostics.Describe(reason).Status != scan.Status))
        {
            throw new InvalidDataException("The latest scan contains invalid index state.");
        }
    }

    private async ValueTask CheckpointAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (checkpoint is not null)
        {
            await checkpoint(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private sealed class RootProjection(
        long id, bool enabled, IndexRootStatus status, long indexRevision, long policyRevision,
        long generationFloor, InventoryOmission? omission)
    {
        internal long PolicyRevision { get; } = policyRevision;
        public long Id { get; } = id;
        public bool Enabled { get; } = enabled;
        public IndexRootStatus Status { get; } = status;
        public long GenerationFloor { get; } = generationFloor;
        public long IndexRevision { get; } = indexRevision;
        public InventoryOmission? Omission { get; } = omission;
        public ScanRunSnapshot? Latest { get; set; }
        public IndexJobCounts Jobs { get; set; }
    }
}
