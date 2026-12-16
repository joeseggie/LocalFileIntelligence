using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.Desktop.Explorer;

internal enum ExplorerView { Hidden, Loading, PickRoot, NoRoots, Ready, Empty, EndOfListing, Indexing, Incomplete, InvalidFilter, Failed }

internal sealed record DirectoryExplorerState
{
    public ExplorerView View { get; init; }
    public IReadOnlyList<QueryRoot> Roots { get; init; } = [];
    public long? RootId { get; init; }
    public string Path { get; init; } = string.Empty;
    public EntryTypeFilter TypeFilter { get; init; }
    public IReadOnlyList<string>? Extensions { get; init; }
    public ListDirectoryResult? Page { get; init; }
    public GetDirectoryTreeResult? Tree { get; init; }
    public GetFileMetadataResult? Details { get; init; }
    public ExplorerReadState? Failure { get; init; }
    public Guid? CorrelationId { get; init; }
    public bool RevisionChanged { get; init; }
    public RootStatus? SelectedRootStatus => Roots.FirstOrDefault(root => root.RootId == RootId)?.Status;
    public bool IsIndexing => SelectedRootStatus is RootStatus.Pending or RootStatus.Scanning;
    public bool ShowSeparateRevisionNotice => RevisionChanged && SelectedRootStatus is RootStatus.Ready or RootStatus.Paused;
}

internal sealed class DirectoryExplorerViewModel(IDirectoryExplorerReader reader, Func<Action, bool> tryPost) : IAsyncDisposable
{
    private enum ActionKind { Roots, Page, Tree, Details }

    private readonly object _gate = new();
    private DirectoryExplorerState _state = new();
    private Work? _pending;
    private Task? _loop;
    private CancellationTokenSource? _active;
    private Task? _cancelling;
    private long _generation;
    private bool _visible;
    private bool _closed;

    internal event Action<DirectoryExplorerState>? StateChanged;

    internal DirectoryExplorerState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    internal void SetVisible(bool visible)
    {
        DirectoryExplorerState changed;
        lock (_gate)
        {
            if (_closed || visible == _visible)
            {
                return;
            }

            _visible = visible;
            _state = new();
            if (visible)
            {
                EnqueueLocked(new(ActionKind.Roots, _state));
            }
            else
            {
                StopLocked();
            }

            changed = _state;
        }

        Publish(changed);
    }

    internal void SelectRoot(long rootId) => Schedule(state => state.Roots.Any(root => root.RootId == rootId)
        ? new(ActionKind.Page, NewFolder(state, rootId, string.Empty)) : null);

    internal void Navigate(string relativePath) => Schedule(state => state.RootId is { } id
        ? new(ActionKind.Page, NewFolder(state, id, relativePath)) : null);

    internal void ApplyFilters(EntryTypeFilter type, IReadOnlyList<string>? extensions)
    {
        DirectoryExplorerState changed;
        lock (_gate)
        {
            if (_closed || !_visible || _state.RootId is not { } id)
            {
                return;
            }

            if (Enum.IsDefined(type) && TryNormalizeExtensions(extensions, out var normalized))
            {
                EnqueueLocked(new(ActionKind.Page, NewFolder(_state, id, _state.Path) with { TypeFilter = type, Extensions = normalized }));
            }
            else
            {
                _state = _state with { View = ExplorerView.InvalidFilter, Failure = null, CorrelationId = null };
            }

            changed = _state;
        }

        Publish(changed);
    }

    internal void Refresh() => Schedule(state => state.RootId.HasValue
        ? new(ActionKind.Page, state, RefreshRoot: true)
        : new(ActionKind.Roots, state));

    internal void Continue() => Schedule(state => state.RootId.HasValue && state.Page?.NextOffset is { } offset
        ? new(ActionKind.Page, state, Offset: offset) : null);

    internal void LoadTree() => Schedule(state => state.RootId.HasValue ? new(ActionKind.Tree, state) : null);

