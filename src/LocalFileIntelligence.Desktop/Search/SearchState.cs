using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.Desktop.Search;

internal enum SearchMode { Metadata, FullText }

internal enum SearchView { Idle, LoadingRoots, Loading, Cancelled, Results, Empty, End, Partial, NoGrants, PickRoot, InvalidInput, Failed }

internal sealed record SearchRootOption(long? Id, string Label, RootStatus? Status, bool ContentAllowed)
{
    internal static SearchRootOption All { get; } = new(null, "All granted roots", null, true);

    internal static SearchRootOption From(QueryRoot root)
    {
        string availability = root.Status switch
        {
            RootStatus.AccessDenied => "access denied",
            RootStatus.Error => "index unavailable",
            _ => root.Status.ToString().ToLowerInvariant(),
        };
        return new(root.RootId, $"{SearchText.Display(root.DisplayName)} (root {root.RootId}, {availability})",
            root.Status, root.ContentAllowed);
    }
}

internal sealed record SearchPage(IReadOnlyList<SearchResultRow> Rows, int Offset, int? NextOffset, long Revision, bool Partial);

internal sealed record SearchState
{
    internal SearchMode Mode { get; init; }
    internal SearchView View { get; init; }
    internal IReadOnlyList<SearchRootOption> Roots { get; init; } = [];
    internal bool RootsKnown { get; init; }
    internal long? RootId { get; init; }
    internal bool MustSelectRoot { get; init; }
    internal SearchPage? Page { get; init; }
    internal bool RevisionChanged { get; init; }
    internal int? RetryOffset { get; init; }
    internal bool MayBeStopping { get; init; }
    internal ExplorerReadState? Failure { get; init; }
    internal Guid? CorrelationId { get; init; }
    internal string? InputError { get; init; }

    internal IEnumerable<SearchRootOption> EligibleRoots => Roots.Where(root => Mode == SearchMode.Metadata || root.ContentAllowed);
    internal RootStatus? SelectedRootStatus => Roots.FirstOrDefault(root => root.Id == RootId)?.Status;
    internal bool CanSearch => RootsKnown && !MustSelectRoot && View != SearchView.LoadingRoots && EligibleRoots.Any();
    internal bool IsLoading => View is SearchView.Loading or SearchView.LoadingRoots;
    internal bool CanContinue => CanSearch && !IsLoading && Failure is null && Page?.NextOffset is not null;
    internal bool CanRetry => CanSearch && RetryOffset is not null;
    internal bool CanRestart => CanSearch && !IsLoading && (Page is not null || RetryOffset is not null || Failure == ExplorerReadState.SizeLimit);

    internal string Status
    {
        get
        {
            string corpus = Mode == SearchMode.FullText ? "currently indexed text" : "currently indexed names and paths";
            int count = Page?.Rows.Count ?? 0;
            int start = (Page?.Offset ?? 0) + 1;
            string status = View switch
            {
                SearchView.Idle => RootsKnown ? "Enter search terms, choose a scope, and select Search." : "Refresh roots to choose a search scope.",
                SearchView.LoadingRoots => "Checking granted roots.",
                SearchView.Loading => "Searching the index.",
                SearchView.Cancelled => RootsKnown ? "Search cancelled." : "Cancelled. Refresh roots to continue.",
                SearchView.Results when count == 0 => $"No results shown on the page starting at position {start}.",
                SearchView.Results when count == 1 => $"Showing result {start}.",
                SearchView.Results => $"Showing results {start}-{start + count - 1}.",
                SearchView.Empty => $"No matches in {corpus}.",
                SearchView.End => $"No more matches in {corpus}.",
                SearchView.Partial when count == 0 => $"No results could be shown on this partial page starting at position {start}."
                    + " Some matches or roots were unavailable.",
                SearchView.Partial => $"Partial page starting at position {start}: {count} shown. Some matches or roots were unavailable.",
                SearchView.NoGrants => Mode == SearchMode.FullText
                    ? "No granted roots allow full-text search." : "No enabled roots are granted for metadata search.",
                SearchView.PickRoot => "The previous root is not eligible for this search. Choose a granted root or explicitly select All.",
                SearchView.InvalidInput => InputError ?? "Check the search criteria.",
                SearchView.Failed => FailureText(),
                _ => throw new InvalidOperationException("Unknown search state."),
            };
            if (View is SearchView.Empty or SearchView.End && EligibleRoots.Any(root =>
                (RootId is null || root.Id == RootId) && root.Status is RootStatus.Pending or RootStatus.Scanning))
            {
                status += " Indexing is in progress in the selected scope.";
            }

            if (RevisionChanged && View != SearchView.LoadingRoots)
            {
                status += " Results changed; restart from the first page.";
            }

            return CorrelationId is { } id ? $"{status} Reference: {id:D}." : status;
        }
    }

    private string FailureText() => Failure switch
    {
        ExplorerReadState.Busy when MayBeStopping => "Search is busy. The previous search may still be stopping. Retry or restart from the first page.",
        ExplorerReadState.Busy when RetryOffset is not null => "Search is busy. Retry or restart from the first page.",
        ExplorerReadState.Busy => "The service is busy. Refresh roots to try again.",
        ExplorerReadState.Disconnected => "Could not reach the service. Reconnect and refresh roots.",
        ExplorerReadState.Unprovisioned => "Query access has not been provisioned for this account.",
        ExplorerReadState.IdentityUnverified => "The service identity could not be verified.",
        ExplorerReadState.AccessDenied => "Access was denied. Review query access or content consent and refresh roots.",
        ExplorerReadState.RootUnavailable => "The selected root is no longer available. Choose a granted root.",
        ExplorerReadState.RootDisabled => "The selected root is disabled. Choose a different granted root.",
        ExplorerReadState.RootOffline => "The selected root is offline. Bring it online or choose another granted root.",
        ExplorerReadState.Unavailable => "Search is unavailable. A granted root may be offline or unreachable, or the service may need an update."
            + " Refresh roots or choose a specific root.",
        ExplorerReadState.Incompatible => "The service is not compatible with this app.",
        ExplorerReadState.SizeLimit => "The search reached a size limit. Use fewer terms, choose a smaller granted scope, or restart.",
        ExplorerReadState.InvalidMessage => "The service could not process the search request or returned an invalid reply.",
        _ => "The app could not complete this search. Refresh roots to try again.",
    };
}
