using System.Threading.Channels;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop.Search;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class SearchViewModelTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task SubmitValidatesUnicodeScalarsAndNormalizesMetadataExtensions()
    {
        List<SearchFilesRequest> requests = [];
        StubReader reader = new()
        {
            Files = (request, _) =>
            {
                requests.Add(request);
                return Task.FromResult(Ready(FilePage()));
            },
        };
        UiQueue ui = new();
        await using SearchViewModel model = new(reader, ui.Post);
        await ShowAsync(model, ui);
        foreach (string invalid in new[] { " \t", new string('a', 1025), "synthetic\uD800" })
        {
            model.SetQuery(invalid);
            model.Submit();
            Assert.Equal(SearchView.InvalidInput, model.State.View);
        }

        string astral = string.Concat(Enumerable.Repeat("\U0001F4C4", 1024));
        model.SetQuery(astral);
        foreach (string invalid in new[] { "*.txt", ".caf\u00E9", string.Join(',', Enumerable.Range(0, 33).Select(i => $".x{i}")) })
        {
            model.SetExtensions(invalid);
            model.Submit();
            Assert.Equal(SearchView.InvalidInput, model.State.View);
        }

        Assert.Empty(requests);
        model.SetExtensions(" .TXT, .txt .PDF ");
        model.SelectRoot(1);
        model.Submit();
        await ui.SettleAsync(model);
        var valid = Assert.Single(requests);
        Assert.Equal(astral, valid.Query);
        Assert.Equal([1L], valid.RootIds);
        Assert.Equal([".txt", ".pdf"], valid.Extensions);
        Assert.Equal(SearchView.Results, model.State.View);
    }

    [Fact]
    public async Task ModeChangeAndConsentLossNeverWidenAnExplicitRootSelection()
    {
        int rootReads = 0;
        List<SearchContentRequest> requests = [];
        StubReader reader = new()
        {
            Roots = _ => Task.FromResult(Interlocked.Increment(ref rootReads) == 1
                ? Roots(Root(1, content: false), Root(2), Root(3)) : Roots(Root(1, content: false), Root(2, content: false), Root(3))),
            Content = (request, _) =>
            {
                requests.Add(request);
                return Task.FromResult(Ready(ContentPage()));
            },
        };
        UiQueue ui = new();
        await using SearchViewModel model = new(reader, ui.Post);
        await ShowAsync(model, ui);
        model.SetQuery("synthetic");
        model.SetExtensions("not a valid extension");
        model.SelectRoot(1);
        model.SetMode(SearchMode.FullText);
        Assert.Equal([2L, 3L], model.State.EligibleRoots.Select(root => root.Id));
        Assert.Equal(SearchView.PickRoot, model.State.View);
        Assert.False(model.State.CanSearch);
        model.Submit();

        model.SelectRoot(2);
        model.Submit();
        await ui.SettleAsync(model);
        Assert.Equal([2L], Assert.Single(requests).RootIds);
        Assert.Equal(SearchView.PickRoot, model.State.View);
        Assert.Equal(2, rootReads);
        Assert.Null(model.State.Page);
        Assert.False(model.State.CanSearch);

        model.SelectRoot(null);
        model.Submit();
        await ui.SettleAsync(model);
        Assert.Null(requests[1].RootIds);
        Assert.Equal(SearchView.Empty, model.State.View);
    }

    [Theory]
    [InlineData(ExplorerReadState.Ready, false)]
    [InlineData(ExplorerReadState.Ready, true)]
    [InlineData(ExplorerReadState.Unprovisioned, false)]
    public async Task OnlyASuccessfulRootListEstablishesNoGrants(ExplorerReadState rootState, bool metadataOnly)
    {
        StubReader reader = new()
        {
            Roots = _ => Task.FromResult(rootState != ExplorerReadState.Ready ? new(rootState)
                : metadataOnly ? Roots(Root(1, content: false)) : Roots()),
        };
        UiQueue ui = new();
        await using SearchViewModel model = new(reader, ui.Post);
        await ShowAsync(model, ui);
        if (metadataOnly)
        {
            model.SetMode(SearchMode.FullText);
            Assert.Contains("No granted roots allow full-text", model.State.Status, StringComparison.Ordinal);
        }

        Assert.Equal(rootState == ExplorerReadState.Ready ? SearchView.NoGrants : SearchView.Failed, model.State.View);
        Assert.False(model.State.CanSearch);
        if (rootState == ExplorerReadState.Unprovisioned)
        {
            Assert.Equal(rootState, model.State.Failure);
            Assert.Contains("not been provisioned", model.State.Status, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyFullTextRefreshesRootStatusOnceUnlessThePageIsPartial(bool partial)
    {
        int rootReads = 0;
        StubReader reader = new()
        {
            Roots = _ => Task.FromResult(Roots(Root(1, status: Interlocked.Increment(ref rootReads) == 1 ? RootStatus.Ready : RootStatus.Scanning))),
            Content = (_, _) => Task.FromResult(Ready(ContentPage(partial: partial))),
        };
        UiQueue ui = new();
        await using SearchViewModel model = new(reader, ui.Post);
        await ShowAsync(model, ui);
        model.SetMode(SearchMode.FullText);
        model.SetQuery("synthetic");
        model.Submit();
        await ui.SettleAsync(model);

        Assert.Equal(partial ? SearchView.Partial : SearchView.Empty, model.State.View);
        Assert.Equal(partial ? 1 : 2, rootReads);
        Assert.Contains(partial ? "No results could be shown on this partial page starting at position 1"
            : "No matches in currently indexed text. Indexing is in progress", model.State.Status, StringComparison.Ordinal);
        Assert.False(model.State.CanContinue);
    }

    [Theory]
    [InlineData(ExplorerReadState.RootUnavailable, RootStatus.Ready, ExplorerReadState.RootUnavailable, "no longer available", true)]
    [InlineData(ExplorerReadState.RootDisabled, RootStatus.Ready, ExplorerReadState.RootDisabled, "is disabled", true)]
    [InlineData(ExplorerReadState.AccessDenied, RootStatus.Ready, ExplorerReadState.AccessDenied, "Access was denied", false)]
    [InlineData(ExplorerReadState.Unavailable, RootStatus.Offline, ExplorerReadState.RootOffline, "is offline", false)]
    [InlineData(ExplorerReadState.Unavailable, RootStatus.Ready, ExplorerReadState.Unavailable,
        "A granted root may be offline or unreachable, or the service may need an update", false)]
    public async Task ExplicitRootFailureRefreshesExactlyOnceAndPreservesItsEvidence(
        ExplorerReadState reply, RootStatus status, ExplorerReadState expected, string hint, bool mustSelect)
    {
        int rootReads = 0;
        Guid correlation = Guid.NewGuid();
        StubReader reader = new()
        {
            Roots = _ => Task.FromResult(Roots(Root(1, status: Interlocked.Increment(ref rootReads) == 1 ? RootStatus.Ready : status))),
            Files = (_, _) => Task.FromResult(new ExplorerReadResult<SearchFilesResult>(reply, CorrelationId: correlation)),
        };
        UiQueue ui = new();
        await using SearchViewModel model = new(reader, ui.Post);
        await ShowAsync(model, ui);
        model.SelectRoot(1);
        model.SetQuery("synthetic");
        model.Submit();
        await ui.SettleAsync(model);
        Assert.Equal(2, rootReads);
        Assert.Equal(expected, model.State.Failure);
        Assert.Equal(mustSelect, model.State.MustSelectRoot);
        Assert.Equal(1, model.State.RootId);
        Assert.Null(model.State.Page);
        Assert.Contains(hint, model.State.Status, StringComparison.Ordinal);
        Assert.Contains(correlation.ToString("D"), model.State.Status, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BestEffortPagingRetriesTheSameOffsetAndAllowsRestartAfterRevisionDrift(bool partial)
    {
        List<SearchFilesRequest> requests = [];
        StubReader reader = new()
        {
            Files = (request, _) =>
            {
                requests.Add(request);
                bool partialPage = requests.Count == 3 && partial;
                return Task.FromResult(requests.Count switch
                {
                    2 => new(ExplorerReadState.Busy),
                    4 => new(ExplorerReadState.SizeLimit),
                    _ => Ready(FilePage(revision: requests.Count, next: request.Offset + 2, count: partialPage ? 1 : 2, partial: partialPage)),
                });
            },
        };
        UiQueue ui = new();
        await using SearchViewModel model = new(reader, ui.Post);
        List<string> statuses = [];
        model.StatusChanged += statuses.Add;
        await ShowAsync(model, ui);
        model.SetQuery("synthetic");
        model.SetExtensions(".txt");
        model.SelectRoot(1);
        model.Submit();
        await ui.SettleAsync(model);
        var firstPage = model.State.Page;
        Assert.Equal("Showing results 1-2.", statuses[^1]);
        model.Continue();
        await ui.SettleAsync(model);
        Assert.True(model.State.CanRetry);
        Assert.True(model.State.CanRestart);
        Assert.False(model.State.CanContinue);
        Assert.DoesNotContain("still be stopping", model.State.Status, StringComparison.Ordinal);
        Assert.Same(firstPage, model.State.Page);
        model.Retry();
        await ui.SettleAsync(model);
        Assert.True(model.State.RevisionChanged);
        Assert.StartsWith(partial ? "Partial page starting at position 3: 1 shown." : "Showing results 3-4.", statuses[^1],
            StringComparison.Ordinal);
        Assert.Contains("Results changed; restart", statuses[^1], StringComparison.Ordinal);
        model.Continue();
        await ui.SettleAsync(model);
        Assert.Equal(ExplorerReadState.SizeLimit, model.State.Failure);
        Assert.Contains("Use fewer terms", model.State.Status, StringComparison.Ordinal);
        model.Submit();
        await ui.SettleAsync(model);
        Assert.False(model.State.RevisionChanged);
        Assert.Equal([0, 2, 2, 4, 0], requests.Select(request => request.Offset));
        Assert.All(requests, request =>
        {
            Assert.Null(request.ExpectedIndexRevision);
            Assert.Equal("synthetic", request.Query);
            Assert.Equal([1L], request.RootIds);
            Assert.Equal([".txt"], request.Extensions);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelDrainsBeforeReplacementAndLimitsTheBusyHintToTheFirstReply(bool refreshRoots)
    {
        TaskCompletionSource entered = NewSignal();
        TaskCompletionSource cancelled = NewSignal();
        TaskCompletionSource release = NewSignal();
        int calls = 0;
        StubReader reader = new()
        {
            Files = async (_, token) =>
            {
                switch (Interlocked.Increment(ref calls))
                {
                    case 1:
                        using (token.Register(() => cancelled.TrySetResult()))
                        {
                            entered.SetResult();
                            await release.Task.WaitAsync(Timeout);
                        }

                        return Ready(FilePage(revision: 101));
                    case 2 or 3:
                        return new(ExplorerReadState.Busy);
                    default:
                        return Ready(FilePage());
                }
            },
        };
        UiQueue ui = new();
        await using SearchViewModel model = new(reader, ui.Post);
        List<string> statuses = [];
        model.StatusChanged += statuses.Add;
        await ShowAsync(model, ui);
        model.SetQuery("synthetic");
        model.Submit();
        await entered.Task.WaitAsync(Timeout);
        await ui.UntilAsync(() => statuses.Contains("Searching the index."));
        model.Cancel();
        await ui.UntilAsync(() => statuses.Contains("Search cancelled."));
        if (refreshRoots)
        {
            model.RefreshRoots();
        }
        else
        {
            model.Submit();
        }

        try
        {
            await cancelled.Task.WaitAsync(Timeout);
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally
        {
            release.TrySetResult();
        }

        await ui.SettleAsync(model);
        if (refreshRoots)
        {
            model.Submit();
            await ui.SettleAsync(model);
        }

        Assert.True(model.State.CanRetry);
        Assert.Null(model.State.Page);
        Assert.DoesNotContain("Showing result 1.", statuses);
        model.Retry();
        await ui.SettleAsync(model);
        Assert.True(model.State.CanRetry);
        Assert.Equal("Search is busy. Retry or restart from the first page.", statuses[^1]);
        Assert.Equal(refreshRoots ? 0 : 1, statuses.Count(status => status.Contains("may still be stopping", StringComparison.Ordinal)));

        model.Retry();
        await ui.SettleAsync(model);
        Assert.Equal(1, model.State.Page?.Revision);
        Assert.Single(statuses, status => status == "Showing result 1.");
    }

    [Fact]
    public async Task QueuedReplyCannotOverwriteAnEditAndCompletedPageSurvivesOnlyValidVisibleNavigation()
    {
        bool hasGrant = true;
        StubReader reader = new()
        {
            Roots = _ => Task.FromResult(hasGrant ? Roots(Root(1)) : Roots()),
            Files = (_, _) => Task.FromResult(Ready(FilePage(next: 1))),
        };
        UiQueue ui = new();
        await using SearchViewModel model = new(reader, ui.Post);
        int renders = 0;
        model.StateChanged += _ => renders++;
        await ShowAsync(model, ui);
        ui.Flush();
        model.SetQuery("synthetic");
        ui.Flush();
        model.Submit();
        Action first = await ui.NextAsync();
        Action second = await ui.NextAsync();
        model.SetQuery("edited");
        int before = renders;
        first();
        second();
        Assert.Equal(before, renders);
        Assert.Null(model.State.Page);
        Assert.Equal(SearchView.Idle, model.State.View);

        model.Submit();
        await ui.SettleAsync(model);
        var complete = Assert.IsType<SearchPage>(model.State.Page);
        model.SetPresentation(visible: true, selected: false);
        Assert.Same(complete, model.State.Page);
        model.SetPresentation(visible: true, selected: true);
        await ui.SettleAsync(model);
        Assert.Same(complete, model.State.Page);
        Assert.True(model.State.CanContinue);

        model.SetPresentation(visible: true, selected: false);
        hasGrant = false;
        model.SetPresentation(visible: true, selected: true);
        await ui.SettleAsync(model);
        Assert.Null(model.State.Page);
        Assert.Equal(SearchView.NoGrants, model.State.View);

        hasGrant = true;
        model.RefreshRoots();
        await ui.SettleAsync(model);
        model.Submit();
        await ui.SettleAsync(model);
        model.SetPresentation(visible: true, selected: false);
        model.SetPresentation(visible: false, selected: false);
        Assert.Null(model.State.Page);
        Assert.Empty(model.State.Roots);
        await model.DisposeAsync();
        before = renders;
        ui.Flush();
        Assert.Equal(before, renders);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CriteriaEditedDuringRootRefreshInvalidatePagingWithoutDiscardingTheRootReply(bool returningToSearch)
    {
        TaskCompletionSource entered = NewSignal();
        TaskCompletionSource<ExplorerReadResult<ListIndexRootsResult>> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int rootReads = 0;
        List<SearchFilesRequest> requests = [];
        StubReader reader = new()
        {
            Roots = token =>
            {
                if (Interlocked.Increment(ref rootReads) == 1)
                {
                    return Task.FromResult(Roots(Root(1)));
                }

                entered.TrySetResult();
                return release.Task.WaitAsync(token);
            },
            Files = (request, _) =>
            {
                requests.Add(request);
                return Task.FromResult(Ready(FilePage(next: 1)));
            },
        };
        UiQueue ui = new();
        await using SearchViewModel model = new(reader, ui.Post);
        await ShowAsync(model, ui);
        model.SetQuery("original");
        model.Submit();
        await ui.SettleAsync(model);
        Assert.True(model.State.CanContinue);

        if (returningToSearch)
        {
            model.SetPresentation(visible: true, selected: false);
            model.SetPresentation(visible: true, selected: true);
        }
        else
        {
            model.RefreshRoots();
        }

        try
        {
            await entered.Task.WaitAsync(Timeout);
            Assert.Equal(SearchView.LoadingRoots, model.State.View);
            if (returningToSearch)
            {
                model.SetExtensions(".pdf");
            }
            else
            {
                model.SetQuery("edited");
            }

            Assert.Null(model.State.Page);
        }
        finally
        {
            release.TrySetResult(Roots(Root(1), Root(2)));
        }

        await ui.SettleAsync(model);
        Assert.Equal(2, rootReads);
        Assert.Equal([1L, 2L], model.State.EligibleRoots.Select(root => root.Id));
        Assert.Equal(SearchView.Idle, model.State.View);
        Assert.Null(model.State.Page);
        Assert.False(model.State.CanContinue);
        var refreshed = model.State;
        model.Continue();
        Assert.Same(refreshed, model.State);
        Assert.Single(requests);

        model.Submit();
        await ui.SettleAsync(model);
        Assert.Equal(2, requests.Count);
        Assert.Equal(0, requests[1].Offset);
        Assert.Equal(returningToSearch ? "original" : "edited", requests[1].Query);
        Assert.Equal(returningToSearch ? [".pdf"] : null, requests[1].Extensions);
    }

    [Fact]
    public async Task UnexpectedReaderFaultIsExplicitAndDoesNotWedgeTheNextSearch()
    {
        int calls = 0;
        StubReader reader = new()
        {
            Files = (_, _) => Interlocked.Increment(ref calls) == 1
                ? throw new IOException("Synthetic reader failure.")
                : Task.FromResult(Ready(FilePage())),
        };
        UiQueue ui = new();
        await using SearchViewModel model = new(reader, ui.Post);
        await ShowAsync(model, ui);
        model.SetQuery("synthetic");
        model.Submit();
        await ui.SettleAsync(model);
        Assert.Equal(SearchView.Failed, model.State.View);
        Assert.Equal(ExplorerReadState.ClientStateError, model.State.Failure);
        Assert.DoesNotContain("Synthetic reader failure", model.State.Status, StringComparison.Ordinal);

        model.Submit();
        await ui.SettleAsync(model);
        Assert.Equal(2, calls);
        Assert.Equal(SearchView.Results, model.State.View);
        Assert.Null(model.State.Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HideOrCloseCancelsPagingAndClearsResultsBeforeTheClientDrains(bool close)
    {
        TaskCompletionSource entered = NewSignal();
        TaskCompletionSource cancelled = NewSignal();
        TaskCompletionSource release = NewSignal();
        StubReader reader = new()
        {
            Files = async (request, token) =>
            {
                if (request.Offset == 0)
                {
                    return Ready(FilePage(next: 1));
                }

                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.SetResult();
                await release.Task.WaitAsync(Timeout);
                return Ready(FilePage());
            },
        };
        UiQueue ui = new();
        await using SearchViewModel model = new(reader, ui.Post);
        await ShowAsync(model, ui);
        model.SetQuery("synthetic");
        model.Submit();
        await ui.SettleAsync(model);
        model.Continue();
        await entered.Task.WaitAsync(Timeout);
        Task drain = Task.CompletedTask;
        try
        {
            if (close)
            {
                drain = model.DisposeAsync().AsTask();
                Assert.False(drain.IsCompleted);
            }
            else
            {
                model.SetPresentation(visible: false, selected: true);
            }

            await cancelled.Task.WaitAsync(Timeout);
            Assert.Null(model.State.Page);
            Assert.False(model.State.CanContinue);
        }
        finally
        {
            release.TrySetResult();
        }

        await drain.WaitAsync(Timeout);
        if (!close)
        {
            await ShowAsync(model, ui);
            Assert.Equal(SearchView.Idle, model.State.View);
            Assert.Null(model.State.Page);
        }
    }

    [Fact]
    public void SourceIdentitySurvivesInertDisplayProjection()
    {
        SearchResultRow row = SearchResultRow.From(new ContentMatch
        {
            RootId = 14,
            FileId = 23,
            Revision = 9,
            RelativePath = "synthetic\\control\t\u202E.pdf",
            Excerpt = "Start\r\n\tword\u200B\u2028\u2029\0\uD800 https://example.invalid/ <b>literal</b> \U0001F4C4",
            Rank = -1,
        });
        Assert.Equal((14L, 23L, 9L), (row.RootId, row.FileId, row.Revision));
        Assert.Equal("control<U+0009><U+202E>.pdf", row.Name);
        Assert.Equal("synthetic\\control<U+0009><U+202E>.pdf", row.Path);
        Assert.Equal("Start word<U+200B><U+2028><U+2029><U+0000><U+D800> https://example.invalid/ <b>literal</b> \U0001F4C4", row.Excerpt);
        Assert.Equal("File | Root 14 | Item 23 | Revision 9", row.Source);
        Assert.Equal("Synthetic<U+000A><U+2066> (root 3, offline)", SearchRootOption.From(new()
        {
            RootId = 3,
            DisplayName = "Synthetic\n\u2066",
            Enabled = true,
            Status = RootStatus.Offline,
            ContentAllowed = true,
        }).Label);
    }

    private static async Task ShowAsync(SearchViewModel model, UiQueue ui)
    {
        model.SetPresentation(visible: true, selected: true);
        await ui.SettleAsync(model);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ExplorerReadResult<T> Ready<T>(T value) where T : class => new(ExplorerReadState.Ready, value);
    private static ExplorerReadResult<ListIndexRootsResult> Roots(params QueryRoot[] roots) => Ready(new ListIndexRootsResult { Roots = roots });

    private static QueryRoot Root(long id, bool content = true, RootStatus status = RootStatus.Ready) => new()
    {
        RootId = id,
        DisplayName = $"Synthetic {id}",
        Enabled = true,
        ContentAllowed = content,
        Status = status,
    };

    private static SearchFilesResult FilePage(long revision = 1, int? next = null, int count = 1, bool partial = false) => new()
    {
        Entries = Enumerable.Range(5, count).Select(id => new MetadataMatch
        {
            RootId = 1,
            FileId = id,
            Revision = 1,
            RelativePath = "synthetic.txt",
            Name = "synthetic.txt",
            EntryType = EntryType.File,
            SizeBytes = 9,
            ModifiedAt = DateTimeOffset.UnixEpoch,
        }).ToArray(),
        IndexRevision = revision,
        NextOffset = next,
        Partial = partial,
    };

    private static SearchContentResult ContentPage(bool partial = false) =>
        new() { Matches = [], NextOffset = null, IndexRevision = 1, Partial = partial };

    private sealed class StubReader : ISearchReader
    {
        internal Func<CancellationToken, Task<ExplorerReadResult<ListIndexRootsResult>>> Roots { get; init; } =
            _ => Task.FromResult(SearchViewModelTests.Roots(Root(1)));
        internal Func<SearchFilesRequest, CancellationToken, Task<ExplorerReadResult<SearchFilesResult>>> Files { get; init; } =
            (_, _) => throw new InvalidOperationException("Unexpected metadata search.");
        internal Func<SearchContentRequest, CancellationToken, Task<ExplorerReadResult<SearchContentResult>>> Content { get; init; } =
            (_, _) => throw new InvalidOperationException("Unexpected full-text search.");

        public Task<ExplorerReadResult<ListIndexRootsResult>> RootsAsync(CancellationToken token) => Roots(token);
        public Task<ExplorerReadResult<SearchFilesResult>> SearchFilesAsync(SearchFilesRequest request, CancellationToken token) => Files(request, token);
        public Task<ExplorerReadResult<SearchContentResult>> SearchContentAsync(SearchContentRequest request, CancellationToken token) => Content(request, token);
    }

    private sealed class UiQueue
    {
        private readonly Channel<Action> _actions = Channel.CreateUnbounded<Action>();

        internal bool Post(Action action) => _actions.Writer.TryWrite(action);
        internal Task<Action> NextAsync() => _actions.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        internal Task SettleAsync(SearchViewModel model) => UntilAsync(() => !model.State.IsLoading);

        internal async Task UntilAsync(Func<bool> done)
        {
            while (!done())
            {
                (await NextAsync())();
            }
        }

        internal void Flush()
        {
            while (_actions.Reader.TryRead(out var action))
            {
                action();
            }
        }
    }
}
