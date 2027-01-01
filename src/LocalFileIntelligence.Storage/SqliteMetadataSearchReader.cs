using System.Runtime.CompilerServices;
using System.Text.Json;
using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Search;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

internal sealed class SqliteMetadataSearchReader(SqliteConnectionFactory factory,
    Func<CancellationToken, ValueTask>? readCheckpoint = null) : IMetadataSearchStore
{
    public async Task<T> ReadAsync<T>(Func<IMetadataSearchSnapshot, CancellationToken, Task<T>> read, CancellationToken token)
    {
        try
        {
            return await SqliteSearchSnapshot.ReadAsync(factory, (connection, transaction, ct) =>
                read(new Snapshot(connection, transaction, readCheckpoint), ct), token).ConfigureAwait(false);
        }
        catch (SqliteException error) when (SqliteSearchSnapshot.IsBusy(error))
        {
            throw new BrowseStoreBusyException(error);
        }
    }

    private sealed class Snapshot(SqliteConnection connection, SqliteTransaction transaction,
        Func<CancellationToken, ValueTask>? readCheckpoint) : IMetadataSearchSnapshot
    {
        public IDirectoryBrowseSnapshot Paths { get; } = new SqliteDirectoryBrowseReader.Snapshot(connection, transaction);

        public Task<IReadOnlyList<IpcRootGrant>?> ReadGrantsAsync(IpcCredential credential, CancellationToken token) =>
            SqliteIpcAuthorizationReader.ReadCurrentGrantsAsync(connection, transaction, credential, token);

        public async IAsyncEnumerable<BrowseEntry> ReadCandidatesAsync(MetadataCandidateQuery query,
            [EnumeratorCancellation] CancellationToken token)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            string terms = string.Join(" AND ", Enumerable.Range(0, query.Terms.Count)
                .Select(static index => $"instr(candidate.path_key, $term{index}) > 0"));
            command.CommandText =
                $"""
                SELECT {SqliteDirectoryBrowseReader.EntryColumns} FROM file_entries AS candidate
                WHERE candidate.root_id IN (SELECT value FROM json_each($roots))
                  AND candidate.is_deleted = 0
                  AND candidate.indexing_status != 'excluded'
                  AND candidate.last_seen_generation >= (SELECT visible_generation_floor FROM index_roots WHERE id = candidate.root_id)
                  AND NOT {SqliteExclusionPolicy.Matches("candidate.root_id", "candidate.path_key")}
                  AND ($has_extensions = 0 OR (candidate.entry_type = 'file'
                    AND candidate.extension IN (SELECT value FROM json_each($extensions))))
                  AND {terms}
                ORDER BY candidate.path_key, candidate.id LIMIT $takePlusOne OFFSET $offset;
                """;
            command.Parameters.AddWithValue("$roots", JsonSerializer.Serialize(query.RootIds));
            command.Parameters.AddWithValue("$has_extensions", query.Extensions is null ? 0 : 1);
            command.Parameters.AddWithValue("$extensions", JsonSerializer.Serialize(query.Extensions ?? []));
            command.Parameters.AddWithValue("$offset", query.Offset);
            command.Parameters.AddWithValue("$takePlusOne", query.Take);
            for (int index = 0; index < query.Terms.Count; index++)
            {
                command.Parameters.AddWithValue($"$term{index}", query.Terms[index]);
            }

            if (readCheckpoint is not null)
            {
                await readCheckpoint(token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                yield return SqliteDirectoryBrowseReader.Snapshot.ReadEntry(rows);
            }
        }
    }
}
