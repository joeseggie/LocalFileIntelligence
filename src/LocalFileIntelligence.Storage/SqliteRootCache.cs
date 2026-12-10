using System.Text.Json;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

internal static class SqliteRootCache
{
    internal const int BatchSize = 128;
    private const string CachedData =
        """
        sha256 IS NOT NULL OR last_indexed_at IS NOT NULL
        OR (indexing_status = 'indexed' AND extraction_status = 'extracted')
        """;
    internal static readonly string Candidates =
        $"""
        SELECT id FROM file_entries WHERE root_id = $root AND ({CachedData})
        ORDER BY id LIMIT {BatchSize}
        """;

    internal static async Task<bool> FenceAsync(SqliteTransaction tx, RootBindingLoss loss, string now, CancellationToken token)
    {
        IndexRoot root = loss.Root;
        await using SqliteCommand fence = Command(tx,
            """
            UPDATE index_roots
            SET cache_state = CASE WHEN cache_state = 'current' OR cache_fence_generation < scan_generation
                                   THEN 'pending' ELSE cache_state END,
                cache_fence_generation = scan_generation, status = 'error', last_error = $reason,
                updated_at = $now, index_revision = index_revision + 1
            WHERE id = $root AND enabled = 1 AND status IN ('pending', 'ready', 'scanning', 'error')
              AND policy_revision = $policy AND scan_generation = $generation
              AND path_key = $path_key AND volume_identity = $volume AND directory_identity = $directory;
            """,
            ("$root", root.Id), ("$policy", root.PolicyRevision), ("$generation", root.ScanGeneration),
            ("$path_key", root.PathKey), ("$volume", root.VolumeIdentity), ("$directory", root.DirectoryIdentity),
            ("$now", now), ("$reason", ScanDiagnostics.Describe(loss.Reason).Code));
        if (await fence.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
        {
            return false;
        }

        await using SqliteCommand paths = Command(tx,
            """
            UPDATE index_jobs
            SET status = 'cancelled', completed_at = $now, lease_owner = NULL, lease_until = NULL
            WHERE root_id = $root AND status IN ('queued', 'running')
              AND id IN (SELECT job_id FROM path_recheck_jobs WHERE root_id = $root);
            """, ("$root", root.Id), ("$now", now));
        await paths.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        return true;
    }

    internal static async Task<RootCacheDrainResult?> DrainAsync(SqliteConnectionFactory factory, long afterRootId, CancellationToken token)
    {
        // Avoid taking the writer every idle turn when no root needs cleanup.
        await using (SqliteConnectionLease reader = await factory.OpenReaderAsync(token).ConfigureAwait(false))
        await using (SqliteCommand exists = reader.Connection.CreateCommand())
        {
            exists.CommandText = "SELECT 1 FROM index_roots WHERE cache_state = 'pending' LIMIT 1;";
            if (await exists.ExecuteScalarAsync(token).ConfigureAwait(false) is null)
            {
                return null;
            }
        }

        await using SqliteConnectionLease writer = await factory.OpenWriterAsync(token).ConfigureAwait(false);
        await using SqliteTransaction tx = writer.Connection.BeginTransaction(deferred: false);
        await using SqliteCommand pick = Command(tx,
            """
            SELECT COALESCE(
                (SELECT id FROM index_roots WHERE cache_state = 'pending' AND id > $after ORDER BY id LIMIT 1),
                (SELECT id FROM index_roots WHERE cache_state = 'pending' ORDER BY id LIMIT 1)
            );
            """, ("$after", afterRootId));
        if (await pick.ExecuteScalarAsync(token).ConfigureAwait(false) is not long rootId)
        {
            return null;
        }

        List<long> ids = new(BatchSize);
        int textUnits = 0;
        await using (SqliteCommand candidates = Command(tx,
            $"""
            WITH candidates AS MATERIALIZED ({Candidates})
            SELECT candidates.id, COALESCE(c.content_length, 0)
            FROM candidates LEFT JOIN file_contents c ON c.file_id = candidates.id ORDER BY candidates.id;
            """, ("$root", rootId)))
        await using (SqliteDataReader reader = await candidates.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                textUnits += reader.GetInt32(1);
                if (textUnits > SqliteFileEntryRepository.MaximumRetirementText)
                {
                    break;
                }

                ids.Add(reader.GetInt64(0));
            }
        }

        if (ids.Count != 0)
        {
            await using SqliteCommand clear = Command(tx,
                """
                UPDATE file_entries
                SET revision = revision + 1, sha256 = NULL, last_indexed_at = NULL, extraction_status = 'pending',
                    indexing_status = CASE WHEN indexing_status = 'excluded' THEN 'excluded' ELSE 'pending' END,
                    last_error = NULL
                WHERE root_id = $root AND id IN (SELECT value FROM json_each($ids));
                """, ("$root", rootId), ("$ids", JsonSerializer.Serialize(ids)));
            if (await clear.ExecuteNonQueryAsync(token).ConfigureAwait(false) != ids.Count)
            {
                throw new InvalidDataException("The root cache candidates changed during cleanup.");
            }
        }

        await using SqliteCommand invalidate = Command(tx,
            $"""
            UPDATE index_roots SET cache_state = 'invalidated'
            WHERE id = $root AND cache_state = 'pending' AND NOT EXISTS ({Candidates});
            """, ("$root", rootId));
        bool finished = await invalidate.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
        token.ThrowIfCancellationRequested();
        await tx.CommitAsync(token).ConfigureAwait(false);
        return new(rootId, finished);
    }

    internal static async Task ReopenAsync(SqliteTransaction tx, ScanRun run, CancellationToken token)
    {
        await using SqliteCommand reopen = Command(tx,
            """
            UPDATE index_roots SET cache_state = 'current', cache_fence_generation = NULL, visible_generation_floor = $generation
            WHERE id = $root AND enabled = 1 AND status IN ('pending', 'ready') AND policy_revision = $policy
              AND scan_generation = $generation AND cache_state = 'invalidated' AND cache_fence_generation < $generation;
            """, ("$root", run.RootId), ("$generation", run.Generation), ("$policy", run.ExpectedPolicyRevision));
        if (await reopen.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("The verified scan could not reopen the root cache.");
        }
    }

    private static SqliteCommand Command(SqliteTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        SqliteConnection connection = transaction.Connection ?? throw new InvalidOperationException("The cache transaction is closed.");
        SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }
}
