using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Application.Search;

public sealed class MetadataSearchQueries(IMetadataSearchStore store, IBrowsePathVerifier verifier,
    Func<IndexRoot, bool> overlapsStorage, TimeProvider clock, TimeSpan readBudget)
{
    private const int MaximumTerms = 32;
    private const int MaximumOffset = 10_000;
    private const int MaximumComponents = 16_384;
    private const int MaximumPathCharacters = 256 * 1024;
    private int _active;

    public async Task<MetadataSearchOutcome> SearchAsync(IpcCredential credential, IReadOnlyList<IpcRootGrant> admitted,
        MetadataSearchRequest request, Func<long, Func<BrowseEntry, bool>> startSizeBudget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
        {
            return new MetadataSearchOutcome.Failure(MetadataSearchIssue.Busy);
        }

        try
        {
            using CancellationTokenSource deadline = new(readBudget, clock);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, token);
            try
            {
                CancellationToken search = linked.Token;
                Preparation preparation = await store.ReadAsync((snapshot, ct) =>
                    PrepareAsync(snapshot, credential, admitted, request, ct), search).ConfigureAwait(false);
                search.ThrowIfCancellationRequested();
                if (preparation is Rejected rejected)
                {
                    return rejected.Failure;
                }

                var page = (PreparedPage)preparation;
                MetadataSearchOutcome result = page.Roots.Count == 0
                    ? new MetadataSearchOutcome.Page([], null, page.Revision, false, page.Scope)
                    : await VerifyAndFinishAsync(page, credential, request, startSizeBudget(page.Revision), search)
                        .ConfigureAwait(false);
                search.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                return new MetadataSearchOutcome.Failure(MetadataSearchIssue.Busy);
            }
            catch (BrowseStoreBusyException)
            {
                token.ThrowIfCancellationRequested();
                return new MetadataSearchOutcome.Failure(MetadataSearchIssue.Busy);
            }
        }
        finally
        {
            Volatile.Write(ref _active, 0);
        }
    }

    private async Task<Preparation> PrepareAsync(IMetadataSearchSnapshot snapshot, IpcCredential credential,
        IReadOnlyList<IpcRootGrant> admitted, MetadataSearchRequest request, CancellationToken token)
    {
        if (await snapshot.ReadGrantsAsync(credential, token).ConfigureAwait(false) is not { } current)
        {
            return Reject(MetadataSearchIssue.Busy);
        }

        var before = admitted.ToDictionary(static grant => grant.RootId);
        var after = current.ToDictionary(static grant => grant.RootId);
        long[] ids = request.RootIds?.ToArray() ?? admitted.Where(grant => grant.RootEnabled
            && after.TryGetValue(grant.RootId, out var now) && now.RootEnabled)
            .Select(static grant => grant.RootId).ToArray();
        if (request.RootIds is not null)
        {
            if (ids.Any(id => !before.ContainsKey(id) || !after.ContainsKey(id)))
            {
                return Reject(MetadataSearchIssue.RootNotFound);
            }

            foreach (long id in ids)
            {
                if (!before[id].RootEnabled || !after[id].RootEnabled)
                {
                    return Reject(MetadataSearchIssue.RootDisabled, new([id], Aggregate: false));
                }
            }
        }

        MetadataSearchScope scope = new(ids);
        Dictionary<long, RootBasis> roots = [];
        List<long> eligible = [];
        long revision = 0;
        int remainingComponents = MaximumComponents;
        foreach (long id in ids)
        {
            BrowseRoot root = await snapshot.Paths.ReadRootAsync(id, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("A granted metadata search root is missing.");
            bool usable = DirectoryBrowseQueries.Eligible(root, overlapsStorage);
            int rootCost = 1 + root.Registration.Path.Count(static c => c == '\\');
            if (usable)
            {
                eligible.Add(id);
                remainingComponents -= rootCost;
            }

            roots.Add(id, new(root, usable, rootCost));
            revision = checked(revision + root.Registration.IndexRevision);
        }

        bool partial = eligible.Count != ids.Length;
        if (partial && request.RootIds is not null)
        {
            return Reject(MetadataSearchIssue.Unavailable, FailureScope(scope, request));
        }

        if (request.ExpectedRevision is { } expected && expected != revision)
        {
            return Reject(MetadataSearchIssue.Busy);
        }

        if (ids.Length == 0)
        {
            return new PreparedPage(scope, roots, [], revision, Partial: false, More: false);
        }

        string[] terms = request.Query.Replace('\0', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(static term => term.Replace('/', '\\').ToUpperInvariant())
            .Distinct(StringComparer.Ordinal).ToArray();
        if (terms.Length > MaximumTerms || remainingComponents < 0)
        {
            return Reject(MetadataSearchIssue.TooLarge, scope);
        }

        if (terms.Length == 0 || eligible.Count == 0)
        {
            return new PreparedPage(scope, roots, [], revision, partial, More: false);
        }

        string[]? extensions = request.Extensions?.Select(static extension => extension.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal).ToArray();
        int take = request.Offset < MaximumOffset ? Math.Min(request.Limit, MaximumOffset - request.Offset) : request.Limit;
        var query = new MetadataCandidateQuery(eligible, terms, extensions, request.Offset, take + 1);
        Dictionary<long, RootExclusionRules> exclusions = [];
        List<IReadOnlyList<BrowsePathComponent>?> candidates = [];
        int remainingCharacters = MaximumPathCharacters;
        await foreach (BrowseEntry entry in snapshot.ReadCandidatesAsync(query, token).ConfigureAwait(false))
        {
            if (candidates.Count == take)
            {
                return new PreparedPage(scope, roots, candidates, revision, partial, More: true);
            }

            var root = roots[entry.RootId];
            IReadOnlyList<BrowsePathComponent>? chain;
            try
            {
                chain = await ReadChainAsync(snapshot.Paths, root.Root, entry, exclusions, token).ConfigureAwait(false);
            }
            catch (DirectoryBrowseQueries.PathLimitException)
            {
                return new PreparedPage(scope, roots, candidates, revision, partial, More: true);
            }

            if (chain is not null)
            {
                int components = root.ProbeCost + chain.Count;
                int characters = chain.Sum(static item => item.Path.Length + item.ParentKey.Length + item.Key.Length + item.Name.Length);
                if (components > remainingComponents || characters > remainingCharacters)
                {
                    return new PreparedPage(scope, roots, candidates, revision, partial, More: true);
                }

                remainingComponents -= components;
                remainingCharacters -= characters;
            }

            candidates.Add(chain);
        }

        return new PreparedPage(scope, roots, candidates, revision, partial, More: false);
    }

    private async Task<MetadataSearchOutcome> VerifyAndFinishAsync(PreparedPage basis, IpcCredential credential,
        MetadataSearchRequest request, Func<BrowseEntry, bool> tryFit, CancellationToken token)
    {
        foreach (RootBasis root in basis.Roots.Values)
        {
            if (!root.Eligible)
            {
                continue;
            }

            BrowseProbeState state = await ProbeAsync(root.Root, [], token).ConfigureAwait(false);
            if (state != BrowseProbeState.Verified)
            {
                return ProbeFailure(state);
            }
        }

        List<IReadOnlyList<BrowsePathComponent>?> candidates = [];
        foreach (var chain in basis.Candidates)
        {
            if (chain is null)
            {
                candidates.Add(null);
                continue;
            }

            BrowseProbeState state = await ProbeAsync(basis.Roots[chain[^1].RootId].Root, chain, token).ConfigureAwait(false);
            if (state is BrowseProbeState.RootUnavailable or BrowseProbeState.Busy)
            {
                return ProbeFailure(state);
            }

            candidates.Add(state == BrowseProbeState.Verified ? chain : null);
        }

        var page = await store.ReadAsync((snapshot, ct) => RecheckAsync(snapshot, basis, credential, candidates, tryFit, ct), token)
            .ConfigureAwait(false);
        if (page is null)
        {
            return new MetadataSearchOutcome.Failure(MetadataSearchIssue.Busy);
        }

        int next = request.Offset + page.Consumed;
        if (page.More && (page.Consumed == 0 || next > MaximumOffset))
        {
            return new MetadataSearchOutcome.Failure(MetadataSearchIssue.TooLarge, basis.Scope);
        }

        return new MetadataSearchOutcome.Page(page.Entries, page.More ? next : null, basis.Revision, page.Partial, basis.Scope);

        MetadataSearchOutcome.Failure ProbeFailure(BrowseProbeState state) => state == BrowseProbeState.Busy
            ? new(MetadataSearchIssue.Busy) : new(MetadataSearchIssue.Unavailable, FailureScope(basis.Scope, request));
    }

    private async Task<BrowseProbeState> ProbeAsync(BrowseRoot root, IReadOnlyList<BrowsePathComponent> chain,
        CancellationToken token)
    {
        BrowseProbeResult result = await verifier.VerifyAsync(root.Registration, chain, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return result.State switch
        {
            BrowseProbeState.Verified when result.VerifiedComponents == chain.Count => result.State,
            BrowseProbeState.EntryUnavailable when result.VerifiedComponents >= 0
                && result.VerifiedComponents < chain.Count => result.State,
            BrowseProbeState.RootUnavailable or BrowseProbeState.Busy => result.State,
            _ => throw new InvalidOperationException("The metadata probe did not verify the full path."),
        };
    }

    private async Task<FinalPage?> RecheckAsync(IMetadataSearchSnapshot snapshot, PreparedPage basis, IpcCredential credential,
        IReadOnlyList<IReadOnlyList<BrowsePathComponent>?> candidates, Func<BrowseEntry, bool> tryFit, CancellationToken token)
    {
        if (await snapshot.ReadGrantsAsync(credential, token).ConfigureAwait(false) is not { } grants)
        {
            return null;
        }

        Dictionary<long, BrowseRoot> roots = [];
        foreach (RootBasis prior in basis.Roots.Values)
        {
            if (!grants.Any(grant => grant.RootId == prior.Root.Id && grant.RootEnabled)
                || await snapshot.Paths.ReadRootAsync(prior.Root.Id, token).ConfigureAwait(false) is not { } now
                || DirectoryBrowseQueries.Eligible(now, overlapsStorage) != prior.Eligible
                || !DirectoryBrowseQueries.SameRoot(prior.Root, now))
            {
                return null;
            }

            roots.Add(now.Id, now);
        }

        Dictionary<long, RootExclusionRules> exclusions = [];
        List<BrowseEntry> entries = [];
        int consumed = 0;
        bool partial = basis.Partial;
        foreach (var chain in candidates)
        {
            token.ThrowIfCancellationRequested();
            BrowseEntry? fresh = chain is null ? null : await RecheckChainAsync(chain).ConfigureAwait(false);
            if (fresh is null)
            {
                partial = true;
            }
            else if (!tryFit(fresh))
            {
                return new FinalPage(entries, consumed, partial, More: true);
            }
            else
            {
                entries.Add(fresh);
            }

            consumed++;
        }

        return new FinalPage(entries, consumed, partial, basis.More);

        async Task<BrowseEntry?> RecheckChainAsync(IReadOnlyList<BrowsePathComponent> chain)
        {
            BrowseEntry before = chain[^1].Entry ?? throw new InvalidDataException("A verified metadata path has no leaf.");
            BrowseEntry? after = await snapshot.Paths.ReadPathAsync(before.RootId, before.Key, token).ConfigureAwait(false);
            if (after is null || before with { Generation = after.Generation } != after)
            {
                return null;
            }

            try
            {
                var current = await ReadChainAsync(snapshot.Paths, roots[after.RootId], after, exclusions, token).ConfigureAwait(false);
                return current is not null && DirectoryBrowseQueries.SameChain(chain, current) ? before : null;
            }
            catch (DirectoryBrowseQueries.PathLimitException)
            {
                return null;
            }
        }
    }

    private static async Task<IReadOnlyList<BrowsePathComponent>?> ReadChainAsync(IDirectoryBrowseSnapshot snapshot,
        BrowseRoot root, BrowseEntry entry, Dictionary<long, RootExclusionRules> exclusions, CancellationToken token)
    {
        if (!exclusions.TryGetValue(root.Id, out var rules))
        {
            rules = await snapshot.ReadExclusionsAsync(root.Id, token).ConfigureAwait(false);
            exclusions.Add(root.Id, rules);
        }

        return await DirectoryBrowseQueries.ReadChainAsync(snapshot, root, rules, entry.Path, entry, allowExcludedLeaf: false, token)
            .ConfigureAwait(false);
    }

    private static Rejected Reject(MetadataSearchIssue issue, MetadataSearchScope? scope = null) => new(new(issue, scope));

    private static MetadataSearchScope FailureScope(MetadataSearchScope scope, MetadataSearchRequest request) =>
        request.RootIds?.Count == 1 ? scope with { Aggregate = false } : scope;

    private abstract record Preparation;
    private sealed record Rejected(MetadataSearchOutcome.Failure Failure) : Preparation;
    private sealed record RootBasis(BrowseRoot Root, bool Eligible, int ProbeCost);
    private sealed record PreparedPage(MetadataSearchScope Scope, IReadOnlyDictionary<long, RootBasis> Roots,
        IReadOnlyList<IReadOnlyList<BrowsePathComponent>?> Candidates, long Revision, bool Partial, bool More) : Preparation;
    private sealed record FinalPage(IReadOnlyList<BrowseEntry> Entries, int Consumed, bool Partial, bool More);
}
