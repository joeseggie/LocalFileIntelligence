using System.Threading.Channels;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop.Explorer;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class DirectoryExplorerViewModelTests
{
    [Theory]
    [InlineData(RootStatus.Ready, ExplorerReadState.Ready, false, "Empty", null, 2)]
    [InlineData(RootStatus.Scanning, ExplorerReadState.Ready, false, "Indexing", null, 2)]
    [InlineData(RootStatus.Ready, ExplorerReadState.Ready, true, "Incomplete", null, 1)]
    [InlineData(RootStatus.Offline, ExplorerReadState.Unavailable, false, "Failed", ExplorerReadState.RootOffline, 2)]
    [InlineData(RootStatus.Ready, ExplorerReadState.Disconnected, false, "Failed", ExplorerReadState.Disconnected, 1)]
    [InlineData(RootStatus.Scanning, ExplorerReadState.EntryUnavailable, false, "Indexing", null, 2)]
    public async Task SelectionClassifiesEmptyAndAmbiguousRepliesUsingAtMostOneSequentialRootRefresh(
        RootStatus status, ExplorerReadState pageState, bool partial, string view, ExplorerReadState? failure, int rootReads)
    {
        int calls = 0;
        StubReader reader = new()
        {
            ReadRoots = _ => Task.FromResult(Roots(Interlocked.Increment(ref calls) == 1 ? RootStatus.Ready : status)),
            ReadPage = (request, _) => Task.FromResult(pageState == ExplorerReadState.Ready
                ? Ready(Page(request, entries: [], partial: partial)) : new ExplorerReadResult<ListDirectoryResult>(pageState)),
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        model.SetVisible(true);
        await NextAsync(updates, stop.Token);
        model.SelectRoot(1);
        var current = await NextAsync(updates, stop.Token);
        Assert.Equal(Enum.Parse<ExplorerView>(view), current.View);
        Assert.Equal(failure, current.Failure);
        Assert.Equal(rootReads, Volatile.Read(ref calls));
        if (failure is not null)
        {
            Assert.Null(current.Page);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RootPickerDistinguishesUnprovisionedCapabilityFromNoGrantedRoots(bool unprovisioned)
    {
        StubReader reader = new()
        {
            ReadRoots = _ => Task.FromResult(unprovisioned
                ? new ExplorerReadResult<ListIndexRootsResult>(ExplorerReadState.Unprovisioned) : Ready(new ListIndexRootsResult { Roots = [] })),
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        model.SetVisible(true);
        var state = await NextAsync(updates, stop.Token);
        Assert.Equal(unprovisioned ? ExplorerView.Failed : ExplorerView.NoRoots, state.View);
        Assert.Equal(unprovisioned ? ExplorerReadState.Unprovisioned : (ExplorerReadState?)null, state.Failure);
        Assert.Empty(state.Roots);
    }

    [Theory]
    [InlineData(RootStatus.Scanning, false)]
    [InlineData(RootStatus.Paused, true)]
    public async Task BestEffortPagingKeepsRowsAndSurfacesRevisionChangeAndSizeLimit(RootStatus status, bool separate)
    {
        List<int> offsets = [];
        StubReader reader = new()
        {
            ReadRoots = _ => Task.FromResult(Roots(status)),
            ReadPage = (request, _) =>
            {
                Assert.Null(request.ExpectedIndexRevision);
                offsets.Add(request.Offset);
                return Task.FromResult(offsets.Count == 3
                    ? new ExplorerReadResult<ListDirectoryResult>(ExplorerReadState.SizeLimit)
                    : Ready(Page(request, offsets.Count == 1 ? 10 : 11, next: 1 + request.Offset,
                        entries: [File(offsets.Count)])));
            },
            ReadTree = (request, _) => Task.FromResult(Ready(new GetDirectoryTreeResult
            {
                RootId = request.RootId,
                RelativePath = request.RelativePath,
                Entries = [],
                Truncated = true,
            })),
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        model.SetVisible(true);
        await NextAsync(updates, stop.Token);
        model.SelectRoot(1);
        await NextAsync(updates, stop.Token);
        model.Continue();
        var changed = await NextAsync(updates, stop.Token);
        Assert.Equal(2, Assert.Single(Assert.IsType<ListDirectoryResult>(changed.Page).Entries).FileId);
        Assert.True(changed.RevisionChanged);
        Assert.Equal(separate, changed.ShowSeparateRevisionNotice);
        Assert.Equal(!separate, changed.IsIndexing);

        model.Continue();
        var limited = await NextAsync(updates, stop.Token);
        Assert.Equal(ExplorerReadState.SizeLimit, limited.Failure);
        Assert.Same(changed.Page, limited.Page);
        model.Refresh();
        var refreshed = await NextAsync(updates, stop.Token);
        Assert.False(refreshed.RevisionChanged);
        Assert.Equal([0, 1, 2, 0], offsets);

        model.LoadTree();
        var tree = await NextAsync(updates, stop.Token);
        Assert.Equal(ExplorerView.Incomplete, tree.View);
        Assert.NotNull(tree.Tree);
        Assert.Null(tree.Page);
        model.Continue();
        Assert.Same(tree, model.State);

        model.Refresh();
        var listed = await NextAsync(updates, stop.Token);
        Assert.NotNull(listed.Page);
        Assert.Null(listed.Tree);
        Assert.Equal([0, 1, 2, 0, 0], offsets);
    }

    [Fact]
    public async Task FilterSelectionNormalizesLiteralExtensionsAndClearsAnEmptySelection()
    {
        List<ListDirectoryRequest> requests = [];
        StubReader reader = new()
        {
            ReadPage = (request, _) =>
            {
                requests.Add(request);
                return Task.FromResult(Ready(Page(request, entries: [File(1)])));
            },
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        model.SetVisible(true);
        await NextAsync(updates, stop.Token);
        model.SelectRoot(1);
        await NextAsync(updates, stop.Token);

        model.ApplyFilters(EntryTypeFilter.File, [" .TXT ", ".txt", " .LoG"]);
        await NextAsync(updates, stop.Token);
        model.ApplyFilters(EntryTypeFilter.All, []);
        await NextAsync(updates, stop.Token);

        Assert.Equal(3, requests.Count);
        Assert.Equal(EntryTypeFilter.File, requests[1].EntryType);
        Assert.Equal([".txt", ".log"], requests[1].Extensions);
        Assert.Equal(EntryTypeFilter.All, requests[2].EntryType);
        Assert.Null(requests[2].Extensions);
    }

    [Fact]
    public async Task InvalidOrExcessFiltersDoNotReadOrReplaceTheCurrentProjection()
    {
        int reads = 0;
        StubReader reader = new()
        {
            ReadPage = (request, _) =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult(Ready(Page(request, entries: [File(1)])));
            },
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        model.SetVisible(true);
        await NextAsync(updates, stop.Token);
        model.SelectRoot(1);
        await NextAsync(updates, stop.Token);
        model.ApplyFilters(EntryTypeFilter.File, [".txt"]);
        var current = await NextAsync(updates, stop.Token);
        Assert.Equal(ExplorerView.Ready, current.View);

        IReadOnlyList<string>[] invalidFilters = [["txt"], [".bad?"], Enumerable.Range(1, 33).Select(i => $".x{i}").ToArray()];
        foreach (var filters in invalidFilters)
        {
            model.ApplyFilters(EntryTypeFilter.All, filters);
            var invalid = await NextAsync(updates, stop.Token);
            Assert.Equal(ExplorerView.InvalidFilter, invalid.View);
            Assert.Same(current.Page, invalid.Page);
            Assert.Equal(EntryTypeFilter.File, invalid.TypeFilter);
            Assert.Equal([".txt"], invalid.Extensions);
            Assert.Null(invalid.Failure);
        }

        Assert.Equal(2, Volatile.Read(ref reads));
    }

    [Fact]
    public async Task InvalidFilterDuringLoadReportsErrorWithoutCancellingValidRead()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken activeToken = default;
        StubReader reader = new()
        {
            ReadPage = async (request, token) =>
            {
                activeToken = token;
                entered.SetResult();
                await release.Task.WaitAsync(token);
                return Ready(Page(request, entries: [File(1)]));
            },
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        try
        {
            model.SetVisible(true);
            await NextAsync(updates, stop.Token);
            model.SelectRoot(1);
            await entered.Task.WaitAsync(stop.Token);

            model.ApplyFilters(EntryTypeFilter.File, ["invalid?"]);
            var invalid = await NextAsync(updates, stop.Token);
            Assert.Equal(ExplorerView.InvalidFilter, invalid.View);
            Assert.False(activeToken.IsCancellationRequested);

            release.SetResult();
            var loaded = await NextAsync(updates, stop.Token);
            Assert.Equal(ExplorerView.Ready, loaded.View);
            Assert.Equal(1, Assert.Single(Assert.IsType<ListDirectoryResult>(loaded.Page).Entries).FileId);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task SelectingEntryPreservesIncompletePageAndTreeStates()
    {
        StubReader reader = new()
        {
            ReadPage = (request, _) => Task.FromResult(Ready(Page(request, entries: [File(1)], partial: true))),
            ReadTree = (request, _) => Task.FromResult(Ready(new GetDirectoryTreeResult
            {
                RootId = request.RootId,
                RelativePath = request.RelativePath,
                Entries = [],
                Truncated = true,
            })),
            ReadMetadata = (request, _) => Task.FromResult(Ready(Details(request.FileId))),
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        model.SetVisible(true);
        await NextAsync(updates, stop.Token);
        model.SelectRoot(1);
        var partialPage = await NextAsync(updates, stop.Token);
        Assert.Equal(ExplorerView.Incomplete, partialPage.View);

        model.SelectEntry(1);
        var pageDetails = await NextAsync(updates, stop.Token);
        Assert.Equal(ExplorerView.Incomplete, pageDetails.View);
        Assert.Same(partialPage.Page, pageDetails.Page);
        Assert.NotNull(pageDetails.Details);

        model.LoadTree();
        var truncatedTree = await NextAsync(updates, stop.Token);
        Assert.Equal(ExplorerView.Incomplete, truncatedTree.View);
        Assert.Null(truncatedTree.Page);

        model.SelectEntry(1);
        var treeDetails = await NextAsync(updates, stop.Token);
        Assert.Equal(ExplorerView.Incomplete, treeDetails.View);
        Assert.Same(truncatedTree.Tree, treeDetails.Tree);
        Assert.NotNull(treeDetails.Details);
    }

    [Fact]
    public async Task MetadataEntryUnavailableRefreshesRootAndReportsOfflineStatus()
    {
        int rootReads = 0;
        StubReader reader = new()
        {
            ReadRoots = _ => Task.FromResult(Roots(Interlocked.Increment(ref rootReads) == 1 ? RootStatus.Ready : RootStatus.Offline)),
            ReadPage = (request, _) => Task.FromResult(Ready(Page(request, entries: [File(1)]))),
            ReadMetadata = (_, _) => Task.FromResult(new ExplorerReadResult<GetFileMetadataResult>(ExplorerReadState.EntryUnavailable)),
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        model.SetVisible(true);
        await NextAsync(updates, stop.Token);
        model.SelectRoot(1);
        await NextAsync(updates, stop.Token);

        model.SelectEntry(1);
        var state = await NextAsync(updates, stop.Token);

        Assert.Equal(2, Volatile.Read(ref rootReads));
        Assert.Equal(ExplorerView.Failed, state.View);
        Assert.Equal(ExplorerReadState.RootOffline, state.Failure);
        Assert.Equal(RootStatus.Offline, state.SelectedRootStatus);
        Assert.Null(state.Page);
    }

    [Theory]
    [InlineData(RootStatus.Offline)]
    [InlineData(RootStatus.Scanning)]
    public async Task ExplicitRefreshReloadsSelectedRootSummaryAndPage(RootStatus initialStatus)
    {
        int rootReads = 0;
        int pageReads = 0;
        StubReader reader = new()
        {
            ReadRoots = _ => Task.FromResult(Roots(Interlocked.Increment(ref rootReads) == 1
                ? initialStatus
                : RootStatus.Ready)),
            ReadPage = (request, _) =>
            {
                Interlocked.Increment(ref pageReads);
                return Task.FromResult(Ready(Page(request, entries: [File(pageReads)])));
            },
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        model.SetVisible(true);
        await NextAsync(updates, stop.Token);
        model.SelectRoot(1);
        var selected = await NextAsync(updates, stop.Token);
        Assert.Equal(initialStatus, selected.SelectedRootStatus);

        model.Refresh();
        var refreshed = await NextAsync(updates, stop.Token);

        Assert.Equal(2, Volatile.Read(ref rootReads));
        Assert.Equal(2, Volatile.Read(ref pageReads));
        Assert.Equal(RootStatus.Ready, refreshed.SelectedRootStatus);
        Assert.False(refreshed.IsIndexing);
        Assert.Equal(ExplorerView.Ready, refreshed.View);
        Assert.Equal(2, Assert.Single(Assert.IsType<ListDirectoryResult>(refreshed.Page).Entries).FileId);
    }

    [Fact]
    public async Task ExplicitRefreshRootSummaryFailureDoesNotReloadPage()
    {
        int rootReads = 0;
        int pageReads = 0;
        StubReader reader = new()
        {
            ReadRoots = _ => Task.FromResult(Interlocked.Increment(ref rootReads) == 1
                ? Roots(RootStatus.Ready)
                : new ExplorerReadResult<ListIndexRootsResult>(ExplorerReadState.Disconnected)),
            ReadPage = (request, _) =>
            {
                Interlocked.Increment(ref pageReads);
                return Task.FromResult(Ready(Page(request, entries: [File(1)])));
            },
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        model.SetVisible(true);
        await NextAsync(updates, stop.Token);
        model.SelectRoot(1);
        await NextAsync(updates, stop.Token);

        model.Refresh();
        var failed = await NextAsync(updates, stop.Token);

        Assert.Equal(2, Volatile.Read(ref rootReads));
        Assert.Equal(1, Volatile.Read(ref pageReads));
        Assert.Equal(ExplorerReadState.Disconnected, failed.Failure);
        Assert.Null(failed.Page);
    }

    [Fact]
    public async Task ExplicitRefreshUsesOneRootReadToClassifyEmptyListingAsIndexing()
    {
        int rootReads = 0;
        int pageReads = 0;
        StubReader reader = new()
        {
            ReadRoots = _ => Task.FromResult(Roots(Interlocked.Increment(ref rootReads) == 1
                ? RootStatus.Ready
                : RootStatus.Scanning)),
            ReadPage = (request, _) => Task.FromResult(Ready(Page(request, entries:
                Interlocked.Increment(ref pageReads) == 1 ? [File(1)] : []))),
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        model.SetVisible(true);
        await NextAsync(updates, stop.Token);
        model.SelectRoot(1);
        var selected = await NextAsync(updates, stop.Token);
        Assert.Equal(ExplorerView.Ready, selected.View);

        model.Refresh();
        var refreshed = await NextAsync(updates, stop.Token);

        Assert.Equal(2, Volatile.Read(ref rootReads));
        Assert.Equal(2, Volatile.Read(ref pageReads));
        Assert.Equal(RootStatus.Scanning, refreshed.SelectedRootStatus);
        Assert.Equal(ExplorerView.Indexing, refreshed.View);
        Assert.True(refreshed.IsIndexing);
    }

    [Fact]
    public async Task ExplicitRefreshUsesOneRootReadToClassifyAmbiguousReplyAsIndexing()
    {
        int rootReads = 0;
        int pageReads = 0;
        StubReader reader = new()
        {
            ReadRoots = _ => Task.FromResult(Roots(Interlocked.Increment(ref rootReads) == 1
                ? RootStatus.Ready
                : RootStatus.Scanning)),
            ReadPage = (request, _) => Interlocked.Increment(ref pageReads) == 1
                ? Task.FromResult(Ready(Page(request, entries: [File(1)])))
                : Task.FromResult(new ExplorerReadResult<ListDirectoryResult>(ExplorerReadState.EntryUnavailable)),
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        model.SetVisible(true);
        await NextAsync(updates, stop.Token);
        model.SelectRoot(1);
        await NextAsync(updates, stop.Token);

        model.Refresh();
        var refreshed = await NextAsync(updates, stop.Token);

        Assert.Equal(2, Volatile.Read(ref rootReads));
        Assert.Equal(2, Volatile.Read(ref pageReads));
        Assert.Equal(RootStatus.Scanning, refreshed.SelectedRootStatus);
        Assert.Equal(ExplorerView.Indexing, refreshed.View);
        Assert.Null(refreshed.Failure);
        Assert.Null(refreshed.Page);
    }

    [Fact]
    public async Task ExplicitRefreshReportsOfflineRootFromItsSingleSummaryRead()
    {
        int rootReads = 0;
        int pageReads = 0;
        StubReader reader = new()
        {
            ReadRoots = _ => Task.FromResult(Roots(Interlocked.Increment(ref rootReads) == 1
                ? RootStatus.Ready
                : RootStatus.Offline)),
            ReadPage = (request, _) =>
            {
                Interlocked.Increment(ref pageReads);
                return Task.FromResult(Ready(Page(request, entries: [File(1)])));
            },
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        model.SetVisible(true);
        await NextAsync(updates, stop.Token);
        model.SelectRoot(1);
        await NextAsync(updates, stop.Token);

        model.Refresh();
        var refreshed = await NextAsync(updates, stop.Token);

        Assert.Equal(2, Volatile.Read(ref rootReads));
        Assert.Equal(1, Volatile.Read(ref pageReads));
        Assert.Equal(RootStatus.Offline, refreshed.SelectedRootStatus);
        Assert.Equal(ExplorerReadState.RootOffline, refreshed.Failure);
        Assert.Null(refreshed.Page);
    }

    [Fact]
    public async Task HidingExplorerCancelsExplicitRefreshBeforeReloadingPage()
    {
        TaskCompletionSource refreshStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource refreshCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int rootReads = 0;
        int pageReads = 0;
        StubReader reader = new()
        {
            ReadRoots = async token =>
            {
                if (Interlocked.Increment(ref rootReads) == 1)
                {
                    return Roots(RootStatus.Ready);
                }

                using CancellationTokenRegistration registration = token.Register(() => refreshCancelled.TrySetResult());
                refreshStarted.TrySetResult();
                // Resume only from the registration; a token-bound delay could resume first and unregister it unobserved.
                await refreshCancelled.Task;
                token.ThrowIfCancellationRequested();
                return Roots(RootStatus.Ready);
            },
            ReadPage = (request, _) =>
            {
                Interlocked.Increment(ref pageReads);
                return Task.FromResult(Ready(Page(request, entries: [File(1)])));
            },
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        {
            await using DirectoryExplorerViewModel model = Create(reader, out var updates);
            model.SetVisible(true);
            await NextAsync(updates, stop.Token);
            model.SelectRoot(1);
            await NextAsync(updates, stop.Token);

            model.Refresh();
            await refreshStarted.Task.WaitAsync(stop.Token);
            model.SetVisible(false);

            var hidden = await NextAsync(updates, stop.Token);
            Assert.Equal(ExplorerView.Hidden, hidden.View);
            await refreshCancelled.Task.WaitAsync(stop.Token);
        }

        Assert.Equal(2, Volatile.Read(ref rootReads));
        Assert.Equal(1, Volatile.Read(ref pageReads));
    }

    [Fact]
    public async Task UnexpectedReaderFaultSurfacesClientErrorAndAllowsTheNextRefresh()
    {
        int reads = 0;
        StubReader reader = new()
        {
            ReadPage = (request, _) => Interlocked.Increment(ref reads) == 1
                ? Task.FromException<ExplorerReadResult<ListDirectoryResult>>(new IOException("synthetic reader fault"))
                : Task.FromResult(Ready(Page(request, entries: [File(1)]))),
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        model.SetVisible(true);
        await NextAsync(updates, stop.Token);
        model.SelectRoot(1);
        var failed = await NextAsync(updates, stop.Token);
        Assert.Equal(ExplorerView.Failed, failed.View);
        Assert.Equal(ExplorerReadState.ClientStateError, failed.Failure);
        Assert.Null(failed.Page);

        model.Refresh();
        var recovered = await NextAsync(updates, stop.Token);
        Assert.Equal(ExplorerView.Ready, recovered.View);
        Assert.Null(recovered.Failure);
        Assert.Equal(1, Assert.Single(Assert.IsType<ListDirectoryResult>(recovered.Page).Entries).FileId);
    }

    [Fact]
    public async Task RapidNavigationDrainsCancelledClientBeforeStartingLatestActionAndDropsLateReply()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0;
        StubReader reader = new()
        {
            ReadPage = async (request, token) =>
            {
                Assert.Equal(1, Interlocked.Increment(ref active));
                try
                {
                    if (request.RelativePath == "")
                    {
                        using var registration = token.Register(() => cancelled.TrySetResult());
                        entered.SetResult();
                        await cleanup.Task;
                        return Ready(Page(request, entries: [File(1)]));
                    }

                    Assert.Equal("latest", request.RelativePath);
                    return Ready(Page(request, entries: [File(2)]));
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            },
        };
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));
        await using DirectoryExplorerViewModel model = Create(reader, out var updates);
        try
        {
            model.SetVisible(true);
            await NextAsync(updates, stop.Token);
            model.SelectRoot(1);
            await entered.Task.WaitAsync(stop.Token);
            model.Navigate("obsolete");
            model.Navigate("latest");
            await cancelled.Task.WaitAsync(stop.Token);
            Assert.Equal(1, Volatile.Read(ref active));
            cleanup.SetResult();
            var state = await NextAsync(updates, stop.Token);
            Assert.Equal("latest", state.Path);
            Assert.Equal(2, Assert.Single(Assert.IsType<ListDirectoryResult>(state.Page).Entries).FileId);

            model.SetVisible(false);
            Assert.Equal(ExplorerView.Hidden, (await NextAsync(updates, stop.Token)).View);
        }
        finally
        {
            cleanup.TrySetResult();
        }
    }

    private static DirectoryExplorerViewModel Create(StubReader reader, out ChannelReader<DirectoryExplorerState> updates)
    {
        Channel<DirectoryExplorerState> states = Channel.CreateUnbounded<DirectoryExplorerState>();
        DirectoryExplorerViewModel viewModel = new(reader, action => { action(); return true; });
        viewModel.StateChanged += state => states.Writer.TryWrite(state);
        updates = states.Reader;
        return viewModel;
    }

    private static async Task<DirectoryExplorerState> NextAsync(ChannelReader<DirectoryExplorerState> reader, CancellationToken token)
    {
        DirectoryExplorerState state;
        do
        {
            state = await reader.ReadAsync(token);
        } while (state.View == ExplorerView.Loading);

        return state;
    }

    private static ExplorerReadResult<ListIndexRootsResult> Roots(RootStatus status) => Ready(new ListIndexRootsResult
    {
        Roots = [new() { RootId = 1, DisplayName = "Synthetic", Enabled = true, ContentAllowed = false, Status = status }],
    });

    private static ExplorerReadResult<T> Ready<T>(T value) where T : class => new(ExplorerReadState.Ready, value);

    private static ListDirectoryResult Page(ListDirectoryRequest request, long revision = 1, int? next = null, bool partial = false,
        IReadOnlyList<DirectoryEntry>? entries = null) =>
        new()
        {
            RootId = request.RootId,
            RelativePath = request.RelativePath,
            Entries = entries ?? [],
            NextOffset = next,
            IndexRevision = revision,
            Partial = partial
        };

    private static DirectoryEntry File(int id) =>
        new() { FileId = id, Name = "synthetic.txt", RelativePath = "synthetic.txt", EntryType = EntryType.File, SizeBytes = 1 };

    private static GetFileMetadataResult Details(long fileId) =>
        new()
        {
            FileId = fileId,
            RootId = 1,
            RelativePath = "synthetic.txt",
            Name = "synthetic.txt",
            Extension = ".txt",
            EntryType = EntryType.File,
            SizeBytes = 1,
            CreatedAt = DateTimeOffset.UnixEpoch,
            ModifiedAt = DateTimeOffset.UnixEpoch,
            LastIndexedAt = DateTimeOffset.UnixEpoch,
            Sha256 = null,
            ExtractionStatus = ExtractionState.Unsupported,
            Revision = 1,
        };

    private sealed class StubReader : IDirectoryExplorerReader
    {
        internal Func<CancellationToken, Task<ExplorerReadResult<ListIndexRootsResult>>> ReadRoots { get; init; } =
            _ => Task.FromResult(Roots(RootStatus.Ready));
        internal Func<ListDirectoryRequest, CancellationToken, Task<ExplorerReadResult<ListDirectoryResult>>> ReadPage { get; init; } =
            (_, _) => throw new InvalidOperationException("Unexpected page read.");
        internal Func<GetDirectoryTreeRequest, CancellationToken, Task<ExplorerReadResult<GetDirectoryTreeResult>>> ReadTree { get; init; } =
            (_, _) => throw new InvalidOperationException("Unexpected tree read.");
        internal Func<GetFileMetadataRequest, CancellationToken, Task<ExplorerReadResult<GetFileMetadataResult>>> ReadMetadata { get; init; } =
            (_, _) => throw new InvalidOperationException("Unexpected metadata read.");

        public Task<ExplorerReadResult<ListIndexRootsResult>> RootsAsync(CancellationToken token) => ReadRoots(token);
        public Task<ExplorerReadResult<ListDirectoryResult>> PageAsync(ListDirectoryRequest request, CancellationToken token) => ReadPage(request, token);
        public Task<ExplorerReadResult<GetDirectoryTreeResult>> TreeAsync(GetDirectoryTreeRequest request, CancellationToken token) => ReadTree(request, token);
        public Task<ExplorerReadResult<GetFileMetadataResult>> MetadataAsync(GetFileMetadataRequest request, CancellationToken token) =>
            ReadMetadata(request, token);
    }
}
