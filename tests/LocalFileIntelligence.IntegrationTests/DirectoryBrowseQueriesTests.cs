using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.WindowsService.Ipc;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class DirectoryBrowseQueriesTests
{
    private static readonly IpcRootGrant[] Grants = [new(1, AllowsContent: true, RootEnabled: true)];
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DeepBrowseStreamsChildrenAndAccountsForTheBaseChain()
    {
        List<BrowseEntry> entries = [];
        string path = "";
        for (int i = 0; i < 20; i++)
        {
            path = path.Length == 0 ? new string('a', 250) : path + "\\" + new string('a', 250);
            entries.Add(Entry(i + 1, path, IndexEntryType.Directory));
        }

        for (int i = 0; i < 100; i++)
        {
            entries.Add(Entry(i + 21, path + "\\" + i.ToString("D3") + ".txt"));
        }

        Snapshot store = new([.. entries]);
        var result = Assert.IsType<BrowseResult<BrowsePage>.Found>(
            await Create(store).ListAsync(Grants, new(1, path, null, null, 100, 0, null), PageSize, default)).Value;
        int baseCharacters = entries.Take(20).Sum(static entry => entry.Path.Length);
        Assert.NotEmpty(result.Entries);
        Assert.True(result.Entries.Count < 100);
        Assert.True(baseCharacters + result.Entries.Sum(static entry => entry.Path.Length) <= 256 * 1024);
        Assert.Equal(result.Entries.Count + 1, store.PageRowsMaterialized);
        Assert.Equal(result.Entries.Count, result.NextOffset);
    }

    [Fact]
    public async Task OffsetPageMaterializesOnlyItsMatchingRows()
    {
        Snapshot store = new([.. Enumerable.Range(1, 10_000).Select(index => Entry(index, $"{index:D5}.txt"))]);
        var result = Assert.IsType<BrowseResult<BrowsePage>.Found>(
            await Create(store).ListAsync(Grants, new(1, "", null, [".txt"], 25, 9_999, null),
                PageSize, default)).Value;

        Assert.Equal("10000.txt", Assert.Single(result.Entries).Name);
        Assert.Null(result.NextOffset);
        Assert.Equal(1, store.PageRowsMaterialized);
    }

    [Theory]
    [InlineData(0, new int[] { 128 })]
    [InlineData(300, new int[] { 128, 256, 512 })]
    public async Task PageSummaryExpandsOnlyUntilItsLookaheadIsAvailable(int nonmatching, int[] expectedWindows)
    {
        Snapshot store = new([.. Enumerable.Range(1, 1_000).Select(index =>
            Entry(index, $"{index:D5}" + (index <= nonmatching ? ".log" : ".txt")))]);

        var page = Assert.IsType<BrowseResult<BrowsePage>.Found>(
            await Create(store).ListAsync(Grants, new(1, "", null, [".txt"], 25, 0, null), PageSize, default)).Value;

        Assert.Equal(25, page.Entries.Count);
        Assert.Equal(25, page.NextOffset);
        Assert.Equal(expectedWindows, store.SummaryWindows);
        Assert.Equal(26, store.PageRowsMaterialized);
    }

    [Fact]
    public async Task OversizedBaseChainFailsBeforeBrowsingOrProbing()
    {
        List<BrowseEntry> entries = [];
        string path = "";
        for (int i = 0; i < 50; i++)
        {
            path = path.Length == 0 ? new string('a', 250) : path + "\\" + new string('a', 250);
            entries.Add(Entry(i + 1, path, IndexEntryType.Directory));
        }

        Snapshot store = new([.. entries]);
        DirectoryBrowseQueries queries = Create(store, new Probe((_, _) => throw new InvalidOperationException()));
        Assert.Equal(new BrowseResult<BrowsePage>.Failed(BrowseIssue.TooLarge, 1),
            await queries.ListAsync(Grants, new(1, path, null, null, 25, 0, null), PageSize, default));
        Assert.Equal(new BrowseResult<BrowseEntry>.Failed(BrowseIssue.TooLarge, 1),
            await queries.MetadataAsync(Grants, 50, default));
        Assert.Equal(0, store.ChildRowsRead);
    }

    [Fact]
    public async Task GrantAndPathChecksPrecedeTheIndexReadAndStrictRevisionIsCheckedAtAdmission()
    {
        Snapshot store = new();
        DirectoryBrowseQueries queries = Create(store, new Probe((_, _) => throw new InvalidOperationException()));
        BrowsePageRequest request = new(1, @"..\x", null, null, 25, 0, null);
        Assert.Equal(new BrowseResult<BrowsePage>.Failed(BrowseIssue.RootNotFound),
            await queries.ListAsync([], request, PageSize, default));
        Assert.Equal(new BrowseResult<BrowsePage>.Failed(BrowseIssue.RootDisabled, 1),
            await queries.ListAsync([Grants[0] with { RootEnabled = false }], request, PageSize, default));

        BrowseRoot ready = store.Root;
        store.Root = ready with { Registration = ready.Registration with { Status = IndexRootStatus.Offline } };
        foreach (string path in new[] { @"a\..\b", @"C:\outside", @"a:stream", @"\\?\C:\outside", "NUL.txt" })
        {
            Assert.Equal(new BrowseResult<BrowsePage>.Failed(BrowseIssue.InvalidPath),
                await queries.ListAsync(Grants, request with { Path = path }, PageSize, default));
        }

        Assert.Equal(0, store.Reads);
        store.Root = ready;
        Assert.Equal(new BrowseResult<BrowsePage>.Failed(BrowseIssue.Busy, 1),
            await queries.ListAsync(Grants, request with { Path = "", ExpectedRevision = 19 }, PageSize, default));
    }

    [Theory]
    [InlineData(BrowseProbeState.Verified, 0, false)]
    [InlineData(BrowseProbeState.EntryUnavailable, 1, false)]
    [InlineData(BrowseProbeState.Verified, 3, true)]
    [InlineData(BrowseProbeState.EntryUnavailable, -1, true)]
    public async Task ImpossibleProbeCountsFailClosed(BrowseProbeState state, int verified, bool child)
    {
        Snapshot store = new(Entry(1, "Folder", IndexEntryType.Directory), Entry(2, @"Folder\note.txt"));
        DirectoryBrowseQueries queries = Create(store, new Probe((chain, _) => chain.Count == (child ? 2 : 1)
            ? Task.FromResult(new BrowseProbeResult(state, verified))
            : Verified(chain)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => queries.TreeAsync(Grants, new(1, "Folder", 1, 25), TreeSize, default));
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public async Task FreshReadWithholdsAPageIfTheRootBecomesCacheFenced()
    {
        Snapshot store = new(Entry(1, "note.txt"));
        DirectoryBrowseQueries queries = Create(store, new Probe((chain, _) =>
        {
            if (chain.Count > 0)
            {
                store.Root = store.Root with { Registration = store.Root.Registration with { CacheState = RootCacheState.Invalidated } };
            }

            return Verified(chain);
        }));

        Assert.Equal(new BrowseResult<BrowsePage>.Failed(BrowseIssue.Unavailable, 1),
            await queries.ListAsync(Grants, new(1, "", null, null, 25, 0, null), PageSize, default));
    }

    [Fact]
    public async Task TreeOrdersLevelsByFullChildKeyAndTestsOnlyVisibleChildrenAtTheDepthBoundary()
    {
        Snapshot store = new(
            Entry(1, "A", IndexEntryType.Directory), Entry(2, "A!", IndexEntryType.Directory),
            Entry(3, @"A\Z"), Entry(4, @"A!\Y"), Entry(5, @"A!\hidden") with { Deleted = true });
        DirectoryBrowseQueries queries = Create(store);

        var shallow = Tree(await queries.TreeAsync(Grants, new(1, "", 1, 200), TreeSize, default));
        Assert.True(shallow.Truncated);
        Assert.Equal(["A", "A!"], shallow.Entries.Select(node => node.Entry.Path));

        var exact = Tree(await queries.TreeAsync(Grants, new(1, "", 2, 4), TreeSize, default));
        Assert.False(exact.Truncated);
        Assert.Equal([("A", 1), ("A!", 1), (@"A!\Y", 2), (@"A\Z", 2)],
            exact.Entries.Select(node => (node.Entry.Path, node.Depth)));
        var capped = Tree(await queries.TreeAsync(Grants, new(1, "", 2, 3), TreeSize, default));
        Assert.True(capped.Truncated);
        Assert.Equal(exact.Entries.Take(3), capped.Entries);

        store.Rules = new([new(@"A\Z", false), new(@"A!\Y", false)]);
        Assert.False(Tree(await queries.TreeAsync(Grants, new(1, "", 1, 2), TreeSize, default)).Truncated);
    }

    [Fact]
    public async Task TreeAllowsOneThousandEntryProbesInAdditionToTheBaseProbe()
    {
        Snapshot store = new([.. Enumerable.Range(1, 1_000).Select(index => Entry(index, $"{index:D4}.txt"))]);
        int baseProbes = 0;
        int entryProbes = 0;
        DirectoryBrowseQueries queries = Create(store, new Probe((chain, _) =>
        {
            if (chain.Count == 0)
            {
                baseProbes++;
            }
            else
            {
                entryProbes++;
            }

            return Verified(chain);
        }));

        var tree = Tree(await queries.TreeAsync(Grants, new(1, "", 1, 1_000), TreeSize, default));

        Assert.False(tree.Truncated);
        Assert.Equal(1_000, tree.Entries.Count);
        Assert.Equal(Enumerable.Range(1, 1_000).Select(index => $"{index:D4}.txt"),
            tree.Entries.Select(node => node.Entry.Path));
        Assert.Equal(1, baseProbes);
        Assert.Equal(1_000, entryProbes);
    }

    [Fact]
    public async Task TreeProbeLimitCountsTraversalOnlyExactExcludedDirectoriesAndKeepsVerifiedPrefix()
    {
        BrowseEntry[] visible = [.. Enumerable.Range(1, 999).Select(index => Entry(index, $"{index:D4}.txt"))];
        Snapshot store = new([.. visible,
            Entry(1_000, @"Z-hidden\note-a.txt"),
            Entry(1_001, @"Z-hidden\note-b.txt")]);
        store.Rules = new([new("Z-hidden", Recursive: false)]);
        int baseProbes = 0;
        int entryProbes = 0;
        int traversalOnlyProbes = 0;
        DirectoryBrowseQueries queries = Create(store, new Probe((chain, _) =>
        {
            if (chain.Count == 0)
            {
                baseProbes++;
            }
            else
            {
                entryProbes++;
                if (chain[^1] is { Path: "Z-hidden", TraversalOnly: true, Entry: null, Identity: null })
                {
                    traversalOnlyProbes++;
                }
            }

            return Verified(chain);
        }));

        var tree = Tree(await queries.TreeAsync(Grants, new(1, "", 2, 1_000), TreeSize, default));

        Assert.True(tree.Truncated);
        Assert.Equal(visible.Select(entry => entry.Path), tree.Entries.Select(node => node.Entry.Path));
        Assert.DoesNotContain(tree.Entries, node => node.Entry.Path.StartsWith("Z-hidden\\", StringComparison.Ordinal));
        Assert.Equal(1, baseProbes);
        Assert.Equal(1_000, entryProbes);
        Assert.Equal(1, traversalOnlyProbes);
    }

    [Fact]
    public async Task ExactExcludedDirectoryWithoutAnEntryAllowsOnlyItsEligibleChildren()
    {
        Snapshot store = new(Entry(2, @"Hidden\note.txt"));
        store.Rules = new([new("Hidden", Recursive: false)]);
        DirectoryBrowseQueries queries = Create(store, new Probe((chain, _) =>
        {
            if (chain.Count > 0)
            {
                Assert.Contains(chain, component => component.Key == "HIDDEN" && component.TraversalOnly
                    && component.Entry is null && component.Identity is null);
            }

            return Verified(chain);
        }));

        var page = Assert.IsType<BrowseResult<BrowsePage>.Found>(
            await queries.ListAsync(Grants, new(1, "Hidden", null, null, 25, 0, null), PageSize, default)).Value;
        Assert.Equal(@"Hidden\note.txt", Assert.Single(page.Entries).Path);
        Assert.Equal("Hidden", page.Path);

        var metadata = Assert.IsType<BrowseResult<BrowseEntry>.Found>(
            await queries.MetadataAsync(Grants, 2, default)).Value;
        Assert.Equal(@"Hidden\note.txt", metadata.Path);

        var tree = Tree(await queries.TreeAsync(Grants, new(1, "", 2, 25), TreeSize, default));
        var child = Assert.Single(tree.Entries);
        Assert.Equal(@"Hidden\note.txt", child.Entry.Path);
        Assert.Equal(2, child.Depth);
        Assert.False(tree.Truncated);
    }

    [Fact]
    public async Task MissingExactExcludedDirectoryWithoutEligibleChildrenDoesNotTruncateTree()
    {
        Snapshot store = new();
        store.Rules = new([new("Missing", Recursive: false)]);
        DirectoryBrowseQueries queries = Create(store, new Probe((chain, _) =>
        {
            Assert.Empty(chain);
            return Verified(chain);
        }));

        var tree = Tree(await queries.TreeAsync(Grants, new(1, "", 1, 25), TreeSize, default));
        Assert.Empty(tree.Entries);
        Assert.False(tree.Truncated);
    }

    [Fact]
    public async Task MissingExactExcludedAncestorWithEligibleChildMarksTreeTruncated()
    {
        Snapshot store = new(Entry(2, @"Missing\note.txt"));
        store.Rules = new([new("Missing", Recursive: false)]);
        DirectoryBrowseQueries queries = Create(store, new Probe((chain, _) => chain.Count == 0
            ? Verified(chain)
            : Task.FromResult(new BrowseProbeResult(BrowseProbeState.EntryUnavailable, 0))));

        var tree = Tree(await queries.TreeAsync(Grants, new(1, "", 2, 25), TreeSize, default));
        Assert.Empty(tree.Entries);
        Assert.True(tree.Truncated);
    }

    [Fact]
    public async Task FreshnessRejectsAnExactExcludedAncestorThatAppearsDuringProbe()
    {
        Snapshot store = new(Entry(2, @"Hidden\note.txt"));
        store.Rules = new([new("Hidden", Recursive: false)]);
        DirectoryBrowseQueries queries = Create(store, new Probe((chain, _) =>
        {
            if (chain[^1].Entry?.Id == 2)
            {
                store.Rows[0] = Entry(1, "Hidden", IndexEntryType.Directory) with
                {
                    IndexingStatus = FileEntryIndexingStatus.Excluded,
                };
            }

            return Verified(chain);
        }));

        Assert.Equal(new BrowseResult<BrowsePage>.Failed(BrowseIssue.EntryNotFound, 1),
            await queries.ListAsync(Grants, new(1, "Hidden", null, null, 25, 0, null), PageSize, default));
    }

    [Fact]
    public async Task FreshVisibilityPrunesDescendantsWithoutRejectingAnUnrelatedRevisionBump()
    {
        Snapshot store = new(
            Entry(1, "A", IndexEntryType.Directory), Entry(2, @"A\child.txt"), Entry(3, "B.txt"));
        DirectoryBrowseQueries queries = Create(store, new Probe((chain, _) =>
        {
            if (chain.Count == 2)
            {
                store.Root = store.Root with
                {
                    Registration = store.Root.Registration with
                    {
                        IndexRevision = 21,
                        Status = IndexRootStatus.Scanning,
                    }
                };
                store.Rows[0] = store.Rows[0] with { Identity = "replacement" };
            }

            return Verified(chain);
        }));

        var tree = Tree(await queries.TreeAsync(Grants, new(1, "", 3, 10), TreeSize, default));
        Assert.Equal("B.txt", Assert.Single(tree.Entries).Entry.Path);
        Assert.True(tree.Truncated);
        Assert.Equal(2, store.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FreshReadWithholdsMetadataChangedDuringTheProbe(bool changePolicy)
    {
        Snapshot store = new(Entry(1, "note.txt"));
        DirectoryBrowseQueries queries = Create(store, new Probe((chain, _) =>
        {
            if (changePolicy)
            {
                store.Root = store.Root with { Registration = store.Root.Registration with { PolicyRevision = 2 } };
            }
            else
            {
                store.Rows[0] = store.Rows[0] with { Revision = 2 };
            }

            return Verified(chain);
        }));
        Assert.Equal(new BrowseResult<BrowseEntry>.Failed(BrowseIssue.Busy, 1), await queries.MetadataAsync(Grants, 1, default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrowseDeadlineWithholdsPageButEarlierTreeCutoffKeepsVerifiedPrefix(bool tree)
    {
        TestClock clock = new();
        Snapshot store = new(Entry(1, "A.txt"), Entry(2, "B.txt"));
        TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DirectoryBrowseQueries queries = Create(store, new Probe(async (chain, token) =>
        {
            if (chain is [{ Entry.Id: 2 }])
            {
                waiting.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return new(BrowseProbeState.Verified, chain.Count);
        }), clock);

        if (tree)
        {
            var read = queries.TreeAsync(Grants, new(1, "", 3, 200), TreeSize, default);
            await waiting.Task.WaitAsync(Budget);
            clock.Advance(TimeSpan.FromSeconds(4));
            var result = Tree(await read.WaitAsync(Budget));
            Assert.Equal("A.txt", Assert.Single(result.Entries).Entry.Path);
            Assert.True(result.Truncated);
            Assert.Equal(2, store.Reads);
        }
        else
        {
            var read = queries.ListAsync(Grants, new(1, "", null, null, 25, 0, null), PageSize, default);
            await waiting.Task.WaitAsync(Budget);
            clock.Advance(Budget);
            Assert.Equal(new BrowseResult<BrowsePage>.Failed(BrowseIssue.Busy, 1), await read.WaitAsync(Budget));
            Assert.Equal(1, store.Reads);
        }
    }

    [Fact]
    public async Task ComponentCapWithholdsThePageWithoutRetryAndKeepsTheVerifiedTreePrefix()
    {
        string[] paths = Enumerable.Range(1, 127).Select(i => string.Join('\\', Enumerable.Repeat("d", i))).ToArray();
        BrowseEntry[] children = Enumerable.Range(100, 100).Select(i => Entry(i + 100, $@"{paths[^1]}\{i}.txt")).ToArray();
        Snapshot store = new([.. paths.Select((path, i) => Entry(i + 1, path, IndexEntryType.Directory)), .. children]);
        store.Root = store.Root with
        {
            Registration = store.Root.Registration with { Path = @"C:\" + string.Join('\\', Enumerable.Repeat("r", 48)) },
        };
        DirectoryBrowseHandler handler = new(Create(store, clock: new TestClock()));
        PipeRequestContext context = new(Guid.NewGuid(), PipeAuthorizationFixture.Credential(IpcEndpoint.Query),
            IpcEndpoint.Query, Grants, Guid.NewGuid(), static () => TimeSpan.FromSeconds(5), static () => { });

        var page = await handler.ReadAsync(context, new IpcRequest<ListDirectoryRequest>(IpcProtocolVersion.Current,
            Guid.NewGuid(), QueryOperations.ListDirectory, new() { RootId = 1, RelativePath = paths[^1], Limit = 100 }), default);
        var failure = Assert.IsType<PipeReply.Failure>(page);
        Assert.Equal(IpcErrorCodes.SizeLimitExceeded, failure.Code);
        Assert.False(failure.Retryable);
        AssertScope(failure, PipeScopeKind.Root, 1);

        var reply = await handler.ReadAsync(context, new IpcRequest<GetDirectoryTreeRequest>(IpcProtocolVersion.Current,
            Guid.NewGuid(), QueryOperations.GetDirectoryTree, new() { RootId = 1, RelativePath = paths[^1], Depth = 1, EntryLimit = 100 }),
            default);
        var tree = Assert.IsType<PipeReply.Result<GetDirectoryTreeResult>>(reply).Value;
        Assert.True(tree.Truncated);
        Assert.InRange(tree.Entries.Count, 1, children.Length - 1);
        Assert.Equal(children.Take(tree.Entries.Count).Select(entry => entry.Path), tree.Entries.Select(node => node.RelativePath));
        Assert.Equal(3, store.Reads);
    }

    [Fact]
    public async Task ByteLimitedPageResumesAtTheFirstDeferredEscapedPath()
    {
        string component = new('\u2028', 200);
        string[] paths = Enumerable.Range(1, 6).Select(i => string.Join('\\', Enumerable.Repeat(component, i))).ToArray();
        string[] files = Enumerable.Range(10, 30).Select(i => $@"{paths[^1]}\{i}.txt").ToArray();
        Snapshot store = new([.. paths.Select((path, i) => Entry(i + 1, path, IndexEntryType.Directory)),
            .. files.Select((path, i) => Entry(i + 100, path))]);
        DirectoryBrowseHandler handler = new(Create(store));
        PipeRequestContext context = new(Guid.NewGuid(), PipeAuthorizationFixture.Credential(IpcEndpoint.Query),
            IpcEndpoint.Query, Grants, Guid.NewGuid(), static () => TimeSpan.FromSeconds(5), static () => { });

        var first = await PageAsync(0);
        int next = Assert.IsType<int>(first.NextOffset);
        Assert.InRange(next, 1, files.Length - 1);
        Assert.Equal(files.Take(next), first.Entries.Select(entry => entry.RelativePath));

        var second = await PageAsync(next);
        Assert.Equal(files.Skip(next).Take(second.Entries.Count), second.Entries.Select(entry => entry.RelativePath));

        async Task<ListDirectoryResult> PageAsync(int offset)
        {
            PipeReply reply = await handler.ReadAsync(context, new IpcRequest<ListDirectoryRequest>(IpcProtocolVersion.Current,
                Guid.NewGuid(), QueryOperations.ListDirectory, new() { RootId = 1, RelativePath = paths[^1], Offset = offset, Limit = 30 }),
                default);
            ListDirectoryResult page = Assert.IsType<PipeReply.Result<ListDirectoryResult>>(reply).Value;
            string wrapped = "{\"ok\":true,\"data\":" + Encoding.UTF8.GetString(IpcJson.SerializeResult(page)) + "}";
            int total = Encoding.UTF8.GetByteCount(wrapped) + JsonSerializer.SerializeToUtf8Bytes(wrapped).Length;
            Assert.InRange(total, 1, IpcLimits.MaxMcpResultCopiesBytes);
            return page;
        }
    }

    [Fact]
    public async Task OversizedAtomicMetadataIsWithheldWithFileScope()
    {
        string component = new('\u2028', 240);
        BrowseEntry[] chain = Enumerable.Range(1, 115).Select(i => Entry(i,
            string.Join('\\', Enumerable.Repeat(component, i)), IndexEntryType.Directory)).ToArray();
        DirectoryBrowseHandler handler = new(Create(new Snapshot(chain)));
        PipeReply reply = await handler.ReadAsync(new(Guid.NewGuid(), PipeAuthorizationFixture.Credential(IpcEndpoint.Query),
            IpcEndpoint.Query, Grants, Guid.NewGuid(), static () => TimeSpan.FromSeconds(5), static () => { }),
            new IpcRequest<GetFileMetadataRequest>(IpcProtocolVersion.Current, Guid.NewGuid(), QueryOperations.GetFileMetadata,
            new() { FileId = chain[^1].Id }), default);
        Assert.Equal(IpcErrorCodes.SizeLimitExceeded, Assert.IsType<PipeReply.Failure>(reply).Code);
        Assert.Equal(PipeScopeKind.File, reply.Scope?.Kind);
    }

    [Fact]
    public async Task SuccessfulBrowseRepliesScopeOnlyTheResultRootWithoutContent()
    {
        const long rootId = 41;
        Snapshot store = new(Entry(1, "synthetic.txt") with { RootId = rootId });
        store.Root = store.Root with { Registration = store.Root.Registration with { Id = rootId } };
        DirectoryBrowseHandler handler = new(Create(store));
        PipeRequestContext context = new(Guid.NewGuid(), PipeAuthorizationFixture.Credential(IpcEndpoint.Query),
            IpcEndpoint.Query, [Grants[0], new(rootId, true, true)], Guid.NewGuid(), static () => TimeSpan.FromSeconds(5), static () => { });

        await CheckAsync<ListDirectoryRequest, ListDirectoryResult>(QueryOperations.ListDirectory,
            new() { RootId = rootId }, PipeScopeKind.Root);
        await CheckAsync<GetDirectoryTreeRequest, GetDirectoryTreeResult>(QueryOperations.GetDirectoryTree,
            new() { RootId = rootId }, PipeScopeKind.Root);
        await CheckAsync<GetFileMetadataRequest, GetFileMetadataResult>(QueryOperations.GetFileMetadata,
            new() { FileId = 1 }, PipeScopeKind.File);

        async Task CheckAsync<TRequest, TResult>(string operation, TRequest payload, PipeScopeKind kind)
            where TRequest : class where TResult : class
        {
            PipeReply reply = await handler.ReadAsync(context,
                new IpcRequest<TRequest>(IpcProtocolVersion.Current, Guid.NewGuid(), operation, payload), default);
            AssertScope(Assert.IsType<PipeReply.Result<TResult>>(reply), kind, rootId);
        }
    }

    private static void AssertScope(PipeReply reply, PipeScopeKind kind, long rootId)
    {
        PipeReplyScope scope = Assert.IsType<PipeReplyScope>(reply.Scope);
        Assert.Equal(kind, scope.Kind);
        Assert.Equal(new PipeRootAccess(rootId, Content: false), Assert.Single(scope.Roots));
    }

    internal static BrowseEntry Entry(long id, string path, IndexEntryType type = IndexEntryType.File)
    {
        int separator = path.LastIndexOf('\\');
        string name = path[(separator + 1)..];
        return new(id, 1, path, path.ToUpperInvariant(), path[..Math.Max(0, separator)].ToUpperInvariant(),
            name, type == IndexEntryType.File ? Path.GetExtension(name).ToLowerInvariant() : "", type,
            type == IndexEntryType.File ? 1 : 0, "identity", FileEntryIndexingStatus.Indexed, false, 1, 1,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, FileEntryExtractionStatus.Pending);
    }

    internal static IBrowseSizeBudget PageSize(string _, long __) => new UnlimitedSize();
    private static IBrowseSizeBudget TreeSize(string _) => new UnlimitedSize();
    private static BrowseTree Tree(BrowseResult<BrowseTree> result) => Assert.IsType<BrowseResult<BrowseTree>.Found>(result).Value;

    internal static DirectoryBrowseQueries Create(IDirectoryBrowseStore store, IBrowsePathVerifier? probe = null, TimeProvider? clock = null) =>
        new(store, probe ?? new Probe((chain, _) => Verified(chain)), _ => false, clock ?? TimeProvider.System, Budget);

    private static Task<BrowseProbeResult> Verified(IReadOnlyList<BrowsePathComponent> chain) =>
        Task.FromResult(new BrowseProbeResult(BrowseProbeState.Verified, chain.Count));

    internal sealed class Probe(Func<IReadOnlyList<BrowsePathComponent>, CancellationToken, Task<BrowseProbeResult>> verify) : IBrowsePathVerifier
    {
        public Task<BrowseProbeResult> VerifyAsync(IndexRoot root, IReadOnlyList<BrowsePathComponent> chain, CancellationToken token) =>
            verify(chain, token);
    }

    private sealed class UnlimitedSize : IBrowseSizeBudget
    {
        public bool FitsEmpty => true;
        public bool TryAdd(BrowseNode node) => true;
    }

    private sealed class Snapshot(params BrowseEntry[] entries) : IDirectoryBrowseStore, IDirectoryBrowseSnapshot
    {
        internal BrowseRoot Root { get; set; } = new(new(1, @"C:\Synthetic", @"C:\SYNTHETIC", "Synthetic", true, IndexRootStatus.Ready,
            "volume", "directory", 1, 20, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null), 1);
        internal BrowseEntry[] Rows { get; } = entries;
        internal RootExclusionRules Rules { get; set; } = new([]);
        internal int Reads { get; private set; }
        internal int ChildRowsRead { get; private set; }
        internal int PageRowsMaterialized { get; private set; }
        internal List<int> SummaryWindows { get; } = [];

        public Task<T> ReadAsync<T>(Func<IDirectoryBrowseSnapshot, CancellationToken, Task<T>> read, CancellationToken token)
        {
            Reads++;
            return read(this, token);
        }

        public Task<BrowseRoot?> ReadRootAsync(long id, CancellationToken token) =>
            Task.FromResult(id == Root.Id ? Root : null);

        public Task<RootExclusionRules> ReadExclusionsAsync(long rootId, CancellationToken token) => Task.FromResult(Rules);

        public Task<BrowseEntry?> ReadPathAsync(long rootId, string key, CancellationToken token) =>
            Task.FromResult(Rows.SingleOrDefault(entry => entry.RootId == rootId && entry.Key == key));

        public Task<BrowseEntry?> FindEntryAsync(long id, IReadOnlyList<long> enabledRoots, CancellationToken token) =>
            Task.FromResult(Rows.SingleOrDefault(entry => entry.Id == id && enabledRoots.Contains(entry.RootId)));

        public async IAsyncEnumerable<BrowseEntry> ReadChildrenAsync(long rootId, string parent, string after, int limit,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            foreach (BrowseEntry entry in Rows.Where(entry => entry.RootId == rootId && entry.ParentKey == parent
                && StringComparer.Ordinal.Compare(entry.Key, after) > 0).OrderBy(entry => entry.Key, StringComparer.Ordinal).Take(limit))
            {
                token.ThrowIfCancellationRequested();
                ChildRowsRead++;
                yield return entry;
            }
        }

        public Task<BrowsePageCandidateSummary> ReadPageCandidateSummaryAsync(BrowsePageCandidateQuery query,
            int rawLimit, CancellationToken token)
        {
            SummaryWindows.Add(rawLimit);
            BrowseEntry[] raw = Rows.Where(entry => entry.RootId == query.RootId && entry.ParentKey == query.ParentKey
                && !entry.Deleted).OrderBy(static entry => entry.Key, StringComparer.Ordinal).Take(rawLimit).ToArray();
            bool sawBelowFloor = raw.Any(entry => entry.Generation < query.VisibleGenerationFloor
                && Matches(entry, query) && Rules.MatchKey(entry.Key) == ExclusionMatch.None);
            int matching = raw.Count(entry => entry.Generation >= query.VisibleGenerationFloor && Matches(entry, query)
                && Rules.MatchKey(entry.Key) == ExclusionMatch.None);
            return Task.FromResult(new BrowsePageCandidateSummary(raw.Length, matching, sawBelowFloor));
        }

        public async IAsyncEnumerable<BrowseEntry> ReadPageCandidatesAsync(BrowsePageCandidateQuery query,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            foreach (BrowseEntry entry in Rows.Where(entry => entry.RootId == query.RootId && entry.ParentKey == query.ParentKey
                && !entry.Deleted && entry.Generation >= query.VisibleGenerationFloor && Matches(entry, query)
                && Rules.MatchKey(entry.Key) == ExclusionMatch.None)
                .OrderBy(static entry => entry.Key, StringComparer.Ordinal).Skip(query.Offset).Take(query.Limit))
            {
                token.ThrowIfCancellationRequested();
                PageRowsMaterialized++;
                yield return entry;
            }
        }

        private bool Matches(BrowseEntry entry, BrowsePageCandidateQuery query) =>
            entry.IndexingStatus != FileEntryIndexingStatus.Excluded
            && (query.Type is null || query.Type == entry.Type)
            && (query.Extensions is null || entry.Type == IndexEntryType.File && query.Extensions.Contains(entry.Extension,
                StringComparer.Ordinal));

        public async IAsyncEnumerable<BrowseEntry> ReadEntriesAsync(long rootId, IReadOnlyList<long> ids,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            foreach (BrowseEntry entry in Rows.Where(entry => entry.RootId == rootId && ids.Contains(entry.Id)))
            {
                token.ThrowIfCancellationRequested();
                yield return entry;
            }
        }
    }
}
