using System.Runtime.CompilerServices;
using System.Text;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Application.Explorer;

public sealed class DirectoryBrowseQueries(
    IDirectoryBrowseStore store, IBrowsePathVerifier verifier, Func<IndexRoot, bool> overlapsStorage,
    TimeProvider clock, TimeSpan readBudget) : IDirectoryBrowseQueries
{
    private const int MaximumOffset = 10_000;
    private const int MaximumComponents = 16_384;
    private const int MaximumPathCharacters = 256 * 1024;

    public Task<BrowseResult<BrowseRootList>> ListRootsAsync(IReadOnlyList<IpcRootGrant> grants, CancellationToken token) =>
        WithinBudgetAsync<BrowseRootList>(ct => store.ReadAsync<BrowseResult<BrowseRootList>>(async (snapshot, read) =>
        {
            List<BrowseRootLabel> labels = [];
            foreach (IpcRootGrant grant in grants.OrderBy(static grant => grant.RootId))
            {
                if (grant.RootEnabled && await snapshot.ReadRootAsync(grant.RootId, read).ConfigureAwait(false)
                    is { Registration: { Enabled: true } root })
                {
                    labels.Add(new(root.Id, root.DisplayName, root.Status, grant.AllowsContent));
                }
            }

            return new BrowseResult<BrowseRootList>.Found(new(labels));
        }, ct), token);

    public Task<BrowseResult<BrowsePage>> ListAsync(IReadOnlyList<IpcRootGrant> grants, BrowsePageRequest request,
        Func<string, long, IBrowseSizeBudget> sizeBudget, CancellationToken token) =>
        BrowseAsync<BrowsePage>(grants, request.RootId, request.Path, request.ExpectedRevision,
            async (snapshot, folder, candidates, ct) =>
            {
                HashSet<string>? extensions = request.Extensions?.Select(static extension => extension.ToLowerInvariant())
                    .ToHashSet(StringComparer.Ordinal);
                int limit = request.Offset < MaximumOffset ? Math.Min(request.Limit, MaximumOffset - request.Offset) : request.Limit;
                int skip = request.Offset;
                await foreach (BrowseEntry entry in candidates.ChildrenAsync(snapshot, folder.Key, ct, Matches).ConfigureAwait(false))
                {
                    if (skip > 0)
                    {
                        skip--;
                    }
                    else if (folder.Candidates.Count == limit || !folder.TryAdd(entry, 1))
                    {
                        return true;
                    }
                }

                return false;

                bool Matches(BrowseEntry entry) => (request.Type is null || request.Type == entry.Type)
                    && (extensions is null || entry.Type == IndexEntryType.File && extensions.Contains(entry.Extension));
            },
            (folder, more, probes, ct) => VerifyPageAsync(folder, request.Offset, more, probes,
                sizeBudget(folder.Path, folder.Root.Registration.IndexRevision), ct), token);

    public Task<BrowseResult<BrowseTree>> TreeAsync(IReadOnlyList<IpcRootGrant> grants, BrowseTreeRequest request,
        Func<string, IBrowseSizeBudget> sizeBudget, CancellationToken token) =>
        BrowseAsync<BrowseTree>(grants, request.RootId, request.Path, expectedRevision: null,
            async (snapshot, folder, candidates, ct) =>
            {
                List<string> parents = [folder.Key];
                for (int depth = 1; parents.Count > 0 && depth <= request.Depth + 1; depth++)
                {
                    List<string> next = [];
                    // Equal-depth parents have disjoint child ranges. Sort their prefixes using SQLite's UTF-8 order.
                    foreach (string parent in parents.OrderBy(static key => Encoding.UTF8.GetBytes(key + "\\"),
                        ByteOrder.Instance))
                    {
                        await foreach (BrowseEntry entry in candidates.ChildrenAsync(snapshot, parent, ct).ConfigureAwait(false))
                        {
                            if (depth > request.Depth || folder.Candidates.Count == request.Limit || !folder.TryAdd(entry, depth))
                            {
                                return true;
                            }

                            if (entry.Type == IndexEntryType.Directory && CanProbe(entry))
                            {
                                next.Add(entry.Key);
                            }
                        }
                    }

                    parents = next;
                }

                return false;
            },
            (folder, truncated, probes, ct) => VerifyTreeAsync(folder, truncated, probes, sizeBudget(folder.Path), ct),
            token, allowTreePrefix: true);

    public Task<BrowseResult<BrowseEntry>> MetadataAsync(IReadOnlyList<IpcRootGrant> grants, long id, CancellationToken token)
    {
        long? admittedRoot = null;
        return WithinBudgetAsync<BrowseEntry>(ReadAsync, token, () => admittedRoot);

        async Task<BrowseResult<BrowseEntry>> ReadAsync(CancellationToken ct)
        {
            long[] allowed = grants.Where(static grant => grant.RootEnabled).Select(static grant => grant.RootId).ToArray();
            if (allowed.Length == 0)
            {
                return new BrowseResult<BrowseEntry>.Failed(BrowseIssue.EntryNotFound);
            }

            BrowseResult<Folder> read = await store.ReadAsync<BrowseResult<Folder>>(async (snapshot, scan) =>
            {
                if (await snapshot.FindEntryAsync(id, allowed, scan).ConfigureAwait(false) is not { } entry)
                {
                    return new BrowseResult<Folder>.Failed(BrowseIssue.EntryNotFound);
                }

                admittedRoot = entry.RootId;
                BrowseRoot? root = await snapshot.ReadRootAsync(entry.RootId, scan).ConfigureAwait(false);
                if (root is null || !Eligible(root))
                {
                    return new BrowseResult<Folder>.Failed(BrowseIssue.EntryNotFound, entry.RootId);
                }

                var rules = await snapshot.ReadExclusionsAsync(root.Id, scan).ConfigureAwait(false);
                var chain = await ReadChainAsync(snapshot, root, rules, entry, scan).ConfigureAwait(false);
                return chain is null
                    ? new BrowseResult<Folder>.Failed(BrowseIssue.EntryNotFound, root.Id)
                    : new BrowseResult<Folder>.Found(new(root, chain));
            }, ct).ConfigureAwait(false);
            if (read is BrowseResult<Folder>.Failed failure)
            {
                return new BrowseResult<BrowseEntry>.Failed(failure.Issue, failure.RootId);
            }

            Folder folder = ((BrowseResult<Folder>.Found)read).Value;
            long rootId = folder.Root.Id;
            var probe = await new ProbeBudget(verifier, folder.Root.Registration).VerifyAsync(folder.Chain, ct).ConfigureAwait(false);
            if (ProbeIssue(probe, folder.Chain.Count) is { } probeIssue)
            {
                return new BrowseResult<BrowseEntry>.Failed(
                    probeIssue == BrowseIssue.Unavailable ? BrowseIssue.EntryNotFound : probeIssue, rootId);
            }

            Freshness fresh = await RecheckAsync(folder, [], checkRevision: true, ct).ConfigureAwait(false);
            return fresh.Issue is { } issue
                ? new BrowseResult<BrowseEntry>.Failed(issue == BrowseIssue.Unavailable ? BrowseIssue.EntryNotFound : issue, rootId)
                : new BrowseResult<BrowseEntry>.Found(folder.Chain[^1]);
        }
    }

    private Task<BrowseResult<T>> BrowseAsync<T>(IReadOnlyList<IpcRootGrant> grants, long rootId, string path,
        long? expectedRevision,
        Func<IDirectoryBrowseSnapshot, Folder, CandidateScan, CancellationToken, Task<bool>> scan,
        Func<Folder, bool, ProbeBudget, CancellationToken, Task<BrowseResult<T>>> complete,
        CancellationToken token, bool allowTreePrefix = false) where T : class
    {
        token.ThrowIfCancellationRequested();
        var grant = grants.FirstOrDefault(grant => grant.RootId == rootId);
        if (grant.RootId == 0)
        {
            return Task.FromResult<BrowseResult<T>>(new BrowseResult<T>.Failed(BrowseIssue.RootNotFound));
        }

        if (!grant.RootEnabled)
        {
            return Task.FromResult<BrowseResult<T>>(new BrowseResult<T>.Failed(BrowseIssue.RootDisabled, rootId));
        }

        string? key = string.Empty;
        if (path.Length != 0 && !IndexEntryPath.TryNormalizeKey(path, out key))
        {
            return Task.FromResult<BrowseResult<T>>(new BrowseResult<T>.Failed(BrowseIssue.InvalidPath));
        }

        return WithinBudgetAsync<T>(async ct =>
        {
            using CancellationTokenSource? cutoff = allowTreePrefix ? new(readBudget - readBudget / 5, clock) : null;
            BrowseResult<ScanResult> loaded = await store.ReadAsync<BrowseResult<ScanResult>>(async (snapshot, read) =>
            {
                BrowseRoot? root = await snapshot.ReadRootAsync(rootId, read).ConfigureAwait(false);
                if (root is null || !Eligible(root))
                {
                    return new BrowseResult<ScanResult>.Failed(BrowseIssue.Unavailable, rootId);
                }

                var rules = await snapshot.ReadExclusionsAsync(rootId, read).ConfigureAwait(false);
                IReadOnlyList<BrowseEntry> chain = [];
                if (key.Length != 0)
                {
                    BrowseEntry? entry = await snapshot.ReadPathAsync(rootId, key, read).ConfigureAwait(false);
                    if (entry is not { Type: IndexEntryType.Directory }
                        || await ReadChainAsync(snapshot, root, rules, entry, read).ConfigureAwait(false) is not { } resolved)
                    {
                        return new BrowseResult<ScanResult>.Failed(BrowseIssue.EntryNotFound, rootId);
                    }

                    chain = resolved;
                }

                if (expectedRevision is { } revision && revision != root.Registration.IndexRevision)
                {
                    return new BrowseResult<ScanResult>.Failed(BrowseIssue.Busy, rootId);
                }

                Folder folder = new(root, chain);
                try
                {
                    bool more = await scan(snapshot, folder, new(root, rules), read).ConfigureAwait(false);
                    return new BrowseResult<ScanResult>.Found(new(folder, more));
                }
                catch (CandidateLimitException error)
                {
                    return new BrowseResult<ScanResult>.Found(new(folder, More: true,
                        allowTreePrefix && folder.Candidates.Count > 0 ? null
                        : error.SawBelowFloor ? BrowseIssue.Busy : BrowseIssue.TooLarge));
                }
            }, ct).ConfigureAwait(false);

            if (loaded is BrowseResult<ScanResult>.Failed failure)
            {
                return new BrowseResult<T>.Failed(failure.Issue, failure.RootId);
            }

            var found = ((BrowseResult<ScanResult>.Found)loaded).Value;
            ProbeBudget probes = new(verifier, found.Folder.Root.Registration, cutoff?.Token ?? CancellationToken.None);
            var baseProbe = await probes.VerifyAsync(found.Folder.Chain, ct).ConfigureAwait(false);
            if (ProbeIssue(baseProbe, found.Folder.Chain.Count) is { } issue)
            {
                return new BrowseResult<T>.Failed(issue, rootId);
            }

            if (found.LimitIssue is { } limitIssue)
            {
                Freshness fresh = await RecheckAsync(found.Folder, [], checkRevision: false, ct).ConfigureAwait(false);
                return new BrowseResult<T>.Failed(fresh.Issue ?? limitIssue, rootId);
            }

            return await complete(found.Folder, found.More, probes, ct).ConfigureAwait(false);
        }, token, () => rootId);
    }

    private async Task<BrowseResult<BrowsePage>> VerifyPageAsync(Folder folder, int offset, bool more,
        ProbeBudget probes, IBrowseSizeBudget size, CancellationToken token)
    {
        if (!size.FitsEmpty)
        {
            return new BrowseResult<BrowsePage>.Failed(BrowseIssue.TooLarge, folder.Root.Id);
        }

        List<BrowseEntry> entries = [];
        bool partial = false;
        int consumed = 0;
        foreach (BrowseNode node in folder.Candidates)
        {
            bool safe = false;
            if (CanProbe(node.Entry))
            {
                var probe = await probes.VerifyAsync([.. folder.Chain, node.Entry], token).ConfigureAwait(false);
                if (ProbeIssue(probe, folder.Chain.Count) is { } issue)
                {
                    return new BrowseResult<BrowsePage>.Failed(issue, folder.Root.Id);
                }

                safe = probe.MissingComponent is null;
            }

            if (safe)
            {
                if (!size.TryAdd(node))
                {
                    if (entries.Count == 0)
                    {
                        return new BrowseResult<BrowsePage>.Failed(BrowseIssue.TooLarge, folder.Root.Id);
                    }

                    more = true;
                    break;
                }

                entries.Add(node.Entry);
            }
            else
            {
                partial = true;
            }

            consumed++;
        }

        if (more && (offset >= MaximumOffset || consumed == 0))
        {
            return new BrowseResult<BrowsePage>.Failed(BrowseIssue.TooLarge, folder.Root.Id);
        }

        Freshness fresh = await RecheckAsync(folder, entries, checkRevision: false, token).ConfigureAwait(false);
        if (fresh.Issue is { } failure)
        {
            return new BrowseResult<BrowsePage>.Failed(failure, folder.Root.Id);
        }

        partial |= entries.RemoveAll(entry => !fresh.Visible.Contains(entry.Id)) > 0;
        return new BrowseResult<BrowsePage>.Found(new(folder.Root.Id, folder.Path, entries, more ? offset + consumed : null,
            folder.Root.Registration.IndexRevision, partial));
    }

    private async Task<BrowseResult<BrowseTree>> VerifyTreeAsync(Folder folder, bool truncated, ProbeBudget probes,
        IBrowseSizeBudget size, CancellationToken token)
    {
        if (!size.FitsEmpty)
        {
            return new BrowseResult<BrowseTree>.Failed(BrowseIssue.TooLarge, folder.Root.Id);
        }

        List<BrowseNode> nodes = [];
        var chains = new Dictionary<string, IReadOnlyList<BrowseEntry>>(StringComparer.Ordinal) { [folder.Key] = folder.Chain };
        foreach (BrowseNode node in folder.Candidates)
        {
            if (!CanProbe(node.Entry) || !chains.TryGetValue(node.Entry.ParentKey, out var parent))
            {
                truncated = true;
                continue;
            }

            BrowseEntry[] chain = [.. parent, node.Entry];
            var probe = await probes.VerifyAsync(chain, token).ConfigureAwait(false);
            if (ProbeIssue(probe, folder.Chain.Count) is { } issue)
            {
                if (issue is not (BrowseIssue.Busy or BrowseIssue.TooLarge) || nodes.Count == 0)
                {
                    return new BrowseResult<BrowseTree>.Failed(issue, folder.Root.Id);
                }

                truncated = true;
                break;
            }

            if (probe.MissingComponent is { } missing)
            {
                // A failed ancestor must also be removed if it was verified earlier in this walk.
                string key = chain[missing].Key;
                nodes.RemoveAll(candidate => InBranch(candidate.Entry.Key, key));
                foreach (string branch in chains.Keys.Where(candidate => InBranch(candidate, key)).ToArray())
                {
                    chains.Remove(branch);
                }

                truncated = true;
                continue;
            }

            if (!size.TryAdd(node))
            {
                if (nodes.Count == 0)
                {
                    return new BrowseResult<BrowseTree>.Failed(BrowseIssue.TooLarge, folder.Root.Id);
                }

                truncated = true;
                break;
            }

            nodes.Add(node);
            if (node.Entry.Type == IndexEntryType.Directory)
            {
                chains.Add(node.Entry.Key, chain);
            }
        }

        Freshness fresh = await RecheckAsync(folder, nodes.Select(static node => node.Entry).ToArray(),
            checkRevision: false, token).ConfigureAwait(false);
        if (fresh.Issue is { } failure)
        {
            return new BrowseResult<BrowseTree>.Failed(failure, folder.Root.Id);
        }

        HashSet<string> directories = new(StringComparer.Ordinal) { folder.Key };
        List<BrowseNode> visible = [];
        foreach (BrowseNode node in nodes)
        {
            if (fresh.Visible.Contains(node.Entry.Id) && directories.Contains(node.Entry.ParentKey))
            {
                visible.Add(node);
                if (node.Entry.Type == IndexEntryType.Directory)
                {
                    directories.Add(node.Entry.Key);
                }
            }
        }

        return new BrowseResult<BrowseTree>.Found(new(folder.Root.Id, folder.Path, visible, truncated || visible.Count != nodes.Count));
    }

    private Task<Freshness> RecheckAsync(Folder basis, IReadOnlyList<BrowseEntry> emitted, bool checkRevision, CancellationToken token) =>
        store.ReadAsync(async (snapshot, ct) =>
        {
            BrowseRoot? current = await snapshot.ReadRootAsync(basis.Root.Id, ct).ConfigureAwait(false);
            if (current is null || !Eligible(current))
            {
                return new Freshness(BrowseIssue.Unavailable, []);
            }

            var previous = basis.Root.Registration;
            var root = current.Registration;
            if (previous.Path != root.Path || previous.DirectoryIdentity != root.DirectoryIdentity
                || previous.VolumeIdentity != root.VolumeIdentity || previous.PolicyRevision != root.PolicyRevision
                || basis.Root.VisibleGenerationFloor != current.VisibleGenerationFloor)
            {
                return new Freshness(BrowseIssue.Busy, []);
            }

            BrowseEntry[] original = [.. basis.Chain, .. emitted];
            var rules = await snapshot.ReadExclusionsAsync(root.Id, ct).ConfigureAwait(false);
            var byId = original.ToDictionary(static entry => entry.Id);
            HashSet<long> visible = [];
            bool revisionChanged = false;
            await foreach (BrowseEntry after in snapshot.ReadEntriesAsync(root.Id, byId.Keys.ToArray(), ct).ConfigureAwait(false))
            {
                if (byId.TryGetValue(after.Id, out var before) && Visible(after, current, rules) && CanProbe(after)
                    && before.Path == after.Path && before.Key == after.Key && before.Type == after.Type
                    && before.Identity is not null && before.Identity == after.Identity)
                {
                    visible.Add(before.Id);
                    revisionChanged |= checkRevision && before.Id == basis.Chain[^1].Id && before.Revision != after.Revision;
                }
            }

            if (basis.Chain.Any(entry => !visible.Contains(entry.Id)))
            {
                return new Freshness(BrowseIssue.EntryNotFound, []);
            }

            return revisionChanged
                ? new Freshness(BrowseIssue.Busy, []) : new Freshness(null, visible);
        }, token);

    private static async Task<IReadOnlyList<BrowseEntry>?> ReadChainAsync(IDirectoryBrowseSnapshot snapshot, BrowseRoot root,
        RootExclusionRules rules, BrowseEntry leaf, CancellationToken token)
    {
        List<BrowseEntry> reverse = [];
        BrowseEntry? entry = leaf;
        int remaining = MaximumPathCharacters;
        while (entry is not null && reverse.Count < RootEnumerationLimits.MaximumDepth && Visible(entry, root, rules)
            && CanProbe(entry) && (reverse.Count == 0 || entry.Type == IndexEntryType.Directory))
        {
            if (entry.Path.Length > remaining)
            {
                throw new PathLimitException();
            }

            remaining -= entry.Path.Length;
            reverse.Add(entry);
            if (entry.ParentKey.Length == 0)
            {
                reverse.Reverse();
                return reverse;
            }

            if (entry.ParentKey.Length > remaining)
            {
                throw new PathLimitException();
            }

            entry = await snapshot.ReadPathAsync(root.Id, entry.ParentKey, token).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<BrowseResult<T>> WithinBudgetAsync<T>(Func<CancellationToken, Task<BrowseResult<T>>> read,
        CancellationToken request, Func<long?>? admittedRoot = null) where T : class
    {
        using CancellationTokenSource deadline = new(readBudget, clock);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, request);
        try
        {
            BrowseResult<T> result = await read(linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!request.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return new BrowseResult<T>.Failed(BrowseIssue.Busy, admittedRoot?.Invoke());
        }
        catch (BrowseStoreBusyException)
        {
            request.ThrowIfCancellationRequested();
            return new BrowseResult<T>.Failed(BrowseIssue.Busy, admittedRoot?.Invoke());
        }
        catch (PathLimitException)
        {
            request.ThrowIfCancellationRequested();
            return new BrowseResult<T>.Failed(BrowseIssue.TooLarge, admittedRoot?.Invoke());
        }
    }

    private bool Eligible(BrowseRoot root) =>
        root.Registration is
        {
            Enabled: true, CacheState: RootCacheState.Current,
            Status: IndexRootStatus.Pending or IndexRootStatus.Scanning or IndexRootStatus.Ready or IndexRootStatus.Paused
        }
        && !overlapsStorage(root.Registration);

    private static bool Visible(BrowseEntry entry, BrowseRoot root, RootExclusionRules rules) =>
        entry.Generation >= root.VisibleGenerationFloor && !entry.Deleted
        && entry.IndexingStatus != FileEntryIndexingStatus.Excluded && rules.MatchKey(entry.Key) == ExclusionMatch.None;

    private static bool CanProbe(BrowseEntry entry) => entry.Identity is not null
        && entry.IndexingStatus != FileEntryIndexingStatus.Inaccessible;

    private static bool InBranch(string path, string key) =>
        path == key || (path.Length > key.Length && path[key.Length] == '\\' && path.StartsWith(key, StringComparison.Ordinal));

    private static BrowseIssue? ProbeIssue(ProbeOutcome probe, int baseComponents) =>
        probe.Issue ?? (probe.MissingComponent is { } missing && missing < baseComponents ? BrowseIssue.EntryNotFound : null);

    private sealed record Folder(BrowseRoot Root, IReadOnlyList<BrowseEntry> Chain)
    {
        private int _remainingPathCharacters = MaximumPathCharacters - Chain.Sum(static entry => entry.Path.Length);

        public string Key => Chain.Count == 0 ? string.Empty : Chain[^1].Key;
        public string Path => Chain.Count == 0 ? string.Empty : Chain[^1].Path;
        public List<BrowseNode> Candidates { get; } = [];

        public bool TryAdd(BrowseEntry entry, int depth)
        {
            if (entry.Path.Length > _remainingPathCharacters)
            {
                return false;
            }

            _remainingPathCharacters -= entry.Path.Length;
            Candidates.Add(new(entry, depth));
            return true;
        }
    }

    private sealed record ScanResult(Folder Folder, bool More, BrowseIssue? LimitIssue = null);
    private sealed record Freshness(BrowseIssue? Issue, HashSet<long> Visible);

    private sealed class PathLimitException : Exception;

    private sealed class CandidateLimitException(bool sawBelowFloor) : Exception("The browse candidate limit was reached.")
    {
        public bool SawBelowFloor { get; } = sawBelowFloor;
    }

    private sealed class CandidateScan(BrowseRoot root, RootExclusionRules rules)
    {
        private int _remaining = 16_384;
        private bool _sawBelowFloor;

        public async IAsyncEnumerable<BrowseEntry> ChildrenAsync(IDirectoryBrowseSnapshot snapshot, string parent,
            [EnumeratorCancellation] CancellationToken token, Func<BrowseEntry, bool>? matches = null)
        {
            int count = 0;
            int take = _remaining;
            await foreach (BrowseEntry entry in snapshot.ReadChildrenAsync(root.Id, parent, string.Empty, take, token)
                .ConfigureAwait(false))
            {
                count++;
                _remaining--;
                token.ThrowIfCancellationRequested();
                if ((matches is not null && !matches(entry)) || entry.Deleted
                    || entry.IndexingStatus == FileEntryIndexingStatus.Excluded || rules.MatchKey(entry.Key) != ExclusionMatch.None)
                {
                    continue;
                }

                if (entry.Generation < root.VisibleGenerationFloor)
                {
                    _sawBelowFloor = true;
                }
                else
                {
                    yield return entry;
                }
            }

            if (count == take)
            {
                throw new CandidateLimitException(_sawBelowFloor);
            }
        }
    }

    private readonly record struct ProbeOutcome(BrowseIssue? Issue, int? MissingComponent = null);

    private sealed class ProbeBudget(IBrowsePathVerifier verifier, IndexRoot root, CancellationToken cutoff = default)
    {
        private readonly int _rootComponents = root.Path.Count(static c => c == '\\') + 1;
        private int _remaining = MaximumComponents;

        public async Task<ProbeOutcome> VerifyAsync(IReadOnlyList<BrowseEntry> chain, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (cutoff.IsCancellationRequested)
            {
                return new(BrowseIssue.Busy);
            }

            int cost = _rootComponents + chain.Count;
            if (cost > _remaining)
            {
                return new(BrowseIssue.TooLarge);
            }

            _remaining -= cost;
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token, cutoff);
            try
            {
                BrowseProbeResult result = await verifier.VerifyAsync(root, chain, linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                return result.State switch
                {
                    BrowseProbeState.Verified when result.VerifiedComponents == chain.Count => new(Issue: null),
                    BrowseProbeState.EntryUnavailable when result.VerifiedComponents >= 0
                        && result.VerifiedComponents < chain.Count => new(Issue: null, MissingComponent: result.VerifiedComponents),
                    BrowseProbeState.RootUnavailable => new(BrowseIssue.Unavailable),
                    BrowseProbeState.Busy => new(BrowseIssue.Busy),
                    _ => throw new InvalidOperationException("The browse probe returned an invalid verification result."),
                };
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && cutoff.IsCancellationRequested)
            {
                return new(BrowseIssue.Busy);
            }
        }
    }

    private sealed class ByteOrder : IComparer<byte[]>
    {
        public static ByteOrder Instance { get; } = new();
        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y);
    }
}
