using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop.Tray;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.Desktop.Search;

internal sealed class SearchViewModel(ISearchReader reader, Func<Action, bool> tryPost) : IAsyncDisposable
{
    private readonly object _gate = new();
    private SearchState _state = new();
    private string _query = string.Empty;
    private string _extensions = string.Empty;
    private string? _lastStatus;
    private Criteria? _submitted;
    private Work? _pending;
    private Task? _loop;
    private CancellationTokenSource? _active;
    private Task? _cancellation;
    private long _generation;
    private bool _activeSearch;
    private bool _mayBeStopping;
    private bool _visible;
    private bool _selected;
    private bool _closed;

    internal event Action<SearchState>? StateChanged;
    internal event Action<string>? StatusChanged;

    internal SearchState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    private bool IsPresented => _visible && _selected;

    internal void SetPresentation(bool visible, bool selected) => Update(state =>
    {
        bool wasPresented = IsPresented;
        if (visible == _visible && selected == _selected)
        {
            return null;
        }

        _visible = visible;
        _selected = selected;
        if (!visible)
        {
            InvalidateLocked();
            _submitted = null;
            return new() { Mode = state.Mode, RootId = state.RootId, MustSelectRoot = state.MustSelectRoot };
        }

        if (IsPresented && !wasPresented)
        {
            return EnqueueLocked(state);
        }

        if (wasPresented && !IsPresented)
        {
            InvalidateLocked();
            return Settled(state);
        }

        return null;
    });

    internal void SetMode(SearchMode mode) => Update(state =>
    {
        if (!IsPresented || state.Mode == mode || state.View == SearchView.LoadingRoots)
        {
            return null;
        }

        bool mustSelect = state.MustSelectRoot || (state.RootsKnown && state.RootId is { } id
            && !state.Roots.Any(root => root.Id == id && (mode == SearchMode.Metadata || root.ContentAllowed)));
        return ChangeCriteriaLocked(state with { Mode = mode, MustSelectRoot = mustSelect });
    });

    internal void SelectRoot(long? id) => Update(state =>
        IsPresented && state.RootsKnown && state.View != SearchView.LoadingRoots
        && (state.MustSelectRoot || id != state.RootId) && (id is null || state.EligibleRoots.Any(root => root.Id == id))
            ? ChangeCriteriaLocked(state with { RootId = id, MustSelectRoot = false }) : null);

    internal void SetQuery(string query) => Update(state =>
    {
        if (_query == query)
        {
            return null;
        }

        _query = query;
        return ChangeCriteriaLocked(state);
    });

    internal void SetExtensions(string extensions) => Update(state =>
    {
        if (_extensions == extensions)
        {
            return null;
        }

        _extensions = extensions;
        return state.Mode == SearchMode.FullText ? null : ChangeCriteriaLocked(state);
    });

    internal void RefreshRoots() => Update(state => IsPresented && !state.IsLoading ? EnqueueLocked(state) : null);

    internal void Submit() => Update(state =>
    {
        if (!IsPresented || !state.CanSearch)
        {
            return null;
        }

        if (!QueryInput.IsSearchQuery(_query))
        {
            return ChangeCriteriaLocked(state) with
            {
                View = SearchView.InvalidInput,
                InputError = "Enter a nonblank query of at most 1,024 valid Unicode characters.",
            };
        }

        IReadOnlyList<string>? extensions = null;
        if (state.Mode == SearchMode.Metadata && !QueryInput.TryNormalizeExtensions(
                _extensions.Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                out extensions))
        {
            return ChangeCriteriaLocked(state) with
            {
                View = SearchView.InvalidInput,
                InputError = "Use up to 32 distinct dotted extensions (for example, .pdf, .txt).",
            };
        }

        _submitted = new(state.Mode, _query, state.RootId, extensions);
        return EnqueueLocked(state, _submitted);
    });

    internal void Continue() => Update(state => IsPresented && state.CanContinue
        && state.Page?.NextOffset is { } offset && _submitted is { } submitted ? EnqueueLocked(state, submitted, offset) : null);

