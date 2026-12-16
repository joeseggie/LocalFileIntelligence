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
        Assert.Equal(ExplorerView.Incomplete, (await NextAsync(updates, stop.Token)).View);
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

    private sealed class StubReader : IDirectoryExplorerReader
    {
        internal Func<CancellationToken, Task<ExplorerReadResult<ListIndexRootsResult>>> ReadRoots { get; init; } =
            _ => Task.FromResult(Roots(RootStatus.Ready));
        internal Func<ListDirectoryRequest, CancellationToken, Task<ExplorerReadResult<ListDirectoryResult>>> ReadPage { get; init; } =
            (_, _) => throw new InvalidOperationException("Unexpected page read.");
        internal Func<GetDirectoryTreeRequest, CancellationToken, Task<ExplorerReadResult<GetDirectoryTreeResult>>> ReadTree { get; init; } =
            (_, _) => throw new InvalidOperationException("Unexpected tree read.");

        public Task<ExplorerReadResult<ListIndexRootsResult>> RootsAsync(CancellationToken token) => ReadRoots(token);
        public Task<ExplorerReadResult<ListDirectoryResult>> PageAsync(ListDirectoryRequest request, CancellationToken token) => ReadPage(request, token);
        public Task<ExplorerReadResult<GetDirectoryTreeResult>> TreeAsync(GetDirectoryTreeRequest request, CancellationToken token) => ReadTree(request, token);
        public Task<ExplorerReadResult<GetFileMetadataResult>> MetadataAsync(GetFileMetadataRequest request, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected metadata read.");
    }
}
