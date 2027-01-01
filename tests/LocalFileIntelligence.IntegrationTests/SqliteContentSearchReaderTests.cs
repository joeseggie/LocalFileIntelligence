using LocalFileIntelligence.Application.Search;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.ContentSearchFixture;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class SqliteContentSearchReaderTests
{
    [WindowsFact]
    public async Task BundledMatchTreatsPunctuationAndOperatorsAsLiteralInput()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "literal");
        long rock = await AddFileAsync(store, root.Id, "rock.txt", "rock & roll caf\u00e9");
        long notes = await AddFileAsync(store, root.Id, "notes.txt", "notes - draft");
        long operators = await AddFileAsync(store, root.Id, "operators.txt", "title needle OR NEAR draft");
        await AddFileAsync(store, root.Id, "prefix.txt", "rocking rollover needlessly");

        foreach (var (query, expected) in new (string, long[])[]
        {
            ("rock & roll", [rock]),
            ("- rock roll |", [rock]),
            ("notes - draft", [notes]),
            ("cafe CAF\u00c9 cafe", [rock]),
            ("rock\0roll", [rock]),
            ("\"rock\" roll", [rock]),
            ("\"\"\" rock", [rock]),
            ("rock*", [rock]),
            ("title:needle", [operators]),
            ("needle OR NEAR(draft)", [operators]),
            ("rock & missing", []),
            ("\"", []),
            ("& - *", []),
        })
        {
            var result = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, new(query, null, 25, 0, null)));
            Assert.Equal(expected, result.Matches.Select(match => match.FileId));
        }
    }

    [WindowsFact]
    public async Task ScoresMatchIsolatedBm25AndIgnoreOtherGrantsAndTheirPagingPressure()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var allowed = await AddRootAsync(store, "consented");
        var metadata = await AddRootAsync(store, "metadata", false);
        var hidden = await AddRootAsync(store, "ungranted", null);
        string[] corpus =
        [
            "needle rare rare",
            "needle rare " + string.Concat(Enumerable.Repeat("padding ", 160)),
            "needle alone",
            "other needle",
            "other",
            "unrelated",
        ];
        List<long> ids = [];
        for (int i = 0; i < corpus.Length; i++)
        {
            ids.Add(await AddFileAsync(store, allowed.Id, $"oracle-{i}.txt", corpus[i]));
        }

        using SqliteConnection oracle = new("Data Source=:memory:;Pooling=False");
        await oracle.OpenAsync();
        await using var native = oracle.CreateCommand();
        native.CommandText = "CREATE VIRTUAL TABLE oracle USING fts5(body, tokenize='unicode61 remove_diacritics 2');";
        await native.ExecuteNonQueryAsync();
        native.CommandText = "INSERT INTO oracle(rowid,body) VALUES($id,$text);";
        var id = native.Parameters.AddWithValue("$id", 0L);
        var text = native.Parameters.AddWithValue("$text", "");
        foreach (var pair in ids.Zip(corpus))
        {
            id.Value = pair.First;
            text.Value = pair.Second;
            await native.ExecuteNonQueryAsync();
        }

        native.Parameters.Clear();
        native.CommandText = "SELECT rowid, bm25(oracle) AS score FROM oracle WHERE oracle MATCH $query ORDER BY score, rowid;";
        native.Parameters.AddWithValue("$query", "\"needle\" \"rare\"");
        var query = new ContentSearchRequest("needle rare", null, 1, 0, null);
        var first = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query));
        Assert.Equal(1, first.NextOffset);
        await using var rows = await native.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        var winner = Assert.Single(first.Matches);
        Assert.Equal(rows.GetInt64(0), winner.FileId);
        Assert.Equal(rows.GetDouble(1), winner.Rank, 13);
        Assert.True(await rows.ReadAsync());
        var second = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query with
        { Offset = 1, ExpectedRevision = first.Revision }));
        var runnerUp = Assert.Single(second.Matches);
        Assert.Equal(rows.GetInt64(0), runnerUp.FileId);
        Assert.Equal(rows.GetDouble(1), runnerUp.Rank, 13);
        Assert.Null(second.NextOffset);

        await AddBatchAsync(store, metadata.Id, 10_102, "needle rare hidden side text");
        await AddBatchAsync(store, hidden.Id, 10_102, "needle rare private ranking effect");
        var unchanged = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query));
        Assert.Equal(first.Matches, unchanged.Matches);
        Assert.Equal((first.Revision, first.Partial, first.NextOffset), (unchanged.Revision, unchanged.Partial, unchanged.NextOffset));
        Assert.Equal(runnerUp, Assert.Single(Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query with
        { Offset = 1, ExpectedRevision = first.Revision })).Matches));
        Assert.Equal(ContentSearchIssue.Denied, Assert.IsType<ContentSearchOutcome.Failure>(
            await SearchAsync(store, query with { RootIds = [metadata.Id] })).Issue);
        Assert.Equal(ContentSearchIssue.RootNotFound, Assert.IsType<ContentSearchOutcome.Failure>(
            await SearchAsync(store, query with { RootIds = [hidden.Id] })).Issue);
    }

    [WindowsFact]
    public async Task MatchExcludesFencedBelowFloorExcludedAndRetiredContent()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var allowed = await AddRootAsync(store, "visible");
        var fenced = await AddRootAsync(store, "fenced");
        long survivor = await AddFileAsync(store, allowed.Id, "survivor.txt", "synthetic");
        await AddFileAsync(store, allowed.Id, "exact.txt", "synthetic");
        await AddFileAsync(store, allowed.Id, @"locked\child.txt", "synthetic");
        long belowFloor = await AddFileAsync(store, allowed.Id, "below-floor.txt", "synthetic");
        long tombstone = await AddFileAsync(store, allowed.Id, "tombstone.txt", "synthetic");
        long revised = await AddFileAsync(store, allowed.Id, "revised.txt", "synthetic");
        await AddFileAsync(store, fenced.Id, "still-in-fts.txt", "synthetic");
        await ExecuteAsync(store,
            """
            INSERT INTO excluded_paths(root_id, relative_path, path_key, recursive, created_at)
            VALUES($allowed, 'exact.txt', 'EXACT.TXT', 0, $stamp), ($allowed, 'locked', 'LOCKED', 1, $stamp);
            UPDATE index_roots SET scan_generation=1, visible_generation_floor=1 WHERE id=$allowed;
            UPDATE file_entries SET last_seen_generation=1 WHERE root_id=$allowed AND id<>$below;
            UPDATE index_roots SET cache_state='pending', cache_fence_generation=0 WHERE id=$fenced;
            UPDATE file_entries SET is_deleted=1, deleted_at=$stamp WHERE id=$tombstone;
            UPDATE file_entries SET revision=revision+1 WHERE id=$revised;
            """, ("$allowed", allowed.Id), ("$fenced", fenced.Id), ("$stamp", Stamp), ("$below", belowFloor),
            ("$tombstone", tombstone), ("$revised", revised));
        Assert.Equal(5, (await FtsAssertions.FtsRowIdsAsync(store, "synthetic")).Length);
        var query = new ContentSearchRequest("synthetic", null, 25, 0, null);
        var found = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query));
        Assert.Equal(survivor, Assert.Single(found.Matches).FileId);
        Assert.True(found.Partial);

        SqliteIndexRootRepository roots = new(store);
        await roots.UpdateStateAsync(allowed.Id, false, allowed.Status, DateTimeOffset.UtcNow);
        Assert.Empty(Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query)).Matches);
        Assert.Equal(ContentSearchIssue.RootDisabled, Assert.IsType<ContentSearchOutcome.Failure>(
            await SearchAsync(store, query with { RootIds = [allowed.Id] })).Issue);
        await roots.RemoveAsync(fenced.Id);
        Assert.Empty(await FtsAssertions.FtsRowIdsAsync(store, "synthetic"));
    }

    [WindowsTheory]
    [InlineData("DELETE FROM file_contents_fts_docsize;")]
    [InlineData("UPDATE file_contents_fts_docsize SET sz=X'8001';")]
    [InlineData("UPDATE file_contents_fts_docsize SET sz='1';")]
    public async Task MissingOrMalformedDocsizeDoesNotProduceRankedResults(string corrupt)
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "docsize");
        await AddFileAsync(store, root.Id, "synthetic.txt", "synthetic");
        await ExecuteAsync(store, corrupt);
        await Assert.ThrowsAsync<InvalidDataException>(() => SearchAsync(store, new("synthetic", null, 25, 0, null)));
    }

    [WindowsFact]
    public async Task ExcerptRangeCanBeReadWithoutRankingOnTheSameConnection()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "excerpt-only");
        long fileId = await AddFileAsync(store, root.Id, "fixture.txt", "prefix caf\u00e9 suffix");

        var reader = new SqliteContentSearchReader(store);
        var range = await reader.ReadAsync((snapshot, token) =>
            snapshot.ReadExcerptRangeAsync(new(QueryCredential.Id, [root.Id], [fileId]), fileId, "\"cafe\"", token), default);
        Assert.Equal(new ExcerptRange(7, 12), range);
    }

    [WindowsFact]
    public async Task MatchLeadsThePlanAndCorpusStatisticsDoNotReadText()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "plans");
        await AddFileAsync(store, root.Id, "fixture.txt", "synthetic words");
        await using var lease = await store.OpenShortReaderAsync(default);
        SqliteFts5Metrics.Register(lease.Connection);
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = "SELECT rootpage FROM sqlite_schema WHERE name='file_contents';";
        long contentsTable = Assert.IsType<long>(await command.ExecuteScalarAsync());
        foreach (string roots in new[] { "[1]", "[1,2,3,4,5,6,7,8]" })
        {
            command.Parameters.Clear();
            Bind(command, [("$client", 1), ("$roots", roots), ("$files", "[1]"), ("$match", "\"synthetic\""), ("$file", 1),
                ("$documents", 1), ("$average", 2.0), ("$df0", 1)]);
            foreach (string sql in new[]
                { SqliteContentSearchReader.PhraseCountSql, SqliteContentSearchReader.ScoreSql(1), SqliteContentSearchReader.SnippetSql })
            {
                command.CommandText = "EXPLAIN QUERY PLAN " + sql;
                await using var plan = await command.ExecuteReaderAsync();
                Assert.True(await plan.ReadAsync());
                string first = plan.GetString(3);
                Assert.StartsWith("SCAN file_contents_fts VIRTUAL TABLE INDEX", first, StringComparison.Ordinal);
                Assert.Contains('M', first[(first.LastIndexOf(':') + 1)..]);
            }

            foreach (string sql in new[]
                { SqliteContentSearchReader.StatisticsSql, SqliteContentSearchReader.PhraseCountSql, SqliteContentSearchReader.ScoreSql(1) })
            {
                command.CommandText = "EXPLAIN " + sql;
                await using var vm = await command.ExecuteReaderAsync();
                HashSet<long> contentCursors = [];
                while (await vm.ReadAsync())
                {
                    string op = vm.GetString(1);
                    long cursor = vm.GetInt64(2), operand = vm.GetInt64(3);
                    if (op == "OpenRead" && operand == contentsTable)
                    {
                        contentCursors.Add(cursor);
                    }

                    Assert.False(op == "VColumn" && operand == 0 && sql != SqliteContentSearchReader.StatisticsSql);
                    Assert.False(op == "Column" && contentCursors.Contains(cursor) && operand >= 2);
                }
            }
        }
    }

    [WindowsFact]
    public async Task InterruptDrainsAnExecutingPostingListScanAndReleasesItsReader()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "interrupt");
        const int fileCount = 2_048;
        await AddBatchAsync(store, root.Id, fileCount, "synthetic common");
        using CancellationTokenSource stop = new();
        SqliteContentSearchReader reader = new(store);
        int visited = 0;
        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            reader.ReadInterruptiblyAsync(async (connection, transaction, token) =>
            {
                connection.CreateFunction<long, bool>("fixture_visit", _ =>
                {
                    if (++visited == 1_024)
                    {
                        stop.Cancel();
                    }

                    return true;
                });
                await using var scan = connection.CreateCommand();
                scan.Transaction = transaction;
                scan.CommandText = SqliteContentSearchReader.PhraseCountSql.TrimEnd(';') + " AND fixture_visit(f.id);";
                Bind(scan, [("$client", QueryCredential.Id), ("$roots", $"[{root.Id}]"),
                    ("$files", $"[{string.Join(',', Enumerable.Range(1, fileCount))}]"), ("$match", "\"common\"")]);
                return await scan.ExecuteScalarAsync(token);
            }, stop.Token));
        Assert.Equal(stop.Token, cancelled.CancellationToken);
        Assert.Equal(SQLitePCL.raw.SQLITE_INTERRUPT, Assert.IsType<SqliteException>(cancelled.InnerException).SqliteErrorCode);
        Assert.InRange(visited, 1_024, fileCount - 1);

        var page = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, new("common", [root.Id], 1, 0, null)));
        Assert.Equal("bulk-000001.txt", Assert.Single(page.Matches).Path);
        Assert.Equal(1, page.NextOffset);
    }
}