    internal void Retry() => Update(state => IsPresented && state.CanRetry
        && state.RetryOffset is { } offset && _submitted is { } submitted ? EnqueueLocked(state, submitted, offset) : null);

    internal void Cancel() => Update(state =>
    {
        if (!IsPresented || !state.IsLoading)
        {
            return null;
        }

        InvalidateLocked();
        return Settled(state.View == SearchView.LoadingRoots ? ForgetRoots(state) : state) with { View = SearchView.Cancelled };
    });

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_closed)
            {
                _closed = true;
                _state = new();
                _submitted = null;
                _query = _extensions = string.Empty;
                InvalidateLocked();
            }

            return _loop is { } loop ? new(loop) : default;
        }
    }

    private SearchState ChangeCriteriaLocked(SearchState state)
    {
        _submitted = null;
        state = state with { Page = null, RevisionChanged = false };
        if (state.View == SearchView.LoadingRoots)
        {
            return state;
        }

        InvalidateLocked();
        return state.RootsKnown ? Settled(state) : SettledOrFailed(state);
    }

    private SearchState EnqueueLocked(SearchState state, Criteria? criteria = null, int offset = 0)
    {
        InvalidateLocked();
        if (criteria is null)
        {
            _mayBeStopping = false;
        }

        SearchState loading = Settled(state) with { View = criteria is null ? SearchView.LoadingRoots : SearchView.Loading };
        _pending = new(_generation, loading, criteria, offset, _mayBeStopping);
        _loop ??= Task.Run(RunAsync);
        return loading;
    }

    private void InvalidateLocked()
    {
        _generation++;
        _pending = null;
        if (_active is { } active)
        {
            _mayBeStopping |= _activeSearch;
            _cancellation ??= active.CancelAsync();
        }
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                Work work;
                using CancellationTokenSource attempt = new();
                lock (_gate)
                {
                    if (_pending is not { } pending)
                    {
                        return;
                    }

                    work = pending;
                    _pending = null;
                    _active = attempt;
                    _activeSearch = work.Criteria is not null;
                }

                SearchState result;
                try
                {
                    result = await ReadStateAsync(work, attempt.Token).ConfigureAwait(false);
                }
                finally
                {
                    Task cancellation;
                    lock (_gate)
                    {
                        cancellation = _cancellation ?? Task.CompletedTask;
                        _active = null;
                        _cancellation = null;
                    }

                    await cancellation.ConfigureAwait(false);
                }

                if (!attempt.IsCancellationRequested && !DesktopOperation.TryPost(tryPost, () => Apply(work, result)))
                {
                    DispatcherUnavailable(work.Generation);
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                // Work can arrive between observing an empty queue and releasing the loop.
                _loop = _pending is not null ? Task.Run(RunAsync) : null;
            }
        }
    }

    private async Task<SearchState> ReadStateAsync(Work work, CancellationToken token)
    {
        Task<SearchState> read = ExecuteAsync();
        Task completion = read;
        await completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (read.IsCompletedSuccessfully || read.Exception?.Flatten().InnerExceptions.Any(static error =>
            error is OutOfMemoryException or StackOverflowException or AccessViolationException) == true)
        {
            return await read.ConfigureAwait(false);
        }

        return Failed(work.Criteria is null ? ForgetRoots(work.State) : work.State, ExplorerReadState.ClientStateError);

        async Task<SearchState> ExecuteAsync() => work.Criteria is { } criteria
            ? await ReadPageAsync(work, criteria, token).ConfigureAwait(false)
            : SettledOrFailed(await RefreshRootsAsync(work.State, token).ConfigureAwait(false));
    }

    private async Task<SearchState> ReadPageAsync(Work work, Criteria criteria, CancellationToken token)
    {
        SearchState state = work.State;
        IReadOnlyList<long>? roots = criteria.RootId is { } rootId ? (long[])[rootId] : null;
        ExplorerReadResult<SearchPage> reply = criteria.Mode == SearchMode.Metadata
            ? Project(await reader.SearchFilesAsync(new()
            {
                Query = criteria.Query,
                RootIds = roots,
                Extensions = criteria.Extensions,
                Offset = work.Offset,
            }, token).ConfigureAwait(false), data => new(data.Entries.Select(SearchResultRow.From).ToArray(),
                work.Offset, data.NextOffset, data.IndexRevision, data.Partial))
            : Project(await reader.SearchContentAsync(new()
            {
                Query = criteria.Query,
                RootIds = roots,
                Offset = work.Offset,
            }, token).ConfigureAwait(false), data => new(data.Matches.Select(SearchResultRow.From).ToArray(),
                work.Offset, data.NextOffset, data.IndexRevision, data.Partial));
        token.ThrowIfCancellationRequested();

        if (reply is not { State: ExplorerReadState.Ready, Value: { } page })
        {
            ExplorerReadState failure = FailureOf(reply);
            if (criteria.RootId is not null && failure is ExplorerReadState.RootUnavailable or ExplorerReadState.RootDisabled
                or ExplorerReadState.AccessDenied or ExplorerReadState.Unavailable)
            {
                state = await RefreshRootsAsync(state, token).ConfigureAwait(false);
                if (failure is ExplorerReadState.RootUnavailable or ExplorerReadState.RootDisabled
                    || (!state.RootsKnown && failure == ExplorerReadState.AccessDenied))
                {
                    state = state with { MustSelectRoot = true };
                }

                if (failure == ExplorerReadState.Unavailable && state.SelectedRootStatus == RootStatus.Offline)
                {
                    failure = ExplorerReadState.RootOffline;
                }
            }
            else if (failure is ExplorerReadState.AccessDenied or ExplorerReadState.Unprovisioned or ExplorerReadState.IdentityUnverified
                or ExplorerReadState.Disconnected)
            {
                state = ForgetRoots(state);
            }

            return Failed(state, failure, reply.CorrelationId, failure == ExplorerReadState.Busy ? work.Offset : null, work.MayBeStopping);
        }

        if ((page.NextOffset is { } next && (next <= work.Offset || next > 10_000))
            || (criteria.RootId is { } id && page.Rows.Any(row => row.RootId != id)))
        {
            return Failed(state, ExplorerReadState.InvalidMessage);
        }

        if (page.Rows.Count == 0 && !page.Partial && page.NextOffset is null)
        {
            state = await RefreshRootsAsync(state, token).ConfigureAwait(false);
            if (!state.CanSearch)
            {
                return SettledOrFailed(state);
            }
        }

        return Settled(state with
        {
            Page = page,
            RevisionChanged = work.Offset > 0 && (state.RevisionChanged || (state.Page is { } previous && previous.Revision != page.Revision)),
        });
    }

    private async Task<SearchState> RefreshRootsAsync(SearchState state, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var reply = await reader.RootsAsync(token).ConfigureAwait(false);
        if (reply is not { State: ExplorerReadState.Ready, Value: { } data })
        {
            return Failed(ForgetRoots(state), FailureOf(reply), reply.CorrelationId);
        }

        SearchState refreshed = state with
        {
            Roots = data.Roots.Where(root => root.Enabled).Select(SearchRootOption.From).ToArray(),
            RootsKnown = true,
        };
        var eligible = refreshed.EligibleRoots.Select(root => root.Id).ToHashSet();
        bool mustSelect = state.MustSelectRoot || (state.RootId is { } id && !eligible.Contains(id));
        bool scopeLost = mustSelect || (state.RootId is null && (state.EligibleRoots.Any(root => !eligible.Contains(root.Id))
            || state.Page?.Rows.Any(row => !eligible.Contains(row.RootId)) == true));

        return scopeLost
            ? refreshed with { MustSelectRoot = mustSelect, Page = null, RevisionChanged = false }
            : refreshed;
    }

    private static ExplorerReadResult<SearchPage> Project<T>(ExplorerReadResult<T> result, Func<T, SearchPage> project) where T : class =>
        result is { State: ExplorerReadState.Ready, Value: { } value }
            ? new(ExplorerReadState.Ready, project(value))
            : new(FailureOf(result), CorrelationId: result.CorrelationId);

    private static ExplorerReadState FailureOf<T>(ExplorerReadResult<T> result) where T : class =>
        result.State == ExplorerReadState.Ready ? ExplorerReadState.InvalidMessage : result.State;

    private static SearchState ForgetRoots(SearchState state) =>
        state with { Roots = [], RootsKnown = false, Page = null, RevisionChanged = false };

    private static SearchState SettledOrFailed(SearchState state) => state.Failure is not null ? state : Settled(state);

    private static SearchState Settled(SearchState state) => state with
    {
        RetryOffset = null,
        Failure = null,
        CorrelationId = null,
        InputError = null,
        View = state switch
        {
            { RootsKnown: false } => SearchView.Idle,
            _ when !state.EligibleRoots.Any() => SearchView.NoGrants,
            { MustSelectRoot: true } => SearchView.PickRoot,
            { Page.Partial: true } => SearchView.Partial,
            { Page.Rows.Count: > 0 } => SearchView.Results,
            { Page.Offset: > 0, Page.NextOffset: null } => SearchView.End,
            { Page.NextOffset: null, Page: not null } => SearchView.Empty,
            { Page: not null } => SearchView.Results,
            _ => SearchView.Idle,
        },
    };

    private static SearchState Failed(SearchState state, ExplorerReadState failure, Guid? correlationId = null,
        int? retryOffset = null, bool mayBeStopping = false) =>
        (failure is ExplorerReadState.Busy or ExplorerReadState.SizeLimit
            ? state : state with { Page = null, RevisionChanged = false }) with
        {
            View = SearchView.Failed,
            Failure = failure,
            CorrelationId = correlationId,
            RetryOffset = retryOffset,
            MayBeStopping = retryOffset is not null && mayBeStopping,
        };

    private void Update(Func<SearchState, SearchState?> update)
    {
        SearchState state;
        long generation;
        lock (_gate)
        {
            if (_closed || update(_state) is not { } changed)
            {
                return;
            }

            state = _state = changed;
            generation = _generation;
        }

        if (!DesktopOperation.TryPost(tryPost, () => Notify(state, generation)))
        {
            DispatcherUnavailable(generation);
        }
    }

    private void Apply(Work work, SearchState state)
    {
        lock (_gate)
        {
            if (_closed || !IsPresented || work.Generation != _generation)
            {
                return;
            }

            if (work.Criteria is null)
            {
                // Edits don't cancel a root refresh, but its old page is no longer applicable.
                if (_submitted is null && state.Page is not null)
                {
                    state = SettledOrFailed(state with { Page = null, RevisionChanged = false });
                }
            }
            else
            {
                // The next applied search reply consumes the hint, including a Busy reply.
                _mayBeStopping = false;
            }

            _state = state;
        }

        Notify(state, work.Generation);
    }

    private void Notify(SearchState state, long generation)
    {
        string? updatedStatus = null;
        lock (_gate)
        {
            if (_closed || generation != _generation || !ReferenceEquals(state, _state))
            {
                return;
            }

            string status = state.Status;
            if (status != _lastStatus)
            {
                updatedStatus = _lastStatus = status;
            }
        }

        StateChanged?.Invoke(state);
        if (updatedStatus is not null)
        {
            StatusChanged?.Invoke(updatedStatus);
        }
    }

    private void DispatcherUnavailable(long generation)
    {
        lock (_gate)
        {
            if (!_closed && generation == _generation)
            {
                InvalidateLocked();
                _state = Failed(ForgetRoots(_state), ExplorerReadState.ClientStateError);
            }
        }
    }

    private sealed record Criteria(SearchMode Mode, string Query, long? RootId, IReadOnlyList<string>? Extensions);
    private sealed record Work(long Generation, SearchState State, Criteria? Criteria, int Offset, bool MayBeStopping);
}
