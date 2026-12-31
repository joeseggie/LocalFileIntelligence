using System.Diagnostics;
using System.Text.Json;
using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Search;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace LocalFileIntelligence.Storage;

internal enum ContentSearchPhase { Statistics, DocumentFrequency, Ranking, Snippet }

internal sealed class SqliteContentSearchReader(SqliteConnectionFactory factory,
    Action<ContentSearchPhase, TimeSpan>? observeTiming = null,
    Func<SqliteConnection, CancellationToken, ValueTask>? scoreCheckpoint = null) : IContentSearchStore
{
    private const string ContentJoin = "CROSS JOIN file_contents AS c ON c.file_id = f.id AND c.file_revision = f.revision";
    private const string GrantJoin = "CROSS JOIN client_root_grants AS g ON g.client_id = $client AND g.root_id = r.id";
    private const string EligibleJoins =
        $"""
        {ContentJoin}
        CROSS JOIN index_roots AS r ON r.id = f.root_id
        {GrantJoin}
        """;
    private const string EligibleRoot =
        """
        g.allow_metadata = 1 AND g.allow_content = 1
        AND r.enabled = 1 AND r.status IN ('pending', 'scanning', 'ready', 'paused') AND r.cache_state = 'current'
        """;
    private const string EligibleFile =
        """
        f.entry_type = 'file' AND f.is_deleted = 0 AND f.indexing_status = 'indexed'
        AND f.extraction_status = 'extracted' AND f.last_seen_generation >= r.visible_generation_floor
        AND f.volume_file_identity IS NOT NULL AND f.ntfs_change_time_ticks IS NOT NULL
        AND NOT EXISTS (
            SELECT 1 FROM excluded_paths AS x WHERE x.root_id = f.root_id
            AND (f.path_key = x.path_key OR (x.recursive = 1
                AND f.path_key >= (x.path_key || char(92)) AND f.path_key < (x.path_key || ']')))
        )
        """;
    private const string Eligible =
        $"f.root_id IN (SELECT value FROM json_each($roots)) AND ({EligibleRoot}) AND ({EligibleFile})";
    private static readonly string EligibleEntriesSql =
        """
        SELECT f.id, f.root_id, f.relative_path, f.path_key, f.parent_path_key, f.name, f.extension, f.entry_type, f.size_bytes,
            f.volume_file_identity, f.indexing_status, f.is_deleted, f.last_seen_generation, f.revision,
            f.created_at_fs, f.modified_at_fs, f.last_indexed_at, f.extraction_status, f.ntfs_change_time_ticks
        FROM file_entries AS f
        """ + EligibleJoins + $"""
        WHERE ({Eligible})
        ORDER BY f.root_id, f.id
        LIMIT {ContentSearchLimits.MaximumLiveCandidates + 1};
        """;
    private const string MatchJoins =
        $"""
        FROM file_contents_fts
        CROSS JOIN file_entries AS f ON f.id = file_contents_fts.rowid
        {EligibleJoins}
        WHERE file_contents_fts MATCH $match AND ({Eligible})
          AND f.id IN (SELECT value FROM json_each($files))
        """;
    private static readonly string ContentSourcesSql =
        $"""
        SELECT f.id, octet_length(c.extracted_text), c.file_revision, c.extracted_text, c.extractor,
            c.extractor_version, c.extracted_at, c.content_length
        FROM file_entries AS f
        {EligibleJoins}
        WHERE ({Eligible}) AND f.id IN (SELECT value FROM json_each($files))
        ORDER BY f.id;
        """;

    internal const string StatisticsSql =
        $"""
        SELECT CASE WHEN typeof(d.sz) = 'blob' AND length(d.sz) BETWEEN 1 AND 4 THEN d.sz END
        FROM json_each($roots) AS requested
        CROSS JOIN index_roots AS r ON r.id = requested.value
        {GrantJoin}
        CROSS JOIN file_entries AS f ON f.root_id = r.id
        {ContentJoin}
        LEFT JOIN file_contents_fts_docsize AS d ON d.id = f.id
        WHERE ({EligibleRoot}) AND ({EligibleFile})
          AND f.id IN (SELECT value FROM json_each($files));
        """;
    internal const string PhraseCountSql = $"SELECT count(*) {MatchJoins};";
    internal const string SnippetSql =
        $"SELECT lfi_excerpt_range(file_contents_fts) {MatchJoins} AND file_contents_fts.rowid = $file;";

    internal static string ScoreSql(int phraseCount) =>
        $"SELECT f.id, f.root_id, lfi_bm25(file_contents_fts, $documents, $average, {FrequencyParameters(phraseCount)}) {MatchJoins};";

    public Task<T> ReadAsync<T>(Func<IContentSearchSnapshot, CancellationToken, Task<T>> read, CancellationToken token) =>
        ReadInterruptiblyAsync((connection, transaction, ct) =>
            read(new Snapshot(connection, transaction, observeTiming, scoreCheckpoint), ct), token);

    internal async Task<T> ReadInterruptiblyAsync<T>(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> read, CancellationToken token)
    {
        try
        {
            await using var lease = await factory.OpenShortReaderAsync(token).ConfigureAwait(false);
            SqliteConnection connection = lease.Connection;
            sqlite3 handle = connection.Handle ?? throw new InvalidOperationException("The search reader is not open.");
            await using var transaction = connection.BeginTransaction(deferred: true);
            using var interrupt = token.UnsafeRegister(static (db, _) => raw.sqlite3_interrupt((sqlite3)db!), handle);
            // Cover cancellation just before a statement starts, when sqlite3_interrupt has no effect.
            raw.sqlite3_progress_handler(handle, 1024, static state => state is CancellationToken ct && ct.IsCancellationRequested ? 1 : 0,
                token);
            try
            {
                token.ThrowIfCancellationRequested();
                return await read(connection, transaction, token).ConfigureAwait(false);
            }
            finally
            {
                raw.sqlite3_progress_handler(handle, 0, null, null);
            }
        }
        catch (SqliteException error) when (error.SqliteErrorCode == raw.SQLITE_INTERRUPT && token.IsCancellationRequested)
        {
            throw new OperationCanceledException("The content search was cancelled.", error, token);
        }
        catch (SqliteException error) when ((error.SqliteErrorCode & 0xFF) is 5 or 6 or 15)
        {
            throw new ContentSearchStoreBusyException(error);
        }
    }

    private static string FrequencyParameters(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, ContentSearchLimits.MaximumPhrases);
        return string.Join(", ", Enumerable.Range(0, count).Select(FrequencyParameter));
    }

    private static string FrequencyParameter(int index) => FormattableString.Invariant($"$df{index}");

    private sealed class Snapshot(SqliteConnection connection, SqliteTransaction transaction,
        Action<ContentSearchPhase, TimeSpan>? observeTiming, Func<SqliteConnection, CancellationToken, ValueTask>? scoreCheckpoint)
        : IContentSearchSnapshot
    {
        private bool _auxiliariesRegistered;

        public IDirectoryBrowseSnapshot Paths { get; } = new SqliteDirectoryBrowseReader.Snapshot(connection, transaction);

        public Task<IReadOnlyList<IpcRootGrant>?> ReadGrantsAsync(IpcCredential credential, CancellationToken token) =>
            SqliteIpcAuthorizationReader.ReadCurrentGrantsAsync(connection, transaction, credential, token);

        public async Task<IReadOnlyList<BrowseEntry>> ReadEligibleEntriesAsync(ContentCorpus corpus, CancellationToken token)
        {
            await using var command = CorpusCommand(EligibleEntriesSql, corpus);
            await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            List<BrowseEntry> entries = [];
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                entries.Add(SqliteDirectoryBrowseReader.Snapshot.ReadEntry(rows));
            }

            return entries;
        }

        public async Task<IReadOnlyList<StoredContentCandidate>?> ReadContentSourcesAsync(ContentCorpus corpus,
            int maximumBytes, CancellationToken token)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
            await using var command = CorpusCommand(ContentSourcesSql, corpus);
            await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            List<StoredContentCandidate> sources = [];
            int totalBytes = 0;
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                long length = rows.GetInt64(1);
                if (length is < 0 or > SqliteFts5Metrics.MaximumTextBytes)
                {
                    throw new InvalidDataException("Stored extraction exceeds the search text ceiling.");
                }

                int bytes = (int)length;
                totalBytes = checked(totalBytes + bytes);
                if (totalBytes > maximumBytes)
                {
                    return null;
                }

                sources.Add(new(rows.GetInt64(0), bytes,
                    new(rows.GetInt64(2), rows.GetString(3), rows.GetString(4), rows.GetString(5),
                        rows.GetString(6), rows.GetInt64(7))));
            }

            return sources;
        }

        public async Task<IReadOnlyList<RankedContent>> RankAsync(ContentCorpus corpus, IReadOnlyList<string> phrases,
            int offset, int take, CancellationToken token)
        {
            if (corpus.FileIds.Count == 0)
            {
                return [];
            }

            long start = Stopwatch.GetTimestamp();
            List<long> frequencies = new(phrases.Count);
            string roots = JsonSerializer.Serialize(corpus.RootIds);
            await using (var count = CorpusCommand(PhraseCountSql, corpus, roots))
            {
                var match = count.Parameters.AddWithValue("$match", string.Empty);
                foreach (string phrase in phrases)
                {
                    token.ThrowIfCancellationRequested();
                    match.Value = phrase;
                    if (await count.ExecuteScalarAsync(token).ConfigureAwait(false) is not long df)
                    {
                        throw new InvalidDataException("A search document frequency is missing.");
                    }

                    if (df > 0)
                    {
                        frequencies.Add(df);
                    }
                }
            }

            observeTiming?.Invoke(ContentSearchPhase.DocumentFrequency, Stopwatch.GetElapsedTime(start));
            if (frequencies.Count == 0)
            {
                return [];
            }

            start = Stopwatch.GetTimestamp();
            var (documents, tokens) = await StatisticsAsync(corpus, roots, token).ConfigureAwait(false);
            observeTiming?.Invoke(ContentSearchPhase.Statistics, Stopwatch.GetElapsedTime(start));
            if (documents < 1 || tokens < 1 || frequencies.Any(df => df > documents))
            {
                throw new InvalidDataException("Search document frequencies do not agree with the eligible corpus.");
            }

            start = Stopwatch.GetTimestamp();
            EnsureAuxiliariesRegistered(token);
            await using var score = CorpusCommand(ScoreSql(frequencies.Count), corpus, roots);
            score.Parameters.AddWithValue("$match", string.Join(' ', phrases));
            score.Parameters.AddWithValue("$documents", documents);
            score.Parameters.AddWithValue("$average", (double)tokens / documents);
            for (int i = 0; i < frequencies.Count; i++)
            {
                score.Parameters.AddWithValue(FrequencyParameter(i), frequencies[i]);
            }

            int capacity = checked(offset + take);
            PriorityQueue<RankedContent, (double Rank, long FileId)> best = new(capacity,
                Comparer<(double Rank, long FileId)>.Create(static (first, second) => second.CompareTo(first)));
            if (scoreCheckpoint is not null)
            {
                await scoreCheckpoint(connection, token).ConfigureAwait(false);
            }

            await using var matches = await score.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await matches.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                RankedContent row = new(matches.GetInt64(0), matches.GetInt64(1), matches.GetDouble(2));
                if (!double.IsFinite(row.Rank))
                {
                    throw new InvalidDataException("A content search rank is not finite.");
                }

                if (best.Count < capacity)
                {
                    best.Enqueue(row, (row.Rank, row.FileId));
                }
                else
                {
                    best.EnqueueDequeue(row, (row.Rank, row.FileId));
                }
            }

            var page = best.UnorderedItems.OrderBy(static candidate => candidate.Priority).Skip(offset)
                .Select(static candidate => candidate.Element).ToArray();
            observeTiming?.Invoke(ContentSearchPhase.Ranking, Stopwatch.GetElapsedTime(start));
            return page;
        }

        private async Task<(long Documents, long Tokens)> StatisticsAsync(ContentCorpus corpus, string roots, CancellationToken token)
        {
            await using var count = CorpusCommand(StatisticsSql, corpus, roots);
            await using var sizes = await count.ExecuteReaderAsync(token).ConfigureAwait(false);
            long documents = 0, tokens = 0;
            while (await sizes.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (sizes.IsDBNull(0))
                {
                    throw new InvalidDataException("An eligible FTS5 document has no valid token count.");
                }

                tokens = checked(tokens + SqliteFts5Metrics.DecodeTokenCount(sizes.GetFieldValue<byte[]>(0)));
                documents = checked(documents + 1);
            }

            return (documents, tokens);
        }

        public async Task<ExcerptRange> ReadExcerptRangeAsync(ContentCorpus corpus, long fileId, string expression,
            CancellationToken token)
        {
            long start = Stopwatch.GetTimestamp();
            EnsureAuxiliariesRegistered(token);
            await using var command = CorpusCommand(SnippetSql, corpus);
            command.Parameters.AddWithValue("$file", fileId);
            command.Parameters.AddWithValue("$match", expression);
            object? result = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
            observeTiming?.Invoke(ContentSearchPhase.Snippet, Stopwatch.GetElapsedTime(start));
            return result is long range
                ? new((int)(range >> 32), (int)range) : throw new InvalidDataException("FTS5 did not return an excerpt range.");
        }

        private void EnsureAuxiliariesRegistered(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!_auxiliariesRegistered)
            {
                SqliteFts5Metrics.Register(connection, token);
                _auxiliariesRegistered = true;
            }
        }

        private SqliteCommand CorpusCommand(string sql, ContentCorpus corpus, string? roots = null)
        {
            SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$client", corpus.ClientId);
            command.Parameters.AddWithValue("$roots", roots ?? JsonSerializer.Serialize(corpus.RootIds));
            command.Parameters.AddWithValue("$files", JsonSerializer.Serialize(corpus.FileIds));
            return command;
        }
    }
}
