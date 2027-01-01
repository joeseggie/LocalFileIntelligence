using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Search;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService.Ipc;
using static LocalFileIntelligence.IntegrationTests.ContentSearchFixture;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using static LocalFileIntelligence.IntegrationTests.SqliteFileEntryRepositoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class MetadataSearchQueriesTests
{
    [WindowsFact]
    public async Task DeepPageProbesOnlyConsumedCandidatesAndCanContinueAtTheCeiling()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "metadata-window", content: false);
        await AddBatchAsync(store, root.Id, 10_002, "synthetic");
        List<string> probed = [];
        Probe probe = new((_, chain, _) =>
        {
            if (chain.Count > 0)
            {
                probed.Add(chain[^1].Path);
            }

            return Task.FromResult(chain.LastOrDefault()?.Name == "bulk-010000.txt"
                ? new BrowseProbeResult(BrowseProbeState.EntryUnavailable, 0)
                : new BrowseProbeResult(BrowseProbeState.Verified, chain.Count));
        });

        var query = new MetadataSearchRequest("bulk", null, null, 25, 9_999, null);
        var first = await PageAsync(store, query, probe);
        Assert.Empty(first.Entries);
        Assert.True(first.Partial);
        Assert.Equal(10_000, first.NextOffset);
        Assert.Equal(["bulk-010000.txt"], probed);

        probed.Clear();
        var last = await PageAsync(store, query with { Offset = 10_000 }, probe);
        Assert.Equal(["bulk-010001.txt", "bulk-010002.txt"], last.Entries.Select(entry => entry.Path));
        Assert.Equal(["bulk-010001.txt", "bulk-010002.txt"], probed);
        Assert.False(last.Partial);
        Assert.Null(last.NextOffset);
        Assert.Equal(MetadataSearchIssue.TooLarge, Assert.IsType<MetadataSearchOutcome.Failure>(
            await SearchAsync(store, query with { Offset = 10_000, Limit = 1 })).Issue);
    }

    [WindowsTheory]
    [InlineData("missing", true, false)]
    [InlineData("tombstone", true, false)]
    [InlineData("floor", true, false)]
    [InlineData("excluded", true, false)]
    [InlineData("recursive", false, false)]
    [InlineData("exact", false, true)]
    public async Task AncestorVisibilityControlsWhetherTheCandidateIsConsumedOrVisible(string condition, bool partial, bool visible)
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "metadata-parent");
        await ExecuteAsync(store, "UPDATE index_roots SET scan_generation=1, visible_generation_floor=1 WHERE id=$root;",
            ("$root", root.Id));
        if (condition != "missing")
        {
            await AddMetadataEntryAsync(store, root.Id, "parent", true, condition == "floor" ? 0 : 1);
            switch (condition)
            {
                case "tombstone":
                    await ExecuteAsync(store, "UPDATE file_entries SET is_deleted=1, deleted_at=$stamp WHERE name='parent';", ("$stamp", Stamp));
                    break;
                case "excluded":
                    await ExecuteAsync(store, "UPDATE file_entries SET indexing_status='excluded' WHERE name='parent';");
                    break;
                case "recursive" or "exact":
                    await InsertRawExclusionAsync(store, root.Id, "parent", recursive: condition == "recursive");
                    break;
            }
        }

        long leaf = await AddMetadataEntryAsync(store, root.Id, @"parent\a-match.txt", generation: 1);
        long other = await AddMetadataEntryAsync(store, root.Id, "z-match.txt", generation: 1);
        var page = await PageAsync(store, new("match", null, null, 1, 0, null));
        Assert.Equal(partial, page.Partial);
        if (partial)
        {
            Assert.Empty(page.Entries);
        }
        else
        {
            Assert.Equal(visible ? leaf : other, Assert.Single(page.Entries).Id);
        }

        Assert.Equal(partial || visible ? 1 : (int?)null, page.NextOffset);
    }

    [WindowsFact]
    public async Task ChangedAncestorWithUnchangedLeafIsWithheldAfterNativeVerification()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "metadata-ancestor");
        long parent = await AddMetadataEntryAsync(store, root.Id, "parent", directory: true);
        await AddMetadataEntryAsync(store, root.Id, @"parent\match.txt");
        Probe probe = new(async (_, chain, _) =>
        {
            if (chain.Count > 0)
            {
                await ExecuteAsync(store, "UPDATE file_entries SET volume_file_identity='changed' WHERE id=$parent;", ("$parent", parent));
            }

            return new(BrowseProbeState.Verified, chain.Count);
        });

        var page = await PageAsync(store, new("match", null, null, 25, 0, null), probe);
        Assert.Empty(page.Entries);
        Assert.True(page.Partial);
    }

    [WindowsTheory]
    [InlineData(BrowseProbeState.RootUnavailable, MetadataSearchIssue.Unavailable)]
    [InlineData(BrowseProbeState.Busy, MetadataSearchIssue.Busy)]
    public async Task FailedLiveRootBindingWithholdsEvenAnEmptyPage(BrowseProbeState probeState, MetadataSearchIssue expected)
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "metadata-binding", content: false);
        Probe probe = new((registration, chain, _) =>
        {
            Assert.Equal(root.Id, registration.Id);
            Assert.Empty(chain);
            return Task.FromResult(new BrowseProbeResult(probeState));
        });

        var result = await SearchAsync(store, new("no hits", null, null, 25, 0, null), probe);
        Assert.Equal(expected, Assert.IsType<MetadataSearchOutcome.Failure>(result).Issue);
    }

    [WindowsFact]
    public async Task StorageOverlapIsExcludedBeforeTheCandidateWindowAndCannotBeSelected()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var usable = await AddRootAsync(store, "metadata-usable");
        var overlapping = await AddRootAsync(store, "metadata-overlapping");
        long file = await AddMetadataEntryAsync(store, usable.Id, "z-match.txt");
        await AddMetadataEntryAsync(store, overlapping.Id, "a-match.txt");
        List<(long RootId, int Components)> probes = [];
        Probe probe = new((root, chain, _) =>
        {
            probes.Add((root.Id, chain.Count));
            return Task.FromResult(new BrowseProbeResult(BrowseProbeState.Verified, chain.Count));
        });

        var request = new MetadataSearchRequest("match", null, null, 1, 0, null);
        var page = Assert.IsType<MetadataSearchOutcome.Page>(await SearchAsync(store, request, probe, OverlapsStorage));
        Assert.Equal(file, Assert.Single(page.Entries).Id);
        Assert.True(page.Partial);
        Assert.Null(page.NextOffset);
        Assert.Equal([(usable.Id, 0), (usable.Id, 1)], probes);

        var rejected = await SearchAsync(store, request with { RootIds = [usable.Id, overlapping.Id] }, probe, OverlapsStorage);
        Assert.Equal(MetadataSearchIssue.Unavailable, Assert.IsType<MetadataSearchOutcome.Failure>(rejected).Issue);
        Assert.Equal(2, probes.Count);

        bool OverlapsStorage(IndexRoot root) => root.Id == overlapping.Id;
    }

    [WindowsFact]
    public async Task EmptyTermsDoNotMatchAllAndTheLimitUsesDistinctNormalizedTerms()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "metadata-terms");
        long id = await AddMetadataEntryAsync(store, root.Id, "literal.txt");
        var request = new MetadataSearchRequest(" \0\t", null, null, 25, 0, null);
        Assert.Empty((await PageAsync(store, request)).Entries);
        Assert.Equal(id, Assert.Single((await PageAsync(store, request with
        {
            Query = string.Join(' ', Enumerable.Repeat("literal LITERAL", 33)),
        })).Entries).Id);
        Assert.Equal(MetadataSearchIssue.TooLarge, Assert.IsType<MetadataSearchOutcome.Failure>(await SearchAsync(store,
            request with { Query = string.Join(' ', Enumerable.Range(1, 33).Select(value => $"term{value}")) })).Issue);
    }

    [WindowsFact]
    public async Task EncodedPrefixNeverSkipsADeferredPath()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "metadata-size");
        string parent = new('\u754c', 230);
        await AddMetadataEntryAsync(store, root.Id, parent, directory: true);
        List<string> paths = [];
        for (int index = 0; index < 60; index++)
        {
            string path = $@"{parent}\match-{index:D2}-{parent}.txt";
            paths.Add(path);
            await AddMetadataEntryAsync(store, root.Id, path);
        }

        var grants = await ReadGrantsAsync(store);
        MetadataSearchHandler handler = new(new(new SqliteMetadataSearchReader(store), new Probe(),
            static _ => false, TimeProvider.System, TimeSpan.FromSeconds(5)));
        var context = new PipeRequestContext(Guid.NewGuid(), QueryCredential.Id, IpcEndpoint.Query, grants, QueryCredential,
            IpcVersionPolicy.Default);
        List<string> returned = [];
        int offset = 0;
        while (true)
        {
            var reply = await handler.ReadAsync(context, new IpcRequest<SearchFilesRequest>(new(1, 0), Guid.NewGuid(),
                QueryOperations.SearchFiles, new() { Query = "match", Limit = 100, Offset = offset }), default);
            var page = Assert.IsType<PipeReply.Result<SearchFilesResult>>(reply).Value;
            Assert.True(BrowseSize.Fits(page));
            Assert.False(page.Partial);
            Assert.NotEmpty(page.Entries);
            returned.AddRange(page.Entries.Select(entry => entry.RelativePath));
            if (page.NextOffset is not { } next)
            {
                break;
            }

            Assert.Equal(returned.Count, next);
            Assert.InRange(next, offset + 1, paths.Count - 1);
            offset = next;
        }

        Assert.True(offset > 0);
        Assert.Equal(paths, returned);
    }

    internal static async Task<MetadataSearchOutcome.Page> PageAsync(SqliteConnectionFactory store, MetadataSearchRequest request,
        IBrowsePathVerifier? probe = null) => Assert.IsType<MetadataSearchOutcome.Page>(await SearchAsync(store, request, probe));

    internal static async Task<IReadOnlyList<IpcRootGrant>> ReadGrantsAsync(SqliteConnectionFactory store) =>
        Assert.IsAssignableFrom<IReadOnlyList<IpcRootGrant>>(
            await new SqliteIpcAuthorizationReader(store).ReadCurrentGrantsAsync(QueryCredential, default));

    private static async Task<MetadataSearchOutcome> SearchAsync(SqliteConnectionFactory store, MetadataSearchRequest request,
        IBrowsePathVerifier? probe = null, Func<IndexRoot, bool>? overlapsStorage = null)
    {
        MetadataSearchQueries search = new(new SqliteMetadataSearchReader(store), probe ?? new Probe(), overlapsStorage ?? (_ => false),
            TimeProvider.System, TimeSpan.FromSeconds(5));
        return await search.SearchAsync(QueryCredential, await ReadGrantsAsync(store), request, static _ => static _ => true, default);
    }

    internal static async Task<long> AddMetadataEntryAsync(SqliteConnectionFactory store, long root, string path,
        bool directory = false, long generation = 0)
    {
        string key = IndexEntryPath.NormalizeKey(path);
        int separator = path.LastIndexOf('\\');
        string name = path[(separator + 1)..];
        await using var lease = await store.OpenWriterAsync();
        await using var command = lease.Connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension, entry_type,
                created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status, volume_file_identity, last_seen_generation)
            VALUES ($root, $path, $key, $parent, $name, $extension, $type, $stamp, $stamp, $stamp, 'pending', 'indexed', $key, $generation)
            RETURNING id;
            """;
        Bind(command, [("$root", root), ("$path", path), ("$key", key), ("$parent", separator < 0 ? "" : key[..separator]),
            ("$name", name), ("$extension", directory ? "" : Path.GetExtension(name).ToLowerInvariant()),
            ("$type", directory ? "directory" : "file"), ("$stamp", Stamp), ("$generation", generation)]);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }
}
