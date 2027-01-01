using System.Runtime.CompilerServices;
using System.Text.Json;
using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

internal sealed class SqliteDirectoryBrowseReader(SqliteConnectionFactory factory) : IDirectoryBrowseStore
{
    internal const string EntryColumns =
        """
        id, root_id, relative_path, path_key, parent_path_key, name, extension, entry_type, size_bytes,
        volume_file_identity, indexing_status, is_deleted, last_seen_generation, revision,
        created_at_fs, modified_at_fs, last_indexed_at, extraction_status, ntfs_change_time_ticks
        """;

    internal const string ReadChildrenSql =
        $"""
        SELECT {EntryColumns} FROM file_entries INDEXED BY entries_by_parent_path_key
        WHERE root_id = $root AND parent_path_key = $parent AND is_deleted = 0 AND path_key > $after
        ORDER BY path_key LIMIT $limit;
        """;

    private const string PageMatchPredicate =
        """
        candidate.indexing_status != 'excluded'
        AND ($type IS NULL OR candidate.entry_type = $type)
        AND ($has_extensions = 0 OR (candidate.entry_type = 'file'
            AND candidate.extension IN (SELECT value FROM json_each($extensions))))
        AND NOT EXISTS (
            SELECT 1 FROM excluded_paths AS x WHERE x.root_id = $root
              AND (candidate.path_key = x.path_key OR (x.recursive = 1
                AND candidate.path_key >= (x.path_key || char(92))
                AND candidate.path_key < (x.path_key || ']')))
        )
        """;

    internal static readonly string ReadPageCandidateSummarySql =
        $"""
        WITH raw_candidates AS (
            SELECT path_key, entry_type, extension, indexing_status, last_seen_generation
            FROM file_entries INDEXED BY entries_by_parent_path_key
            WHERE root_id = $root AND parent_path_key = $parent AND is_deleted = 0
            ORDER BY path_key LIMIT $raw_limit
        )
        SELECT COUNT(*), COALESCE(SUM(CASE WHEN candidate.last_seen_generation >= $floor
            AND ({PageMatchPredicate}) THEN 1 ELSE 0 END), 0),
            COALESCE(MAX(CASE WHEN candidate.last_seen_generation < $floor
                AND ({PageMatchPredicate}) THEN 1 ELSE 0 END), 0)
        FROM raw_candidates AS candidate;
        """;

    internal static readonly string ReadPageCandidatesSql =
        $"""
        SELECT {EntryColumns} FROM file_entries AS candidate INDEXED BY entries_by_parent_path_key
        WHERE candidate.root_id = $root AND candidate.parent_path_key = $parent AND candidate.is_deleted = 0
          AND candidate.last_seen_generation >= $floor AND {PageMatchPredicate}
        ORDER BY candidate.path_key LIMIT $limit OFFSET $offset;
        """;

    public async Task<T> ReadAsync<T>(Func<IDirectoryBrowseSnapshot, CancellationToken, Task<T>> read, CancellationToken token)
    {
        try
        {
            await using var lease = await factory.OpenShortReaderAsync(token).ConfigureAwait(false);
            await using var transaction = lease.Connection.BeginTransaction(deferred: true);
            return await read(new Snapshot(lease.Connection, transaction), token).ConfigureAwait(false);
        }
        catch (SqliteException error) when ((error.SqliteErrorCode & 0xFF) is 5 or 6 or 15)
        {
            throw new BrowseStoreBusyException(error);
        }
    }

    internal sealed class Snapshot(SqliteConnection connection, SqliteTransaction transaction) : IDirectoryBrowseSnapshot
    {
        public async Task<BrowseRoot?> ReadRootAsync(long id, CancellationToken token)
        {
            await using var command = Command(
                $"SELECT {SqliteIndexRootRepository.SelectColumns}, visible_generation_floor FROM index_roots WHERE id = $id;");
            command.Parameters.AddWithValue("$id", id);
            await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            return await rows.ReadAsync(token).ConfigureAwait(false)
                ? new(SqliteIndexRootRepository.ReadRoot(rows), rows.GetInt64(16)) : null;
        }

        public Task<RootExclusionRules> ReadExclusionsAsync(long rootId, CancellationToken token) =>
            SqliteIndexRootRepository.ReadExclusionsAsync(connection, transaction, rootId, token);

        public async Task<BrowseEntry?> ReadPathAsync(long rootId, string key, CancellationToken token)
        {
            await using var command = Command(
                $"SELECT {EntryColumns} FROM file_entries WHERE root_id = $root AND path_key = $key;");
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$key", key);
            return await FirstAsync(command, token).ConfigureAwait(false);
        }

        public async Task<BrowseEntry?> FindEntryAsync(long id, IReadOnlyList<long> enabledRoots, CancellationToken token)
        {
            await using var command = Command(
                $"""
                SELECT {EntryColumns} FROM file_entries AS f WHERE id = $id AND root_id IN (SELECT value FROM json_each($roots))
                  AND EXISTS (SELECT 1 FROM index_roots AS r WHERE r.id = f.root_id AND r.enabled = 1);
                """);
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$roots", JsonSerializer.Serialize(enabledRoots));
            return await FirstAsync(command, token).ConfigureAwait(false);
        }

