using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService.Ipc;
using static LocalFileIntelligence.IntegrationTests.DirectoryBrowseQueriesTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class SqliteFileEntryRepositoryTests
{
    [Fact]
    public async Task HandlerPagesMixedEntriesBySqliteFiltersAndDirectoryWithExtensionsIsCompleteEmpty()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long id = await AddReadyRootAsync(factory);
        await ExecuteBrowseSqlAsync(factory, id, """
            WITH records(path, name, kind, extension, identity) AS (VALUES
              ('00-folder', '00-folder', 'directory', '', 'id-folder'),
              ('01-notes.md', '01-notes.md', 'file', '.md', 'id-md'),
              ('02-report.txt', '02-report.txt', 'file', '.txt', 'id-report'),
              ('03-folder.txt', '03-folder.txt', 'directory', '', 'id-folder-txt'),
              ('04-summary.txt', '04-summary.txt', 'file', '.txt', 'id-summary'))
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, entry_type, extension,
                volume_file_identity, indexing_status, extraction_status, created_at_fs, modified_at_fs, last_seen_at)
            SELECT $id, path, upper(path), '', name, kind, extension, identity, 'indexed', 'pending', $now, $now, $now
            FROM records;
            """);

        DirectoryBrowseHandler handler = new(Create(new SqliteDirectoryBrowseReader(factory)));
        PipeRequestContext context = new(Guid.NewGuid(), PipeAuthorizationFixture.Credential(IpcEndpoint.Query),
            IpcEndpoint.Query, [new(id, false, true)], Guid.NewGuid(), static () => TimeSpan.FromSeconds(5), static () => { });

        ListDirectoryResult first = await ReadPageAsync(EntryTypeFilter.File, [".txt"], offset: 0, limit: 1);
        Assert.Equal(["02-report.txt"], first.Entries.Select(static entry => entry.Name));
        Assert.All(first.Entries, static entry => Assert.Equal(EntryType.File, entry.EntryType));
        Assert.Equal(1, first.NextOffset);
        Assert.False(first.Partial);

        ListDirectoryResult second = await ReadPageAsync(EntryTypeFilter.File, [".txt"], offset: 1, limit: 1);
        Assert.Equal(["04-summary.txt"], second.Entries.Select(static entry => entry.Name));
        Assert.All(second.Entries, static entry => Assert.Equal(EntryType.File, entry.EntryType));
        Assert.Null(second.NextOffset);
        Assert.False(second.Partial);

        ListDirectoryResult directories = await ReadPageAsync(EntryTypeFilter.Directory, null, offset: 0, limit: 10);
        Assert.Equal(["00-folder", "03-folder.txt"], directories.Entries.Select(static entry => entry.Name));
        Assert.All(directories.Entries, static entry => Assert.Equal(EntryType.Directory, entry.EntryType));
        Assert.Null(directories.NextOffset);
        Assert.False(directories.Partial);

        ListDirectoryResult directoriesWithExtensions = await ReadPageAsync(
            EntryTypeFilter.Directory, [".txt"], offset: 0, limit: 10);
        Assert.Empty(directoriesWithExtensions.Entries);
        Assert.Null(directoriesWithExtensions.NextOffset);
        Assert.False(directoriesWithExtensions.Partial);

        async Task<ListDirectoryResult> ReadPageAsync(EntryTypeFilter entryType, IReadOnlyList<string>? extensions,
            int offset, int limit)
        {
            PipeReply reply = await handler.ReadAsync(context, new IpcRequest<ListDirectoryRequest>(
                IpcProtocolVersion.Current, Guid.NewGuid(), QueryOperations.ListDirectory,
                new() { RootId = id, EntryType = entryType, Extensions = extensions, Offset = offset, Limit = limit }), default);
            return Assert.IsType<PipeReply.Result<ListDirectoryResult>>(reply).Value;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TreeTraversesExactExcludedDirectoryTombstoneOnlyWhileItsBindingIsStable(bool changeDuringProbe)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long id = await AddReadyRootAsync(factory);
        SqliteIndexRootRepository roots = new(factory);
        var root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(id));
        await roots.ReplaceExclusionsAsync(id, root.PolicyRevision, [new("Hidden", false)], Timestamp);
        await ExecuteBrowseSqlAsync(factory, id, """
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, entry_type, extension,
                indexing_status, extraction_status, is_deleted, volume_file_identity, deleted_at, created_at_fs, modified_at_fs, last_seen_at)
            VALUES ($id, 'Hidden', 'HIDDEN', '', 'Hidden', 'directory', '', 'indexed', 'pending', 1, 'old', $now, $now, $now, $now),
                   ($id, 'Hidden\note.txt', 'HIDDEN\NOTE.TXT', 'HIDDEN', 'note.txt', 'file', '.txt', 'indexed',
                    'pending', 0, 'child', NULL, $now, $now, $now);
            """);

        var probe = new Probe(async (chain, _) =>
        {
            if (chain.Count > 0)
            {
                BrowsePathComponent ancestor = chain[0];
                Assert.True(ancestor.TraversalOnly);
                Assert.True(ancestor.Entry?.Deleted);
                Assert.Null(ancestor.Identity);
                if (changeDuringProbe && chain.Count == 2)
                {
                    await ExecuteBrowseSqlAsync(factory, id,
                        "UPDATE file_entries SET volume_file_identity = 'changed' WHERE root_id = $id AND path_key = 'HIDDEN';");
                }
            }

            return new(BrowseProbeState.Verified, chain.Count);
        });
        var queries = Create(new SqliteDirectoryBrowseReader(factory), probe);
        var tree = Assert.IsType<BrowseResult<BrowseTree>.Found>(
            await queries.TreeAsync([new(id, false, true)], new(id, "", 2, 25), _ => PageSize("", 0), default)).Value;
        if (changeDuringProbe)
        {
            Assert.Empty(tree.Entries);
            Assert.True(tree.Truncated);
        }
        else
        {
            Assert.Equal(@"Hidden\note.txt", Assert.Single(tree.Entries).Entry.Path);
            Assert.False(tree.Truncated);
        }
    }

    [Fact]
    public async Task BrowseSeeksByParentAndDistinguishesACompletePageFromUnavailableEntries()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long id = await AddReadyRootAsync(factory);
        SqliteIndexRootRepository roots = new(factory);
        var root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(id));
        await roots.ReplaceExclusionsAsync(id, root.PolicyRevision, [new(@"Project\skip.txt", false)], Timestamp);
        await ExecuteBrowseSqlAsync(factory, id, """
            WITH records(path, parent, leaf, kind, extension, status, gone, identity) AS (VALUES
              ('Project', '', 'Project', 'directory', '', 'indexed', 0, 'id-p'),
              ('Project\a.TXT', 'PROJECT', 'a.TXT', 'file', '.txt', 'indexed', 0, 'id-a'),
              ('Project\b.txt', 'PROJECT', 'b.txt', 'file', '.txt', 'inaccessible', 0, 'id-b'),
              ('Project\c.txt', 'PROJECT', 'c.txt', 'file', '.txt', 'failed', 0, 'id-c'),
              ('Project\d.txt', 'PROJECT', 'd.txt', 'file', '.txt', 'indexed', 0, NULL),
              ('Project\deleted.txt', 'PROJECT', 'deleted.txt', 'file', '.txt', 'indexed', 1, 'id-d'),
              ('Project\dir.txt', 'PROJECT', 'dir.txt', 'directory', '.txt', 'indexed', 0, 'id-dir'),
              ('Project\skip.txt', 'PROJECT', 'skip.txt', 'file', '.txt', 'indexed', 0, 'id-e'))
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, entry_type, extension,
                indexing_status, extraction_status, is_deleted, volume_file_identity, deleted_at, created_at_fs, modified_at_fs, last_seen_at)
            SELECT $id, path, upper(path), parent, leaf, kind, extension, status, 'pending', gone, identity,
                CASE WHEN gone = 1 THEN $now END, $now, $now, $now FROM records;
            """);

        await using (var lease = await factory.OpenReaderAsync())
        await using (var explain = lease.Connection.CreateCommand())
        {
            explain.CommandText = "EXPLAIN QUERY PLAN " + SqliteDirectoryBrowseReader.ReadChildrenSql;
            explain.Parameters.AddWithValue("$root", id);
            explain.Parameters.AddWithValue("$parent", "PROJECT");
            explain.Parameters.AddWithValue("$after", "");
            explain.Parameters.AddWithValue("$limit", 25);
            await using var rows = await explain.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            Assert.Contains("SEARCH file_entries USING INDEX entries_by_parent_path_key", rows.GetString(3));
            Assert.False(await rows.ReadAsync());
        }

        await using (var lease = await factory.OpenReaderAsync())
        await using (var explain = lease.Connection.CreateCommand())
        {
            explain.CommandText = "EXPLAIN QUERY PLAN " + SqliteDirectoryBrowseReader.ReadPageCandidatesSql;
            explain.Parameters.AddWithValue("$root", id);
            explain.Parameters.AddWithValue("$parent", "PROJECT");
            explain.Parameters.AddWithValue("$floor", 0);
            explain.Parameters.AddWithValue("$type", DBNull.Value);
            explain.Parameters.AddWithValue("$has_extensions", 0);
            explain.Parameters.AddWithValue("$extensions", "[]");
            explain.Parameters.AddWithValue("$limit", 2);
            explain.Parameters.AddWithValue("$offset", 1);
            await using var rows = await explain.ExecuteReaderAsync();
            bool usesParentIndex = false;
            while (await rows.ReadAsync())
            {
                usesParentIndex |= rows.GetString(3).Contains("SEARCH candidate USING INDEX entries_by_parent_path_key",
                    StringComparison.Ordinal);
            }

            Assert.True(usesParentIndex);
        }

        var queries = Create(new SqliteDirectoryBrowseReader(factory));
        IpcRootGrant[] grants = [new(id, false, true)];
        BrowsePageRequest request = new(id, "project", null, [".TXT", ".txt"], 25, 0, null);
        var page = Assert.IsType<BrowseResult<BrowsePage>.Found>(await queries.ListAsync(grants, request, PageSize, default)).Value;
        Assert.Equal("Project", page.Path);
        Assert.Equal(["a.TXT", "c.txt"], page.Entries.Select(entry => entry.Name));
        Assert.True(page.Partial);
        Assert.Null(page.NextOffset);

        var afterUnavailable = Assert.IsType<BrowseResult<BrowsePage>.Found>(
            await queries.ListAsync(grants, request with { Limit = 1, Offset = 1 }, PageSize, default)).Value;
        Assert.Empty(afterUnavailable.Entries);
        Assert.True(afterUnavailable.Partial);
        Assert.Equal(2, afterUnavailable.NextOffset);

        await ExecuteBrowseSqlAsync(factory, id, """
            UPDATE file_entries SET indexing_status = 'indexed' WHERE root_id = $id AND path_key = 'PROJECT\B.TXT';
            """);
        var missingIdentity = Assert.IsType<BrowseResult<BrowsePage>.Found>(
            await queries.ListAsync(grants, request, PageSize, default)).Value;
        Assert.Equal(["a.TXT", "b.txt", "c.txt"], missingIdentity.Entries.Select(entry => entry.Name));
        Assert.True(missingIdentity.Partial);

        var empty = Assert.IsType<BrowseResult<BrowsePage>.Found>(
            await queries.ListAsync(grants, request with { Path = @"project\dir.txt" }, PageSize, default)).Value;
        Assert.Empty(empty.Entries);
        Assert.False(empty.Partial);
        foreach (string path in new[] { @"project\a.txt", @"project\deleted.txt", @"project\missing" })
        {
            Assert.Equal(new BrowseResult<BrowsePage>.Failed(BrowseIssue.EntryNotFound, id),
                await queries.ListAsync(grants, request with { Path = path }, PageSize, default));
        }
    }

    [Fact]
    public async Task BrowseAllowsTheOffsetCeilingOnlyWithAProvablyExhaustedPage()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long id = await AddReadyRootAsync(factory);
        await SeedBrowseRowsAsync(factory, id, 10001, ".txt");
        var queries = Create(new SqliteDirectoryBrowseReader(factory));
        IpcRootGrant[] grants = [new(id, false, true)];
        BrowsePageRequest request = new(id, "", null, null, 100, 9950, null);
        var first = Assert.IsType<BrowseResult<BrowsePage>.Found>(await queries.ListAsync(grants, request, PageSize, default)).Value;
        Assert.Equal(50, first.Entries.Count);
        Assert.Equal(10000, first.NextOffset);
        var last = request with { Offset = 10000, Limit = 1 };
        var terminal = Assert.IsType<BrowseResult<BrowsePage>.Found>(await queries.ListAsync(grants, last, PageSize, default)).Value;
        Assert.Equal("010001.txt", Assert.Single(terminal.Entries).Name);
        Assert.Null(terminal.NextOffset);

        await ExecuteBrowseSqlAsync(factory, id, """
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, entry_type, extension,
                volume_file_identity, indexing_status, extraction_status, created_at_fs, modified_at_fs, last_seen_at)
            VALUES ($id, '010002.txt', '010002.TXT', '', '010002.txt', 'file', '.txt', 'id', 'indexed', 'pending', $now, $now, $now);
            """);
        Assert.Equal(new BrowseResult<BrowsePage>.Failed(BrowseIssue.TooLarge, id),
            await queries.ListAsync(grants, last, PageSize, default));
    }

    [Fact]
    public async Task BrowsePageDoesNotFailRawCapWhenItsMatchingPageIsAlreadyAvailable()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long id = await AddReadyRootAsync(factory);
        await SeedBrowseRowsAsync(factory, id, 20_000, ".txt");
        var queries = Create(new SqliteDirectoryBrowseReader(factory));

        var page = Assert.IsType<BrowseResult<BrowsePage>.Found>(
            await queries.ListAsync([new(id, false, true)], new(id, "", null, [".txt"], 25, 0, null),
                PageSize, default)).Value;
        Assert.Equal(25, page.Entries.Count);
        Assert.Equal(25, page.NextOffset);
    }

    [Theory]
    [InlineData(12000, ".log", null)]
    [InlineData(16385, ".log", BrowseIssue.TooLarge)]
    [InlineData(16385, ".txt", BrowseIssue.Busy)]
    public async Task BrowseDifferentiatesStableFilterAndTransientFloorExhaustion(int count, string extension, BrowseIssue? issue)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long id = await AddReadyRootAsync(factory);
        await SeedBrowseRowsAsync(factory, id, count, extension);
        if (issue == BrowseIssue.Busy)
        {
            await ExecuteBrowseSqlAsync(factory, id, """
                UPDATE index_roots SET status = 'scanning', scan_generation = 1, visible_generation_floor = 1 WHERE id = $id;
                """);
        }

        var queries = Create(new SqliteDirectoryBrowseReader(factory));
        var result = await queries.ListAsync([new(id, false, true)], new(id, "", null, [".txt"], 25, 0, null), PageSize, default);
        if (issue is { } expected)
        {
            Assert.Equal(new BrowseResult<BrowsePage>.Failed(expected, id), result);
        }
        else
        {
            var page = Assert.IsType<BrowseResult<BrowsePage>.Found>(result).Value;
            Assert.Empty(page.Entries);
            Assert.False(page.Partial);
            Assert.Null(page.NextOffset);
        }
    }

    private static Task SeedBrowseRowsAsync(SqliteConnectionFactory factory, long rootId, int count, string extension) =>
        ExecuteBrowseSqlAsync(factory, rootId, """
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i < $count),
              names(name) AS (SELECT printf('%06d', i) || $extension FROM n)
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, entry_type, extension,
                volume_file_identity, indexing_status, extraction_status, created_at_fs, modified_at_fs, last_seen_at)
            SELECT $id, name, upper(name), '', name, 'file', $extension, 'identity', 'indexed', 'pending', $now, $now, $now FROM names;
            """, ("$count", count), ("$extension", extension));

    private static async Task ExecuteBrowseSqlAsync(SqliteConnectionFactory factory, long rootId, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var lease = await factory.OpenWriterAsync();
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", rootId);
        command.Parameters.AddWithValue("$now", UtcTimestamp.Format(Timestamp));
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }
}