    internal void SelectEntry(long id) => Schedule(state => state.RootId.HasValue && id > 0
        ? new(ActionKind.Details, state with { Details = null }, EntryId: id) : null);

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _closed = true;
            _visible = false;
            _state = new();
            StopLocked();
            return _loop is { } loop ? new(loop) : default;
        }
    }

    private void Schedule(Func<DirectoryExplorerState, Work?> create)
    {
        DirectoryExplorerState changed;
        lock (_gate)
        {
            if (_closed || !_visible || create(_state) is not { } work)
            {
                return;
            }

            EnqueueLocked(work);
            changed = _state;
        }

        Publish(changed);
    }

    private void EnqueueLocked(Work work)
    {
        StopLocked();
        DirectoryExplorerState state = work.Kind switch
        {
            ActionKind.Page when work.State.Tree is not null => work.State with { Tree = null, Details = null },
            ActionKind.Tree => work.State with { Page = null, Details = null, RevisionChanged = false },
            _ => work.State,
        };
        _state = state with { View = ExplorerView.Loading, Failure = null, CorrelationId = null };
        _pending = work with { Generation = _generation, State = _state };
        _loop ??= Task.Run(RunAsync);
    }

    private void StopLocked()
    {
        _generation++;
        _pending = null;
        if (_active is { } active)
        {
            _cancelling ??= active.CancelAsync();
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
                }

                DirectoryExplorerState result;
                try
                {
                    result = await ReadStateAsync(work, attempt.Token).ConfigureAwait(false);
                }
                finally
                {
                    Task? cancelling;
                    lock (_gate)
                    {
                        _active = null;
                        cancelling = _cancelling;
                        _cancelling = null;
                    }

                    if (cancelling is not null)
                    {
                        await cancelling.ConfigureAwait(false);
                    }
                }

                lock (_gate)
                {
                    if (!_visible || work.Generation != _generation || attempt.IsCancellationRequested)
                    {
                        continue;
                    }

                    _state = result;
                }

                Publish(result);
            }
        }
        finally
        {
            lock (_gate)
            {
                // A request can arrive after this loop sees an empty queue, but before it releases ownership.
                _loop = _pending is not null ? Task.Run(RunAsync) : null;
            }
        }
    }

    private async Task<DirectoryExplorerState> ReadStateAsync(Work work, CancellationToken token)
    {
        Task<DirectoryExplorerState> read = ExecuteAsync(work, token);
        Task completion = read;
        await completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (read.Exception?.Flatten().InnerExceptions.Any(static error =>
            error is OutOfMemoryException or StackOverflowException or AccessViolationException) == true)
        {
            return await read.ConfigureAwait(false);
        }

        return read.IsCompletedSuccessfully ? read.Result : Failed(work.State, ExplorerReadState.ClientStateError);
    }

    private async Task<DirectoryExplorerState> ExecuteAsync(Work work, CancellationToken token)
    {
        DirectoryExplorerState state = work.State;
        if (work.Kind == ActionKind.Roots)
        {
            var roots = await reader.RootsAsync(token).ConfigureAwait(false);
            return roots is { State: ExplorerReadState.Ready, Value: { } list }
                ? state with { Roots = list.Roots, View = list.Roots.Count == 0 ? ExplorerView.NoRoots : ExplorerView.PickRoot }
                : Failed(state, FailureOf(roots), roots.CorrelationId);
        }

        long id = state.RootId ?? throw new InvalidOperationException("The explorer does not have a selected root.");
        if (work.Kind == ActionKind.Page)
        {
            if (work.RefreshRoot)
            {
                state = await RefreshRootAsync(state, token).ConfigureAwait(false);
                if (state.Failure is not null)
                {
                    return state;
                }
            }

            var page = await reader.PageAsync(new()
            {
                RootId = id,
                RelativePath = state.Path,
                Offset = work.Offset,
                EntryType = state.TypeFilter,
                Extensions = state.Extensions,
            }, token).ConfigureAwait(false);
            if (page is not { State: ExplorerReadState.Ready, Value: { } data } || data.RootId != id)
            {
                return await ClassifyFailureAsync(state, FailureOf(page), page.CorrelationId, work.Kind, token, work.RefreshRoot)
                    .ConfigureAwait(false);
            }

            bool changed = work.Offset > 0 && (state.RevisionChanged || state.Page?.IndexRevision != data.IndexRevision);
            bool exhausted = data.Entries.Count == 0 && data.NextOffset is null && !data.Partial;
            state = state with { Page = data, Path = data.RelativePath, RevisionChanged = changed, Details = null };
            if (exhausted)
            {
                return await ClassifyEmptyAsync(state, work.Offset > 0 ? ExplorerView.EndOfListing : ExplorerView.Empty, token,
                    work.RefreshRoot)
                    .ConfigureAwait(false);
            }

            return state with { View = data.Partial ? ExplorerView.Incomplete : ExplorerView.Ready };
        }

        if (work.Kind == ActionKind.Tree)
        {
            var tree = await reader.TreeAsync(new() { RootId = id, RelativePath = state.Path }, token).ConfigureAwait(false);
            if (tree is not { State: ExplorerReadState.Ready, Value: { } data } || data.RootId != id)
            {
                return await ClassifyFailureAsync(state, FailureOf(tree), tree.CorrelationId, work.Kind, token).ConfigureAwait(false);
            }

            state = state with { Tree = data, Path = data.RelativePath };
            return data.Entries.Count == 0 && !data.Truncated
                ? await ClassifyEmptyAsync(state, ExplorerView.Empty, token).ConfigureAwait(false)
                : state with { View = data.Truncated ? ExplorerView.Incomplete : ExplorerView.Ready };
        }

        var metadata = await reader.MetadataAsync(new() { FileId = work.EntryId }, token).ConfigureAwait(false);
        return metadata is { State: ExplorerReadState.Ready, Value: { } item } && item.RootId == id && item.FileId == work.EntryId
            ? state with
            {
                Details = item,
                View = state.Page?.Partial == true || state.Tree?.Truncated == true ? ExplorerView.Incomplete : ExplorerView.Ready,
            }
            : await ClassifyFailureAsync(state, FailureOf(metadata), metadata.CorrelationId, work.Kind, token).ConfigureAwait(false);
    }

    private async Task<DirectoryExplorerState> ClassifyEmptyAsync(DirectoryExplorerState state, ExplorerView whenReady, CancellationToken token,
        bool rootStatusRefreshed = false)
    {
        DirectoryExplorerState updated = rootStatusRefreshed ? state : await RefreshRootAsync(state, token).ConfigureAwait(false);
        return updated.Failure is not null ? updated
            : updated with { View = updated.IsIndexing ? ExplorerView.Indexing : whenReady };
    }

    private async Task<DirectoryExplorerState> ClassifyFailureAsync(DirectoryExplorerState state, ExplorerReadState failure,
        Guid? correlationId, ActionKind kind, CancellationToken token, bool rootStatusRefreshed = false)
    {
        if (failure is ExplorerReadState.Unavailable or ExplorerReadState.EntryUnavailable)
        {
            if (!rootStatusRefreshed)
            {
                state = await RefreshRootAsync(state, token).ConfigureAwait(false);
            }

            if (state.Failure is not null)
            {
                return state;
            }

            if (failure == ExplorerReadState.EntryUnavailable && kind != ActionKind.Details && state.IsIndexing)
            {
                return state with { View = ExplorerView.Indexing, Page = null, Tree = null, Details = null };
            }
        }

        return Failed(state, failure, correlationId, kind == ActionKind.Details && failure == ExplorerReadState.EntryUnavailable);
    }

    private async Task<DirectoryExplorerState> RefreshRootAsync(DirectoryExplorerState state, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var roots = await reader.RootsAsync(token).ConfigureAwait(false);
        if (roots is not { State: ExplorerReadState.Ready, Value: { } list })
        {
            return Failed(state, FailureOf(roots), roots.CorrelationId);
        }

        state = state with { Roots = list.Roots };
        return state.SelectedRootStatus switch
        {
            null => Failed(state, ExplorerReadState.RootUnavailable),
            RootStatus.Offline => Failed(state, ExplorerReadState.RootOffline),
            RootStatus.AccessDenied => Failed(state, ExplorerReadState.AccessDenied),
            RootStatus.Error => Failed(state, ExplorerReadState.Unavailable),
            _ => state,
        };
    }

    private static bool TryNormalizeExtensions(IReadOnlyList<string>? extensions, out IReadOnlyList<string>? normalized)
    {
        normalized = null;
        if (extensions is not { Count: > 0 })
        {
            return true;
        }

        List<string> literals = [];
        foreach (string extension in extensions)
        {
            string? trimmed = extension?.Trim();
            if (trimmed is not { Length: >= 2 and <= 17 } || trimmed[0] != '.' || !trimmed.Skip(1).All(char.IsAsciiLetterOrDigit))
            {
                return false;
            }

            string literal = trimmed.ToLowerInvariant();
            if (!literals.Contains(literal, StringComparer.Ordinal))
            {
                if (literals.Count == 32)
                {
                    return false;
                }

                literals.Add(literal);
            }
        }

        normalized = literals.AsReadOnly();
        return true;
    }

    private static DirectoryExplorerState NewFolder(DirectoryExplorerState state, long id, string path) =>
        new() { Roots = state.Roots, RootId = id, Path = path };

    private static ExplorerReadState FailureOf<T>(ExplorerReadResult<T> result) where T : class =>
        result.State == ExplorerReadState.Ready ? ExplorerReadState.InvalidMessage : result.State;

    private static DirectoryExplorerState Failed(DirectoryExplorerState state, ExplorerReadState failure, Guid? correlationId = null,
        bool detailsOnly = false) => (failure is ExplorerReadState.Busy or ExplorerReadState.SizeLimit || detailsOnly
        ? state : state with { Page = null, Tree = null, Details = null, RevisionChanged = false }) with
        {
            View = ExplorerView.Failed,
            Failure = failure,
            CorrelationId = correlationId,
        };

    private void Publish(DirectoryExplorerState state)
    {
        try
        {
            if (tryPost(() => NotifyCurrent(state)))
            {
                return;
            }
        }
        catch (InvalidOperationException)
        {
            // A closed dispatcher cannot deliver the failure notification.
        }

        lock (_gate)
        {
            if (!_closed && ReferenceEquals(_state, state))
            {
                StopLocked();
                _state = Failed(state, ExplorerReadState.ClientStateError);
            }
        }
    }

    private void NotifyCurrent(DirectoryExplorerState state)
    {
        Action<DirectoryExplorerState>? notify;
        lock (_gate)
        {
            notify = !_closed && ReferenceEquals(_state, state) ? StateChanged : null;
        }

        notify?.Invoke(state);
    }

    private sealed record Work(ActionKind Kind, DirectoryExplorerState State, int Offset = 0, long EntryId = 0, long Generation = 0,
        bool RefreshRoot = false);
}
