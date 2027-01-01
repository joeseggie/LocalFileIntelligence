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
                var query = new BrowsePageCandidateQuery(folder.Root.Id, folder.Key, request.Offset, limit + 1,
                    request.Type, extensions?.ToArray(), folder.Root.VisibleGenerationFloor);
                await foreach (BrowseEntry entry in candidates.PageChildrenAsync(snapshot, query, ct).ConfigureAwait(false))
                {
                    if (folder.VisibleCandidateCount == limit || !folder.TryAdd(ToComponent(entry), 1))
                    {
                        return true;
                    }
                }

                return false;
            },
            (folder, more, probes, ct) => VerifyPageAsync(folder, request.Offset, more, probes,
                sizeBudget(folder.Path, folder.Root.Registration.IndexRevision), ct), token);

    public Task<BrowseResult<BrowseTree>> TreeAsync(IReadOnlyList<IpcRootGrant> grants, BrowseTreeRequest request,
        Func<string, IBrowseSizeBudget> sizeBudget, CancellationToken token) =>
        BrowseAsync<BrowseTree>(grants, request.RootId, request.Path, expectedRevision: null,
            async (snapshot, folder, candidates, ct) =>
            {
                List<string> parents = [folder.Key];
                for (int depth = 1; parents.Count > 0 && depth <= MaximumComponents; depth++)
                {
                    List<string> next = [];
                    // Equal-depth parents have disjoint child ranges. Sort their prefixes using SQLite's UTF-8 order.
                    foreach (string parent in parents.OrderBy(static key => Encoding.UTF8.GetBytes(key + "\\"),
                        ByteOrder.Instance))
                    {
                        await foreach (BrowsePathComponent component in candidates.ChildrenAsync(snapshot, parent, ct,
                            includeTraversalOnly: true).ConfigureAwait(false))
                        {
                            if (component.TraversalOnly)
                            {
                                if (depth <= request.Depth && !folder.TryAdd(component, depth))
                                {
                                    folder.PruneUnusedTraversalComponents();
                                    return true;
                                }

                                next.Add(component.Key);
                                continue;
                            }

                            if (depth > request.Depth || folder.VisibleCandidateCount == request.Limit)
                            {
                                folder.PruneUnusedTraversalComponents();
                                return true;
                            }

                            if (!folder.TryAdd(component, depth))
                            {
                                folder.PruneUnusedTraversalComponents();
                                return true;
                            }

                            if (component.Type == IndexEntryType.Directory && CanProbe(component))
                            {
                                next.Add(component.Key);
                            }
                        }
                    }

                    parents = next;
                }

                folder.PruneUnusedTraversalComponents();
                return parents.Count > 0;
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
                var chain = await ReadChainAsync(snapshot, root, rules, entry.Path, entry, allowExcludedLeaf: false, scan)
                    .ConfigureAwait(false);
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
                : new BrowseResult<BrowseEntry>.Found(folder.Chain[^1].Entry!);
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
                IReadOnlyList<BrowsePathComponent> chain = [];
                if (key.Length != 0)
                {
                    BrowseEntry? entry = await snapshot.ReadPathAsync(rootId, key, read).ConfigureAwait(false);
                    string? path = entry?.Path ?? ExactRulePath(rules, key);
                    if (entry is { Type: not IndexEntryType.Directory } || path is null
                        || await ReadChainAsync(snapshot, root, rules, path, entry, allowExcludedLeaf: true, read)
                            .ConfigureAwait(false) is not { } resolved)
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
                    if (allowTreePrefix)
                    {
                        folder.PruneUnusedTraversalComponents();
                    }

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
        foreach (BrowseCandidate candidate in folder.Candidates)
        {
            BrowsePathComponent component = candidate.Component;
            BrowseEntry entry = component.Entry!;
            bool safe = false;
            if (CanProbe(component))
            {
                var probe = await probes.VerifyAsync([.. folder.Chain, component], token).ConfigureAwait(false);
                if (ProbeIssue(probe, folder.Chain.Count) is { } issue)
                {
                    return new BrowseResult<BrowsePage>.Failed(issue, folder.Root.Id);
                }

                safe = probe.MissingComponent is null;
            }

            if (safe)
            {
                if (!size.TryAdd(new(entry, candidate.Depth)))
                {
                    if (entries.Count == 0)
                    {
                        return new BrowseResult<BrowsePage>.Failed(BrowseIssue.TooLarge, folder.Root.Id);
                    }

                    more = true;
                    break;
                }

                entries.Add(entry);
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

        Freshness fresh = await RecheckAsync(folder, entries.Select(ToComponent).ToArray(),
            checkRevision: false, token).ConfigureAwait(false);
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
        var chains = new Dictionary<string, IReadOnlyList<BrowsePathComponent>>(StringComparer.Ordinal) { [folder.Key] = folder.Chain };
        foreach (BrowseCandidate candidate in folder.Candidates)
        {
            BrowsePathComponent component = candidate.Component;
            if ((!component.TraversalOnly && !CanProbe(component))
                || !chains.TryGetValue(component.ParentKey, out var parent))
            {
                truncated = true;
                continue;
            }

            BrowsePathComponent[] chain = [.. parent, component];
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

            if (component.TraversalOnly)
            {
                chains.Add(component.Key, chain);
                continue;
            }

            BrowseNode node = new(component.Entry!, candidate.Depth);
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
            if (component.Type == IndexEntryType.Directory)
            {
                chains.Add(component.Key, chain);
            }
        }

        Freshness fresh = await RecheckAsync(folder, folder.Candidates.Select(static candidate => candidate.Component).ToArray(),
            checkRevision: false, token).ConfigureAwait(false);
        if (fresh.Issue is { } failure)
        {
            return new BrowseResult<BrowseTree>.Failed(failure, folder.Root.Id);
        }

        List<BrowseNode> visible = [];
        foreach (BrowseNode node in nodes)
        {
            if (fresh.Visible.Contains(node.Entry.Id) && fresh.ValidKeys.Contains(node.Entry.ParentKey))
            {
                visible.Add(node);
            }
        }

        return new BrowseResult<BrowseTree>.Found(new(folder.Root.Id, folder.Path, visible, truncated || visible.Count != nodes.Count));
    }

    private Task<Freshness> RecheckAsync(Folder basis, IReadOnlyList<BrowsePathComponent> emitted, bool checkRevision,
        CancellationToken token) =>
        store.ReadAsync(async (snapshot, ct) =>
        {
            BrowseRoot? current = await snapshot.ReadRootAsync(basis.Root.Id, ct).ConfigureAwait(false);
            if (current is null || !Eligible(current))
            {
                return new Freshness(BrowseIssue.Unavailable, [], []);
            }

            var previous = basis.Root.Registration;
            var root = current.Registration;
            if (previous.Path != root.Path || previous.DirectoryIdentity != root.DirectoryIdentity
                || previous.VolumeIdentity != root.VolumeIdentity || previous.PolicyRevision != root.PolicyRevision
                || basis.Root.VisibleGenerationFloor != current.VisibleGenerationFloor)
            {
                return new Freshness(BrowseIssue.Busy, [], []);
            }

            var rules = await snapshot.ReadExclusionsAsync(root.Id, ct).ConfigureAwait(false);
            BrowsePathComponent[] original = [.. basis.Chain, .. emitted];
            var byId = original.Where(static component => !component.TraversalOnly && component.Entry is not null)
                .Select(static component => component.Entry!).ToDictionary(static entry => entry.Id);
            Dictionary<long, BrowseEntry> afterById = [];
            await foreach (BrowseEntry after in snapshot.ReadEntriesAsync(root.Id, byId.Keys.ToArray(), ct).ConfigureAwait(false))
            {
                afterById.Add(after.Id, after);
            }

            HashSet<long> visible = [];
            HashSet<string> validKeys = new(StringComparer.Ordinal) { string.Empty };
            bool revisionChanged = false;
            foreach (BrowsePathComponent component in original)
            {
                if (!validKeys.Contains(component.ParentKey))
                {
                    continue;
                }

                BrowseEntry? before = component.Entry;
                BrowseEntry? after;
                if (component.TraversalOnly)
                {
                    after = await snapshot.ReadPathAsync(root.Id, component.Key, ct).ConfigureAwait(false);
                    if (rules.MatchKey(component.Key) != ExclusionMatch.Exact
                        || (before is null ? after is not null
                            : after is null || after.Id != before.Id || after.Path != before.Path || after.Key != before.Key
                                || after.Type != IndexEntryType.Directory || after.Identity != before.Identity))
                    {
                        continue;
                    }
                }
                else if (before is null || !afterById.TryGetValue(before.Id, out after)
                    || !Visible(after, current, rules) || !CanProbe(after)
                    || before.Path != after.Path || before.Key != after.Key || before.Type != after.Type
                    || before.Identity is null || before.Identity != after.Identity)
                {
                    continue;
                }

                validKeys.Add(component.Key);
                if (!component.TraversalOnly && before is not null && after is not null)
                {
                    visible.Add(before.Id);
                    revisionChanged |= checkRevision && basis.Chain.Count > 0
                        && component.Key == basis.Chain[^1].Key && before.Revision != after.Revision;
                }
            }

            if (basis.Chain.Any(component => !validKeys.Contains(component.Key)))
            {
                return new Freshness(BrowseIssue.EntryNotFound, [], []);
            }

            return revisionChanged
                ? new Freshness(BrowseIssue.Busy, [], []) : new Freshness(null, visible, validKeys);
        }, token);

    internal static async Task<IReadOnlyList<BrowsePathComponent>?> ReadChainAsync(IDirectoryBrowseSnapshot snapshot,
        BrowseRoot root, RootExclusionRules rules, string path, BrowseEntry? leaf, bool allowExcludedLeaf,
        CancellationToken token)
    {
        if (path.Length == 0 || !IndexEntryPath.TryNormalizeKey(path, out _))
        {
            return null;
        }

        string[] names = path.Split('\\');
        if (names.Length > RootEnumerationLimits.MaximumDepth)
        {
            return null;
        }

        List<BrowsePathComponent> chain = [];
        int remaining = MaximumPathCharacters;
        string currentPath = string.Empty;
        string currentKey = string.Empty;
        string parentKey = string.Empty;
        for (int index = 0; index < names.Length; index++)
        {
            string name = names[index];
            currentPath = currentPath.Length == 0 ? name : string.Concat(currentPath, '\\', name);
            currentKey = currentKey.Length == 0 ? name.ToUpperInvariant()
                : string.Concat(currentKey, '\\', name.ToUpperInvariant());
            BrowseEntry? entry = index == names.Length - 1 && leaf is not null
                ? leaf : await snapshot.ReadPathAsync(root.Id, currentKey, token).ConfigureAwait(false);
            ExclusionMatch exclusion = rules.MatchKey(currentKey);
            bool traversalOnly = exclusion == ExclusionMatch.Exact;
            bool last = index == names.Length - 1;
            if (entry is null && !traversalOnly || last && traversalOnly && !allowExcludedLeaf)
            {
                return null;
            }

            if (entry is not null)
            {
                if (entry.Key != currentKey || entry.ParentKey != parentKey
                    || entry.Type != IndexEntryType.Directory && !last)
                {
                    return null;
                }

                bool visible = Visible(entry, root, rules);
                if (!visible && !traversalOnly || traversalOnly && entry.Type != IndexEntryType.Directory
                    || visible && !CanProbe(entry))
                {
                    return null;
                }

                traversalOnly = !visible;
                currentPath = entry.Path;
                name = entry.Name;
                parentKey = entry.Key;
                chain.Add(new(entry.RootId, entry.Path, entry.Key, entry.ParentKey, entry.Name, entry.Type,
                    traversalOnly && (entry.Generation < root.VisibleGenerationFloor || entry.Deleted
                        || entry.IndexingStatus == FileEntryIndexingStatus.Inaccessible) ? null : entry.Identity,
                    entry, traversalOnly));
            }
            else
            {
                chain.Add(new(root.Id, currentPath, currentKey, parentKey, name, IndexEntryType.Directory, null, null, true));
                parentKey = currentKey;
            }

            BrowsePathComponent component = chain[^1];
            if (component.Path.Length > remaining)
            {
                throw new PathLimitException();
            }

            remaining -= component.Path.Length;
            if (component.ParentKey.Length > remaining)
            {
                throw new PathLimitException();
            }

            remaining -= component.ParentKey.Length;
        }

        if (chain.Count == 0 || chain[^1].TraversalOnly && !allowExcludedLeaf)
        {
            return null;
        }

        return chain;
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

    private bool Eligible(BrowseRoot root) => Eligible(root, overlapsStorage);

    internal static bool Eligible(BrowseRoot root, Func<IndexRoot, bool> overlapsStorage) =>
        root.Registration is
        {
            Enabled: true, CacheState: RootCacheState.Current,
            Status: IndexRootStatus.Pending or IndexRootStatus.Scanning or IndexRootStatus.Ready or IndexRootStatus.Paused
        }
        && !overlapsStorage(root.Registration);

    internal static bool SameRoot(BrowseRoot before, BrowseRoot after) =>
        before.Registration.Path == after.Registration.Path
        && before.Registration.VolumeIdentity == after.Registration.VolumeIdentity
        && before.Registration.DirectoryIdentity == after.Registration.DirectoryIdentity
        && before.Registration.PolicyRevision == after.Registration.PolicyRevision
        && before.Registration.CacheState == after.Registration.CacheState
        && before.VisibleGenerationFloor == after.VisibleGenerationFloor;

    internal static bool SameChain(IReadOnlyList<BrowsePathComponent> before, IReadOnlyList<BrowsePathComponent> after) =>
        before.Count == after.Count && before.Zip(after, SameComponent).All(static same => same);

    private static bool SameComponent(BrowsePathComponent a, BrowsePathComponent b) =>
        a.RootId == b.RootId && a.Path == b.Path && a.Key == b.Key && a.ParentKey == b.ParentKey
        && a.Name == b.Name && a.Type == b.Type && a.Identity == b.Identity && a.TraversalOnly == b.TraversalOnly
        && a.Entry?.Id == b.Entry?.Id && (a.Type == IndexEntryType.Directory || (a.Entry?.Size == b.Entry?.Size
            && a.Entry?.Created == b.Entry?.Created && a.Entry?.Modified == b.Entry?.Modified
            && a.Entry?.NtfsChangeTimeTicks == b.Entry?.NtfsChangeTimeTicks));

    private static bool Visible(BrowseEntry entry, BrowseRoot root, RootExclusionRules rules) =>
        entry.Generation >= root.VisibleGenerationFloor && !entry.Deleted
        && entry.IndexingStatus != FileEntryIndexingStatus.Excluded && rules.MatchKey(entry.Key) == ExclusionMatch.None;

    private static bool CanProbe(BrowseEntry entry) => entry.Identity is not null
        && entry.IndexingStatus != FileEntryIndexingStatus.Inaccessible;

    private static bool CanProbe(BrowsePathComponent component) => component.TraversalOnly
        ? component.Type == IndexEntryType.Directory
        : component.Identity is not null && component.Entry?.IndexingStatus != FileEntryIndexingStatus.Inaccessible;

    private static string? ExactRulePath(RootExclusionRules rules, string key) =>
        rules.Rules.FirstOrDefault(rule => !rule.Recursive && rule.PathKey == key)?.RelativePath;

    private static BrowsePathComponent ToComponent(BrowseEntry entry) =>
        new(entry.RootId, entry.Path, entry.Key, entry.ParentKey, entry.Name, entry.Type, entry.Identity, entry,
            TraversalOnly: false);

    private static bool InBranch(string path, string key) =>
        path == key || (path.Length > key.Length && path[key.Length] == '\\' && path.StartsWith(key, StringComparison.Ordinal));

    private static BrowseIssue? ProbeIssue(ProbeOutcome probe, int baseComponents) =>
        probe.Issue ?? (probe.MissingComponent is { } missing && missing < baseComponents ? BrowseIssue.EntryNotFound : null);

    private sealed record Folder(BrowseRoot Root, IReadOnlyList<BrowsePathComponent> Chain)
    {
        private int _remainingPathCharacters = MaximumPathCharacters - Chain.Sum(static component => component.Path.Length);

        public string Key => Chain.Count == 0 ? string.Empty : Chain[^1].Key;
        public string Path => Chain.Count == 0 ? string.Empty : Chain[^1].Path;
        public List<BrowseCandidate> Candidates { get; } = [];
        public int VisibleCandidateCount => Candidates.Count(static candidate => !candidate.Component.TraversalOnly);

        public bool TryAdd(BrowsePathComponent component, int depth)
        {
            if (component.Path.Length > _remainingPathCharacters)
            {
                return false;
            }

            _remainingPathCharacters -= component.Path.Length;
            Candidates.Add(new(component, depth));
            return true;
        }

        public void PruneUnusedTraversalComponents()
        {
            int removed;
            do
            {
                HashSet<string> parentKeys = Candidates.Select(static candidate => candidate.Component.ParentKey)
                    .ToHashSet(StringComparer.Ordinal);
                removed = Candidates.RemoveAll(candidate => candidate.Component.TraversalOnly
                    && !parentKeys.Contains(candidate.Component.Key));
            }
            while (removed > 0);
        }
    }

    private sealed record BrowseCandidate(BrowsePathComponent Component, int Depth);
    private sealed record ScanResult(Folder Folder, bool More, BrowseIssue? LimitIssue = null);
    private sealed record Freshness(BrowseIssue? Issue, HashSet<long> Visible, HashSet<string> ValidKeys);

    internal sealed class PathLimitException : Exception;

    private sealed class CandidateLimitException(bool sawBelowFloor) : Exception("The browse candidate limit was reached.")
    {
        public bool SawBelowFloor { get; } = sawBelowFloor;
    }

    private sealed class CandidateScan(BrowseRoot root, RootExclusionRules rules)
    {
        private int _remaining = 16_384;
        private bool _sawBelowFloor;

        public async IAsyncEnumerable<BrowseEntry> PageChildrenAsync(IDirectoryBrowseSnapshot snapshot,
            BrowsePageCandidateQuery query, [EnumeratorCancellation] CancellationToken token)
        {
            int take = Math.Min(_remaining, Math.Max(128, query.Offset + query.Limit));
            BrowsePageCandidateSummary summary;
            while (true)
            {
                summary = await snapshot.ReadPageCandidateSummaryAsync(query, take, token).ConfigureAwait(false);
                if (summary.MatchingCount >= query.Offset + query.Limit || summary.RawCount < take || take == _remaining)
                {
                    break;
                }

                take = Math.Min(_remaining, take * 2);
            }

            if (take == _remaining && summary.RawCount == take && summary.MatchingCount < query.Offset + query.Limit)
            {
                throw new CandidateLimitException(summary.SawBelowFloor);
            }

            _remaining -= summary.RawCount;
            await foreach (BrowseEntry entry in snapshot.ReadPageCandidatesAsync(query, token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                yield return entry;
            }
        }

        public async IAsyncEnumerable<BrowsePathComponent> ChildrenAsync(IDirectoryBrowseSnapshot snapshot, string parent,
            [EnumeratorCancellation] CancellationToken token, bool includeTraversalOnly = false,
            Func<BrowseEntry, bool>? matches = null)
        {
            int count = 0;
            int take = _remaining;
            HashSet<string> exactRulesFound = [];
            await foreach (BrowseEntry entry in snapshot.ReadChildrenAsync(root.Id, parent, string.Empty, take, token)
                .ConfigureAwait(false))
            {
                count++;
                _remaining--;
                token.ThrowIfCancellationRequested();

                ExclusionMatch exclusion = rules.MatchKey(entry.Key);
                if (exclusion == ExclusionMatch.Exact)
                {
                    exactRulesFound.Add(entry.Key);
                }

                if (includeTraversalOnly && exclusion == ExclusionMatch.Exact && entry.Type == IndexEntryType.Directory
                    && !entry.Deleted)
                {
                    yield return TraversalComponent(entry);
                    continue;
                }

                if ((matches is not null && !matches(entry)) || entry.Deleted
                    || entry.IndexingStatus == FileEntryIndexingStatus.Excluded || exclusion != ExclusionMatch.None)
                {
                    continue;
                }

                if (entry.Generation < root.VisibleGenerationFloor)
                {
                    _sawBelowFloor = true;
                    continue;
                }

                yield return ToComponent(entry);
            }

            if (count == take)
            {
                throw new CandidateLimitException(_sawBelowFloor);
            }

            if (includeTraversalOnly)
            {
                foreach (RootExclusionRules.Rule rule in rules.Rules)
                {
                    if (rule.Recursive || exactRulesFound.Contains(rule.PathKey))
                    {
                        continue;
                    }

                    int separator = rule.PathKey.LastIndexOf('\\');
                    string ruleParent = separator < 0 ? string.Empty : rule.PathKey[..separator];
                    if (ruleParent != parent)
                    {
                        continue;
                    }

                    if (_remaining == 0)
                    {
                        throw new CandidateLimitException(_sawBelowFloor);
                    }

                    _remaining--;
                    BrowseEntry? indexed = await snapshot.ReadPathAsync(root.Id, rule.PathKey, token).ConfigureAwait(false);
                    if (indexed is not null)
                    {
                        if (indexed.Type == IndexEntryType.Directory)
                        {
                            yield return TraversalComponent(indexed);
                        }

                        continue;
                    }

                    string name = rule.RelativePath[(rule.RelativePath.LastIndexOf('\\') + 1)..];
                    string parentKey = separator < 0 ? string.Empty : rule.PathKey[..separator];
                    yield return new(root.Id, rule.RelativePath, rule.PathKey, parentKey, name, IndexEntryType.Directory,
                        null, null, TraversalOnly: true);
                }
            }
        }

        private BrowsePathComponent TraversalComponent(BrowseEntry entry) =>
            new(entry.RootId, entry.Path, entry.Key, entry.ParentKey, entry.Name, entry.Type,
                entry.Generation >= root.VisibleGenerationFloor && !entry.Deleted
                    && entry.IndexingStatus != FileEntryIndexingStatus.Inaccessible ? entry.Identity : null,
                entry, TraversalOnly: true);
    }

    private readonly record struct ProbeOutcome(BrowseIssue? Issue, int? MissingComponent = null);

    private sealed class ProbeBudget(IBrowsePathVerifier verifier, IndexRoot root, CancellationToken cutoff = default)
    {
        private readonly int _rootComponents = root.Path.Count(static c => c == '\\') + 1;
        private int _remaining = MaximumComponents;
        private int _remainingProbes = 1_001;

        public async Task<ProbeOutcome> VerifyAsync(IReadOnlyList<BrowsePathComponent> chain, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (cutoff.IsCancellationRequested)
            {
                return new(BrowseIssue.Busy);
            }

            int cost = _rootComponents + chain.Count;
            if (cost > _remaining || _remainingProbes == 0)
            {
                return new(BrowseIssue.TooLarge);
            }

            _remaining -= cost;
            _remainingProbes--;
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
