using System.Security.Cryptography;
using System.Text;
using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Application.Search;

public sealed class ContentSearchQueries(IContentSearchStore store, IBrowsePathVerifier verifier,
    Func<IndexRoot, bool> overlapsStorage, TimeProvider clock, TimeSpan readBudget)
{
    private const int MaximumExpressionBytes = 4_224;
    private const int MaximumOffset = 10_000;
    private const int MaximumComponents = 65_536;
    private const int MaximumPathCharacters = 256 * 1024;
    private const int MaximumTextWorkBytes = 24 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly TimeSpan _readBudget = ValidateReadBudget(readBudget);
    private readonly SemaphoreSlim _searches = new(2, 2);

    public async Task<ContentSearchOutcome> SearchAsync(IpcCredential credential, IReadOnlyList<IpcRootGrant> admitted,
        ContentSearchRequest request, Func<long, Func<ContentSearchMatch, bool>> startSizeBudget, CancellationToken token)
    {
        if (!_searches.Wait(0, token))
        {
            return new ContentSearchOutcome.Failure(ContentSearchIssue.Busy);
        }

        try
        {
            using CancellationTokenSource deadline = new(_readBudget, clock);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, token);
            try
            {
                CancellationToken search = linked.Token;
                Preparation prepared = await store.ReadAsync((snapshot, ct) => PrepareAsync(snapshot, credential, admitted,
                    request, ct), search).ConfigureAwait(false);
                search.ThrowIfCancellationRequested();
                if (prepared is Rejected denied)
                {
                    return denied.Failure;
                }

                var basis = (PreparedPage)prepared;
                if (basis.Roots.Count == 0)
                {
                    return new ContentSearchOutcome.Page([], null, basis.Revision, false, basis.Scope);
                }

                ContentSearchOutcome result = await VerifyAndFinishAsync(basis, credential, request,
                    startSizeBudget(basis.Revision), search).ConfigureAwait(false);
                search.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                return new ContentSearchOutcome.Failure(ContentSearchIssue.Busy);
            }
            catch (ContentSearchStoreBusyException)
            {
                token.ThrowIfCancellationRequested();
                return new ContentSearchOutcome.Failure(ContentSearchIssue.Busy);
            }
        }
        finally
        {
            _searches.Release();
        }
    }

    private static TimeSpan ValidateReadBudget(TimeSpan readBudget)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(readBudget, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(readBudget, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
        return readBudget;
    }

    private async Task<Preparation> PrepareAsync(IContentSearchSnapshot snapshot, IpcCredential credential,
        IReadOnlyList<IpcRootGrant> admitted, ContentSearchRequest request, CancellationToken token)
    {
        var current = await snapshot.ReadGrantsAsync(credential, token).ConfigureAwait(false);
        if (current is null)
        {
            return Reject(ContentSearchIssue.Busy);
        }

        var before = admitted.ToDictionary(static grant => grant.RootId);
        var after = current.ToDictionary(static grant => grant.RootId);
        long[] roots = request.RootIds?.ToArray() ?? before.Values.Where(grant =>
            grant is { AllowsContent: true, RootEnabled: true }
            && after.TryGetValue(grant.RootId, out IpcRootGrant now) && now is { AllowsContent: true, RootEnabled: true })
            .Select(static grant => grant.RootId).ToArray();

        if (request.RootIds is not null)
        {
            if (roots.Any(id => !before.ContainsKey(id) || !after.ContainsKey(id)))
            {
                return Reject(ContentSearchIssue.RootNotFound);
            }

            foreach (long id in roots)
            {
                if (!before[id].RootEnabled || !after[id].RootEnabled)
                {
                    return Reject(ContentSearchIssue.RootDisabled, new([id], Aggregate: false, Content: false));
                }
            }

            foreach (long id in roots)
            {
                if (!before[id].AllowsContent || !after[id].AllowsContent)
                {
                    return Reject(ContentSearchIssue.Denied, new([id], Aggregate: false));
                }
            }
        }

        Dictionary<long, RootBasis> registrations = [];
        List<long> eligible = [];
        long revision = 0;
        foreach (long id in roots)
        {
            BrowseRoot root = await snapshot.Paths.ReadRootAsync(id, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("A granted search root is missing.");
            bool usable = DirectoryBrowseQueries.Eligible(root, overlapsStorage);
            if (usable)
            {
                eligible.Add(id);
            }

            registrations.Add(id, new(root, usable));
            revision = checked(revision + root.Registration.IndexRevision);
        }

        ContentSearchScope scope = new(roots);
        bool partial = eligible.Count != roots.Length;
        if (partial && request.RootIds is not null)
        {
            return Reject(ContentSearchIssue.Unavailable, ExplicitFailureScope(scope, request));
        }

        if (request.ExpectedRevision is { } expected && expected != revision)
        {
            return Reject(ContentSearchIssue.Busy);
        }

        ContentCorpus corpus = new(credential.Id, eligible, []);
        if (roots.Length == 0)
        {
            return new PreparedPage(scope, corpus, registrations, [], [], new Dictionary<long, ContentWitness>(), revision,
                Partial: false);
        }

        var phrases = QuotePhrases(request.Query);
        if (phrases is null)
        {
            return Reject(ContentSearchIssue.TooLarge, scope);
        }

        if (eligible.Count == 0 || phrases.Length == 0)
        {
            return new PreparedPage(scope, corpus, registrations, [], phrases, new Dictionary<long, ContentWitness>(),
                revision, partial);
        }

        Dictionary<long, RootExclusionRules> exclusions = [];
        List<PreparedEntry> entries = [];
        int pathCharacters = MaximumPathCharacters;
        IReadOnlyList<BrowseEntry> eligibleEntries = await snapshot.ReadEligibleEntriesAsync(corpus, token).ConfigureAwait(false);
        if (eligibleEntries.Count > ContentSearchLimits.MaximumLiveCandidates)
        {
            return Reject(ContentSearchIssue.TooLarge, scope);
        }

        foreach (BrowseEntry entry in eligibleEntries)
        {
            token.ThrowIfCancellationRequested();
            BrowseRoot root = registrations[entry.RootId].Root;
            if (!exclusions.TryGetValue(entry.RootId, out var rules))
            {
                rules = await snapshot.Paths.ReadExclusionsAsync(entry.RootId, token).ConfigureAwait(false);
                exclusions.Add(entry.RootId, rules);
            }

            IReadOnlyList<BrowsePathComponent>? chain;
            try
            {
                chain = await DirectoryBrowseQueries.ReadChainAsync(snapshot.Paths, root, rules, entry.Path,
                    entry, allowExcludedLeaf: false, token).ConfigureAwait(false);
            }
            catch (DirectoryBrowseQueries.PathLimitException)
            {
                return Reject(ContentSearchIssue.TooLarge, scope);
            }

            if (chain is null)
            {
                partial = true;
                continue;
            }

            int pathCost = chain.Sum(static item => item.Path.Length + item.ParentKey.Length);
            if (pathCost > pathCharacters)
            {
                return Reject(ContentSearchIssue.TooLarge, scope);
            }

            pathCharacters -= pathCost;
            entries.Add(new(entry, chain));
        }

        corpus = corpus with { FileIds = entries.Select(static entry => entry.Entry.Id).ToArray() };
        IReadOnlyList<StoredContentCandidate>? sources = await snapshot.ReadContentSourcesAsync(corpus,
            MaximumTextWorkBytes, token).ConfigureAwait(false);
        if (sources is null)
        {
            return Reject(ContentSearchIssue.TooLarge, scope);
        }

        if (sources.Count != entries.Count)
        {
            throw new InvalidDataException("The eligible search corpus changed within its read snapshot.");
        }

        Dictionary<long, PreparedEntry> entriesById = entries.ToDictionary(static entry => entry.Entry.Id);
        Dictionary<long, ContentWitness> witnesses = [];
        foreach (StoredContentCandidate source in sources)
        {
            byte[] bytes = EncodeContent(source.Content, source.Bytes);
            ContentWitness witness = Witness(source.FileId, source.Content, bytes);
            if (!entriesById.TryGetValue(source.FileId, out PreparedEntry? entry)
                || entry.Entry.Revision != witness.Revision)
            {
                throw new InvalidDataException("A search file and its content have different revisions.");
            }

            witnesses.Add(source.FileId, witness);
        }

        return new PreparedPage(scope, corpus, registrations, entries, phrases, witnesses, revision, partial);
    }

    private async Task<ContentSearchOutcome> VerifyAndFinishAsync(PreparedPage basis, IpcCredential credential,
        ContentSearchRequest request, Func<ContentSearchMatch, bool> tryFit, CancellationToken token)
    {
        int remaining = MaximumComponents;
        foreach (RootBasis root in basis.Roots.Values)
        {
            if (!root.Eligible)
            {
                continue;
            }

            BrowseProbeState? state = await ProbeAsync(root.Root, []).ConfigureAwait(false);
            if (state != BrowseProbeState.Verified)
            {
                return ProbeFailure(state);
            }
        }

        HashSet<long> verified = [];
        bool partial = basis.Partial;
        foreach (PreparedEntry candidate in basis.Entries)
        {
            var state = await ProbeAsync(basis.Roots[candidate.Entry.RootId].Root, candidate.Chain).ConfigureAwait(false);
            if (state is null)
            {
                return new ContentSearchOutcome.Failure(ContentSearchIssue.TooLarge, basis.Scope);
            }

            if (state is BrowseProbeState.RootUnavailable or BrowseProbeState.Busy)
            {
                return ProbeFailure(state);
            }

            if (state == BrowseProbeState.Verified)
            {
                verified.Add(candidate.Entry.Id);
            }
            else
            {
                partial = true;
            }
        }

        FinalPage? page = await store.ReadAsync((snapshot, ct) =>
            RecheckRankAndReadAsync(snapshot, basis, credential, request, tryFit, verified, partial, ct), token)
            .ConfigureAwait(false);
        if (page is null)
        {
            return new ContentSearchOutcome.Failure(ContentSearchIssue.Busy);
        }

        if (page.TooLarge)
        {
            return new ContentSearchOutcome.Failure(ContentSearchIssue.TooLarge, basis.Scope);
        }

        int next = request.Offset + page.Consumed;
        if (page.More && (page.Consumed == 0 || next > MaximumOffset))
        {
            return new ContentSearchOutcome.Failure(ContentSearchIssue.TooLarge, basis.Scope);
        }

        return new ContentSearchOutcome.Page(page.Matches, page.More ? next : null, basis.Revision, page.Partial,
            basis.Scope);

        async Task<BrowseProbeState?> ProbeAsync(BrowseRoot root, IReadOnlyList<BrowsePathComponent> chain)
        {
            int cost = 1 + root.Registration.Path.Count(static c => c == '\\') + chain.Count;
            if (cost > remaining)
            {
                return null;
            }

            remaining -= cost;
            BrowseProbeResult result = await verifier.VerifyAsync(root.Registration, chain, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result.State switch
            {
                BrowseProbeState.Verified when result.VerifiedComponents == chain.Count => result.State,
                BrowseProbeState.EntryUnavailable when result.VerifiedComponents >= 0
                    && result.VerifiedComponents < chain.Count => result.State,
                BrowseProbeState.RootUnavailable or BrowseProbeState.Busy => result.State,
                _ => throw new InvalidOperationException("The content probe did not verify the full path."),
            };
        }

        ContentSearchOutcome.Failure ProbeFailure(BrowseProbeState? state) => state switch
        {
            BrowseProbeState.RootUnavailable => new(ContentSearchIssue.Unavailable, ExplicitFailureScope(basis.Scope, request)),
            BrowseProbeState.Busy => new(ContentSearchIssue.Busy),
            _ => throw new InvalidOperationException("The root content probe returned an invalid state."),
        };
    }

    private async Task<FinalPage?> RecheckRankAndReadAsync(IContentSearchSnapshot snapshot, PreparedPage basis,
        IpcCredential credential, ContentSearchRequest request, Func<ContentSearchMatch, bool> tryFit,
        IReadOnlySet<long> verified, bool partial, CancellationToken token)
    {
        var grants = await snapshot.ReadGrantsAsync(credential, token).ConfigureAwait(false);
        if (grants is null)
        {
            return null;
        }

        Dictionary<long, BrowseRoot> roots = [];
        foreach (RootBasis prior in basis.Roots.Values)
        {
            if (!grants.Any(grant => grant.RootId == prior.Root.Id && grant is { AllowsContent: true, RootEnabled: true })
                || await snapshot.Paths.ReadRootAsync(prior.Root.Id, token).ConfigureAwait(false) is not { } now
                || DirectoryBrowseQueries.Eligible(now, overlapsStorage) != prior.Eligible
                || !SameRoot(prior.Root, now))
            {
                return null;
            }

            roots.Add(now.Id, now);
        }

        List<ContentSearchMatch> fresh = [];
        Dictionary<long, RootExclusionRules> exclusions = [];
        Dictionary<long, IReadOnlyList<BrowsePathComponent>> chains = [];
        IReadOnlyList<BrowseEntry> currentEntries = await snapshot.ReadEligibleEntriesAsync(basis.Corpus, token)
            .ConfigureAwait(false);
        if (currentEntries.Count > ContentSearchLimits.MaximumLiveCandidates)
        {
            return null;
        }

        Dictionary<long, BrowseEntry> entriesById = currentEntries.ToDictionary(static entry => entry.Id);
        foreach (PreparedEntry candidate in basis.Entries)
        {
            token.ThrowIfCancellationRequested();
            BrowseEntry prior = candidate.Entry;
            if (!verified.Contains(prior.Id))
            {
                continue;
            }

            if (!entriesById.TryGetValue(prior.Id, out BrowseEntry? leaf)
                || prior with { Generation = leaf.Generation } != leaf)
            {
                partial = true;
                continue;
            }

            if (!exclusions.TryGetValue(prior.RootId, out var rules))
            {
                rules = await snapshot.Paths.ReadExclusionsAsync(prior.RootId, token).ConfigureAwait(false);
                exclusions.Add(prior.RootId, rules);
            }

            IReadOnlyList<BrowsePathComponent>? chain;
            try
            {
                chain = await DirectoryBrowseQueries.ReadChainAsync(snapshot.Paths, roots[prior.RootId], rules, leaf.Path,
                    leaf, allowExcludedLeaf: false, token).ConfigureAwait(false);
            }
            catch (DirectoryBrowseQueries.PathLimitException)
            {
                partial = true;
                continue;
            }

            if (chain is null || !SameChain(candidate.Chain, chain))
            {
                partial = true;
                continue;
            }

            chains.Add(prior.Id, chain);
        }

        long[] verifiedIds = chains.Keys.Order().ToArray();
        ContentCorpus verifiedCorpus = basis.Corpus with { FileIds = verifiedIds };
        IReadOnlyList<StoredContentCandidate>? sources = await snapshot.ReadContentSourcesAsync(verifiedCorpus,
            MaximumTextWorkBytes, token).ConfigureAwait(false);
        if (sources is null)
        {
            return new([], 0, partial, More: false, TooLarge: true);
        }

        if (sources.Count != verifiedIds.Length)
        {
            throw new InvalidDataException("The verified search corpus changed within its read snapshot.");
        }

        Dictionary<long, StoredContentCandidate> sourcesById = [];
        foreach (StoredContentCandidate source in sources)
        {
            byte[] bytes = EncodeContent(source.Content, source.Bytes);
            ContentWitness witness = Witness(source.FileId, source.Content, bytes);
            if (!basis.Witnesses.TryGetValue(source.FileId, out ContentWitness? original)
                || !original.Matches(witness))
            {
                partial = true;
                chains.Remove(source.FileId);
                continue;
            }

            sourcesById.Add(source.FileId, source);
        }

        long[] liveIds = chains.Keys.Order().ToArray();
        ContentCorpus corpus = basis.Corpus with { FileIds = liveIds };
        int take = request.Offset < MaximumOffset ? Math.Min(request.Limit, MaximumOffset - request.Offset) : request.Limit;
        IReadOnlyList<RankedContent> ranked = basis.Phrases.Count == 0 || liveIds.Length == 0
            ? [] : await snapshot.RankAsync(corpus, basis.Phrases, request.Offset, take + 1, token).ConfigureAwait(false);
        bool more = ranked.Count > take;
        int prepBytes = MaximumTextWorkBytes, releaseBytes = MaximumTextWorkBytes, pathCharacters = MaximumPathCharacters;
        int consumed = 0;
        string expression = string.Join(' ', basis.Phrases);
        foreach (RankedContent hit in ranked.Take(take))
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<BrowsePathComponent> chain = chains[hit.FileId];
            BrowseEntry leaf = chain[^1].Entry ?? throw new InvalidDataException("A verified search path has no leaf entry.");
            int pathCost = chain.Sum(static item => item.Path.Length + item.ParentKey.Length);
            StoredContentCandidate sourceContent = sourcesById[hit.FileId];
            int bytes = sourceContent.Bytes;
            int prepareCost = checked(bytes * 4), releaseCost = checked(bytes * 2);
            if (prepareCost > prepBytes || releaseCost > releaseBytes || pathCost > pathCharacters)
            {
                more = true;
                break;
            }

            prepBytes -= prepareCost;
            releaseBytes -= releaseCost;
            pathCharacters -= pathCost;
            StoredContent content = sourceContent.Content;
            if (content.Revision != leaf.Revision)
            {
                throw new InvalidDataException("A search file and its content have different revisions.");
            }

            byte[] source = EncodeContent(content, bytes);
            ExcerptRange range = await snapshot.ReadExcerptRangeAsync(corpus, hit.FileId, expression, token)
                .ConfigureAwait(false);
            ContentSearchMatch match = new(hit.FileId, hit.RootId, leaf.Path, leaf.Revision,
                ContentExcerpt.Window(source, range), hit.Rank);
            if (!tryFit(match))
            {
                more = true;
                break;
            }

            fresh.Add(match);
            consumed++;
        }

        return new(fresh, consumed, partial, more);
    }

    private static string[]? QuotePhrases(string query)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<string> phrases = [];
        int bytes = 0;
        for (int start = 0; start < query.Length;)
        {
            if (query[start] == '\0' || char.IsWhiteSpace(query[start]))
            {
                start++;
                continue;
            }

            int end = start + 1;
            while (end < query.Length && query[end] != '\0' && !char.IsWhiteSpace(query[end]))
            {
                end++;
            }

            string chunk = query[start..end];
            start = end;
            if (!seen.Add(chunk))
            {
                continue;
            }

            string phrase = "\"" + chunk.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
            bytes += StrictUtf8.GetByteCount(phrase) + (phrases.Count == 0 ? 0 : 1);
            if (phrases.Count == ContentSearchLimits.MaximumPhrases || bytes > MaximumExpressionBytes)
            {
                return null;
            }

            phrases.Add(phrase);
        }

        return phrases.ToArray();
    }

    private static byte[] EncodeContent(StoredContent text, int bytes)
    {
        byte[] source = StrictUtf8.GetBytes(text.Text);
        if (source.Length != bytes || text.Text.Length != text.Units)
        {
            throw new InvalidDataException("Stored content length does not match the extracted text.");
        }

        return source;
    }

    private static ContentWitness Witness(long fileId, StoredContent text, ReadOnlySpan<byte> source) =>
        new(fileId, text.Revision, text.Extractor, text.Version, text.ExtractedAt, text.Units, source.Length,
            SHA256.HashData(source));

    private static bool SameRoot(BrowseRoot before, BrowseRoot after) =>
        before.Registration.Path == after.Registration.Path
        && before.Registration.VolumeIdentity == after.Registration.VolumeIdentity
        && before.Registration.DirectoryIdentity == after.Registration.DirectoryIdentity
        && before.Registration.PolicyRevision == after.Registration.PolicyRevision
        && before.Registration.CacheState == after.Registration.CacheState
        && before.VisibleGenerationFloor == after.VisibleGenerationFloor;

    private static bool SameChain(IReadOnlyList<BrowsePathComponent> before, IReadOnlyList<BrowsePathComponent> after) =>
        before.Count == after.Count && before.Zip(after, SameComponent).All(static same => same);

    private static bool SameComponent(BrowsePathComponent a, BrowsePathComponent b) =>
        a.RootId == b.RootId && a.Path == b.Path && a.Key == b.Key && a.ParentKey == b.ParentKey
        && a.Name == b.Name && a.Type == b.Type && a.Identity == b.Identity && a.TraversalOnly == b.TraversalOnly
        && a.Entry?.Id == b.Entry?.Id && (a.Type == IndexEntryType.Directory || (a.Entry?.Size == b.Entry?.Size
            && a.Entry?.Created == b.Entry?.Created && a.Entry?.Modified == b.Entry?.Modified
            && a.Entry?.NtfsChangeTimeTicks == b.Entry?.NtfsChangeTimeTicks));

    private static Rejected Reject(ContentSearchIssue issue, ContentSearchScope? scope = null) => new(new(issue, scope));

    private static ContentSearchScope ExplicitFailureScope(ContentSearchScope scope, ContentSearchRequest request) =>
        request.RootIds?.Count == 1 ? scope with { Aggregate = false } : scope;

    private abstract record Preparation;
    private sealed record Rejected(ContentSearchOutcome.Failure Failure) : Preparation;
    private sealed record RootBasis(BrowseRoot Root, bool Eligible);
    private sealed record PreparedPage(ContentSearchScope Scope, ContentCorpus Corpus,
        IReadOnlyDictionary<long, RootBasis> Roots, IReadOnlyList<PreparedEntry> Entries, IReadOnlyList<string> Phrases,
        IReadOnlyDictionary<long, ContentWitness> Witnesses, long Revision, bool Partial) : Preparation;
    private sealed record PreparedEntry(BrowseEntry Entry, IReadOnlyList<BrowsePathComponent> Chain);
    private sealed record FinalPage(IReadOnlyList<ContentSearchMatch> Matches, int Consumed, bool Partial, bool More,
        bool TooLarge = false);
    private sealed record ContentWitness(long FileId, long Revision, string Extractor, string Version, string ExtractedAt,
        long Units, int Bytes, byte[] Digest)
    {
        public bool Matches(ContentWitness other) => FileId == other.FileId && Revision == other.Revision
            && Extractor == other.Extractor && Version == other.Version && ExtractedAt == other.ExtractedAt
            && Units == other.Units && Bytes == other.Bytes && Digest.AsSpan().SequenceEqual(other.Digest);
    }
}