        public async IAsyncEnumerable<BrowseEntry> ReadChildrenAsync(long rootId, string parent, string after, int limit,
            [EnumeratorCancellation] CancellationToken token)
        {
            await using var command = Command(ReadChildrenSql);
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$parent", parent);
            command.Parameters.AddWithValue("$after", after);
            command.Parameters.AddWithValue("$limit", limit);
            await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                yield return ReadEntry(rows);
            }
        }

        public async Task<BrowsePageCandidateSummary> ReadPageCandidateSummaryAsync(BrowsePageCandidateQuery query,
            int rawLimit, CancellationToken token)
        {
            await using var command = Command(ReadPageCandidateSummarySql);
            AddPageParameters(command, query);
            command.Parameters.AddWithValue("$raw_limit", rawLimit);
            await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await rows.ReadAsync(token).ConfigureAwait(false))
            {
                throw new InvalidDataException("A browse candidate summary returned no row.");
            }

            return new(checked((int)rows.GetInt64(0)), checked((int)rows.GetInt64(1)), rows.GetInt64(2) != 0);
        }

        public async IAsyncEnumerable<BrowseEntry> ReadPageCandidatesAsync(BrowsePageCandidateQuery query,
            [EnumeratorCancellation] CancellationToken token)
        {
            await using var command = Command(ReadPageCandidatesSql);
            AddPageParameters(command, query);
            command.Parameters.AddWithValue("$limit", query.Limit);
            command.Parameters.AddWithValue("$offset", query.Offset);
            await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                yield return ReadEntry(rows);
            }
        }

        public async IAsyncEnumerable<BrowseEntry> ReadEntriesAsync(long rootId, IReadOnlyList<long> ids,
            [EnumeratorCancellation] CancellationToken token)
        {
            if (ids.Count == 0)
            {
                yield break;
            }

            await using var command = Command(
                $"""
                SELECT {EntryColumns} FROM file_entries WHERE root_id = $root AND is_deleted = 0
                  AND volume_file_identity IS NOT NULL AND id IN (SELECT value FROM json_each($ids));
                """);
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
            await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                yield return ReadEntry(rows);
            }
        }

        private SqliteCommand Command(string sql)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            return command;
        }

        private static void AddPageParameters(SqliteCommand command, BrowsePageCandidateQuery query)
        {
            command.Parameters.AddWithValue("$root", query.RootId);
            command.Parameters.AddWithValue("$parent", query.ParentKey);
            command.Parameters.AddWithValue("$floor", query.VisibleGenerationFloor);
            command.Parameters.AddWithValue("$type", query.Type is { } type
                ? type.ToString().ToLowerInvariant() : DBNull.Value);
            command.Parameters.AddWithValue("$has_extensions", query.Extensions is null ? 0 : 1);
            command.Parameters.AddWithValue("$extensions", JsonSerializer.Serialize(query.Extensions ?? []));
        }

        private static async Task<BrowseEntry?> FirstAsync(SqliteCommand command, CancellationToken token)
        {
            await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            return await rows.ReadAsync(token).ConfigureAwait(false) ? ReadEntry(rows) : null;
        }

        internal static BrowseEntry ReadEntry(SqliteDataReader row)
        {
            string path = row.GetString(2), key = row.GetString(3), parent = row.GetString(4), name = row.GetString(5);
            int lastSeparator = path.LastIndexOf('\\');
            if (path.Contains('/') || !IndexEntryPath.TryNormalizeKey(path, out string? normalized)
                || normalized != key || !key.AsSpan(0, Math.Max(0, key.LastIndexOf('\\'))).SequenceEqual(parent)
                || !path.AsSpan(lastSeparator + 1).SequenceEqual(name))
            {
                throw new InvalidDataException("A browse entry has an invalid indexed path.");
            }

            return new(row.GetInt64(0), row.GetInt64(1), path, key, parent, name, row.GetString(6),
                SqliteFileEntryRepository.ParseEntryType(row.GetString(7)), row.GetInt64(8),
                row.IsDBNull(9) ? null : row.GetString(9), Enum.Parse<FileEntryIndexingStatus>(row.GetString(10), ignoreCase: true),
                row.GetBoolean(11), row.GetInt64(12), row.GetInt64(13), UtcTimestamp.Parse(row.GetString(14)),
                UtcTimestamp.Parse(row.GetString(15)), row.IsDBNull(16) ? null : UtcTimestamp.Parse(row.GetString(16)),
                Enum.Parse<FileEntryExtractionStatus>(row.GetString(17), ignoreCase: true))
            {
                NtfsChangeTimeTicks = row.IsDBNull(18) ? null : row.GetInt64(18),
            };
        }
    }
}
