using System.Text;
using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Search;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService.Ipc;
using static LocalFileIntelligence.IntegrationTests.ContentSearchFixture;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class ContentSearchQueriesTests
{
    [WindowsFact]
    public async Task TiesAndLookaheadPreserveTheLastLegalOffset()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "window");
        await AddBatchAsync(store, root.Id, 10_002, "synthetic");
        var query = new ContentSearchRequest("synthetic", null, 25, 9_999, null);
        var first = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query));
        Assert.Equal("bulk-010000.txt", Assert.Single(first.Matches).Path);
        Assert.Equal(10_000, first.NextOffset);

        var lastRequest = query with { Offset = 10_000, ExpectedRevision = first.Revision };
        var last = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, lastRequest));
        Assert.Equal(["bulk-010001.txt", "bulk-010002.txt"], last.Matches.Select(match => match.Path));
        Assert.Equal(last.Matches[0].Rank, last.Matches[1].Rank);
        Assert.Null(last.NextOffset);
        Assert.Equal(ContentSearchIssue.TooLarge, Assert.IsType<ContentSearchOutcome.Failure>(
            await SearchAsync(store, lastRequest with { Limit = 1 })).Issue);
    }

    [WindowsFact]
    public async Task EscapedBytesBoundTheActualEncodedPageWithoutSkippingDeferredHits()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "escaped");
        string controls = new('\u0007', 502);
        await AddBatchAsync(store, root.Id, 100, "synthetic " + controls + " final");
        var grants = Assert.IsAssignableFrom<IReadOnlyList<IpcRootGrant>>(
            await new SqliteIpcAuthorizationReader(store).ReadCurrentGrantsAsync(QueryCredential, default));
        var handler = new ContentSearchHandler(new(new SqliteContentSearchReader(store), new Probe(),
            static _ => false, TimeProvider.System, TimeSpan.FromSeconds(5)));
        var context = new PipeRequestContext(Guid.NewGuid(), QueryCredential.Id, IpcEndpoint.Query, grants, QueryCredential,
            IpcVersionPolicy.Default);
        List<string> paths = [];
        int offset = 0;
        long? expected = null;
        do
        {
            var reply = await handler.ReadAsync(context, new IpcRequest<SearchContentRequest>(new(1, 0), Guid.NewGuid(),
                QueryOperations.SearchContent, new() { Query = "synthetic", Limit = 100, Offset = offset, ExpectedIndexRevision = expected }),
                default);
            var page = Assert.IsType<PipeReply.Result<SearchContentResult>>(reply).Value;
            Assert.True(BrowseSize.Fits(page));
            Assert.True(page.Untrusted);
            Assert.False(page.Partial);
            Assert.NotEmpty(page.Matches);
            Assert.All(page.Matches, match => Assert.StartsWith("synthetic " + controls, match.Excerpt, StringComparison.Ordinal));
            paths.AddRange(page.Matches.Select(match => match.RelativePath));
            if (page.NextOffset is not { } next)
            {
                break;
            }

            Assert.Equal(paths.Count, next);
            Assert.True(next > offset);
            offset = next;
            expected = page.IndexRevision;
        }
        while (paths.Count < 100);

        Assert.True(offset > 0);
        Assert.Equal(Enumerable.Range(1, 100).Select(i => $"bulk-{i:D6}.txt"), paths);
        Assert.Equal(ContentSearchIssue.TooLarge, Assert.IsType<ContentSearchOutcome.Failure>(
            await SearchAsync(store, new("synthetic", null, 25, 0, null), sizing: static _ => static _ => false)).Issue);
    }

    [WindowsFact]
    public async Task TextWorkBudgetDefersLargeRowsAndExcludesAnUnverifiedLeafBeforePaging()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "bounded-text");
        string text = "synthetic " + new string('\u754c', (2 * 1024 * 1024) - 10);
        long first = await AddFileAsync(store, root.Id, "first.txt", text);
        long second = await AddFileAsync(store, root.Id, "second.txt", text);
        long third = await AddFileAsync(store, root.Id, "third.txt", "synthetic spare");
        var query = new ContentSearchRequest("synthetic", null, 25, 0, null);
        var page = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query));
        Assert.Equal([first], page.Matches.Select(match => match.FileId));
        Assert.Equal(1, page.NextOffset);
        Assert.False(page.Partial);

        var withoutFirst = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query, Omit(first)));
        Assert.Equal([second, third], withoutFirst.Matches.Select(match => match.FileId));
        Assert.True(withoutFirst.Partial);
        Assert.Null(withoutFirst.NextOffset);

        var next = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store,
            query with { Offset = 1, ExpectedRevision = page.Revision }, Omit(second)));
        Assert.Equal([third], next.Matches.Select(match => match.FileId));
        Assert.True(next.Partial);
        Assert.Null(next.NextOffset);

        var saturated = new Probe((_, chain, _) => Task.FromResult(chain.LastOrDefault()?.Entry?.Id == third
            ? new BrowseProbeResult(BrowseProbeState.Busy)
            : new BrowseProbeResult(BrowseProbeState.Verified, chain.Count)));
        Assert.Equal(ContentSearchIssue.Busy, Assert.IsType<ContentSearchOutcome.Failure>(
            await SearchAsync(store, query with { Offset = 1, ExpectedRevision = page.Revision }, saturated)).Issue);

        static Probe Omit(long id) => new((_, chain, _) => Task.FromResult(chain.LastOrDefault()?.Entry?.Id == id
            ? new BrowseProbeResult(BrowseProbeState.EntryUnavailable, chain.Count - 1)
            : new BrowseProbeResult(BrowseProbeState.Verified, chain.Count)));
    }

    [WindowsFact]
    public async Task UnreadableCorpusRowsCannotChangeRankOrPagination()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "live-ranking");
        long readable = await AddFileAsync(store, root.Id, "readable.txt", "needle");
        long unreadable = await AddFileAsync(store, root.Id, "unreadable.txt",
            "needle " + string.Concat(Enumerable.Repeat("padding ", 20)));
        var query = new ContentSearchRequest("needle", [root.Id], 1, 0, null);
        var denied = new Probe((_, chain, _) => Task.FromResult(chain.LastOrDefault()?.Entry?.Id == unreadable
            ? new BrowseProbeResult(BrowseProbeState.EntryUnavailable, chain.Count - 1)
            : new BrowseProbeResult(BrowseProbeState.Verified, chain.Count)));

        var partial = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query, denied));
        var onlyReadable = Assert.Single(partial.Matches);
        Assert.Equal(readable, onlyReadable.FileId);
        Assert.True(partial.Partial);
        Assert.Null(partial.NextOffset);

        await ExecuteAsync(store, "UPDATE file_entries SET indexing_status='excluded' WHERE id=$file;", ("$file", unreadable));
        var baseline = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query));
        Assert.Equal(onlyReadable.Rank, Assert.Single(baseline.Matches).Rank);
        Assert.False(baseline.Partial);
        Assert.Null(baseline.NextOffset);
    }

    [WindowsFact]
    public async Task ExcerptKeepsTheHitAfterLongTokensAndPreservesUnicodeAndControlText()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "focused");
        await AddFileAsync(store, root.Id, "unicode.txt",
            new string('z', 900) + " \U0001f600 synthetic \u001e+\u001f " + new string('x', 900));
        var page = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, new("synthetic", null, 25, 0, null)));
        string excerpt = Assert.Single(page.Matches).Excerpt;
        Assert.Equal(512, excerpt.EnumerateRunes().Count());
        Assert.Contains("\U0001f600 synthetic \u001e+\u001f", excerpt, StringComparison.Ordinal);
        Assert.DoesNotContain('\ufffd', excerpt);
        string prefix = new string('z', 300) + "\U0001f600" + new string('z', 127);
        int start = Encoding.UTF8.GetByteCount(prefix);
        string boundary = ContentExcerpt.Window(Encoding.UTF8.GetBytes(prefix + "synthetic" + new string('x', 600)),
            new(start, start + "synthetic".Length));
        Assert.StartsWith("\U0001f600", boundary, StringComparison.Ordinal);
        Assert.Equal(512, boundary.EnumerateRunes().Count());
    }

    [Fact]
    public void ExcerptTruncatesLongMatchAtACompleteSupplementaryScalar()
    {
        const string prefix = "leading context ";
        string expected = new string('x', 511) + "\U0001f600";
        string matched = expected + " rest of the match";
        byte[] source = Encoding.UTF8.GetBytes(prefix + matched + " and some context");
        int matchStart = Encoding.UTF8.GetByteCount(prefix);
        string excerpt = ContentExcerpt.Window(source, new(matchStart, matchStart + Encoding.UTF8.GetByteCount(matched)));
        Assert.Equal(expected, excerpt);
        Assert.Equal(512, excerpt.EnumerateRunes().Count());
        Assert.DoesNotContain('\ufffd', excerpt);
    }

    [WindowsFact]
    public async Task InvalidBudgetIsRejectedAndTimerSetupFailureDoesNotLeakSearchAdmission()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var reader = new SqliteContentSearchReader(store);
        var probe = new Probe();
        foreach (TimeSpan budget in new[] { Timeout.InfiniteTimeSpan, TimeSpan.Zero, TimeSpan.FromMilliseconds(uint.MaxValue) })
        {
            Assert.Throws<ArgumentOutOfRangeException>("readBudget",
                () => new ContentSearchQueries(reader, probe, static _ => false, TimeProvider.System, budget));
        }

        var queries = new ContentSearchQueries(reader, probe, static _ => false, new FirstTwoTimersFail(), TimeSpan.FromSeconds(5));
        var request = new ContentSearchRequest("synthetic", null, 25, 0, null);
        Task<ContentSearchOutcome> Search() =>
            queries.SearchAsync(QueryCredential, [], request, static _ => static _ => true, default);
        await Assert.ThrowsAsync<InvalidOperationException>(Search);
        await Assert.ThrowsAsync<InvalidOperationException>(Search);
        Assert.Empty(Assert.IsType<ContentSearchOutcome.Page>(await Search()).Matches);
    }

    [WindowsFact]
    public async Task GenerationOnlyRescanDoesNotOmitLiveVerifiedContent()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "generation");
        long file = await AddFileAsync(store, root.Id, "hit.txt", "synthetic");
        var probe = new Probe(async (_, chain, _) =>
        {
            if (chain.Count == 0)
            {
                await ExecuteAsync(store,
                    "UPDATE file_entries SET last_seen_generation=last_seen_generation+1 WHERE id=$file;", ("$file", file));
            }

            return new(BrowseProbeState.Verified, chain.Count);
        });

        var page = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store,
            new("synthetic", [root.Id], 25, 0, null), probe));
        Assert.Equal(file, Assert.Single(page.Matches).FileId);
        Assert.False(page.Partial);
    }

    [WindowsFact]
    public async Task ReleaseIgnoresRoutineWritesButOmitsReplacedAndGrownTextAtTheSameFileRevision()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "freshness");
        long changed = await AddFileAsync(store, root.Id, "same-size.txt", "synthetic OLD");
        long grown = await AddFileAsync(store, root.Id, "grown.txt", "synthetic OLD");
        long intact = await AddFileAsync(store, root.Id, "intact.txt", "synthetic OLD");
        var query = new ContentSearchRequest("synthetic", [root.Id], 25, 0, null);
        var before = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query));
        var probe = new Probe(async (_, chain, _) =>
        {
            if (chain.Count == 0)
            {
                await ExecuteAsync(store,
                    """
                    BEGIN IMMEDIATE;
                    UPDATE file_entries SET last_seen_at='2026-01-02T00:00:00.000Z', sha256=$digest WHERE id=$intact;
                    UPDATE file_contents SET extracted_text='synthetic NEW' WHERE file_id=$changed;
                    UPDATE file_contents SET extracted_text='synthetic more text', content_length=19 WHERE file_id=$grown;
                    UPDATE index_roots SET index_revision=index_revision+1 WHERE id=$root;
                    COMMIT;
                    """, ("$root", root.Id), ("$intact", intact), ("$digest", new string('a', 64)),
                    ("$changed", changed), ("$grown", grown));
            }

            return new(BrowseProbeState.Verified, chain.Count);
        });
        var page = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query with { ExpectedRevision = before.Revision }, probe));
        Assert.Equal(before.Revision, page.Revision);
        Assert.Equal(intact, Assert.Single(page.Matches).FileId);
        Assert.True(page.Partial);
        Assert.Equal(ContentSearchIssue.Busy, Assert.IsType<ContentSearchOutcome.Failure>(await SearchAsync(store,
            query with { ExpectedRevision = before.Revision, Offset = 1 })).Issue);
    }

    [WindowsFact]
    public async Task RecoveryOfAnAuthorizedUnavailableRootInvalidatesStrictContinuation()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var visible = await AddRootAsync(store, "available");
        var unavailable = await AddRootAsync(store, "offline");
        await AddFileAsync(store, visible.Id, "a.txt", "synthetic");
        await AddFileAsync(store, visible.Id, "b.txt", "synthetic");
        await AddFileAsync(store, unavailable.Id, "c.txt", "synthetic");
        SqliteIndexRootRepository roots = new(store);
        var offline = Assert.IsType<IndexRoot>(await roots.UpdateStateAsync(unavailable.Id, true, IndexRootStatus.Offline, DateTimeOffset.UtcNow));
        var query = new ContentSearchRequest("synthetic", null, 1, 0, null);
        var first = Assert.IsType<ContentSearchOutcome.Page>(await SearchAsync(store, query));
        Assert.True(first.Partial);
        Assert.Equal(1, first.NextOffset);
        Assert.Equal(visible.IndexRevision + 2 + offline.IndexRevision, first.Revision);
        Assert.Equal([visible.Id, unavailable.Id], first.Scope.RootIds);

        await roots.UpdateStateAsync(offline.Id, true, IndexRootStatus.Ready, DateTimeOffset.UtcNow);
        Assert.Equal(ContentSearchIssue.Busy, Assert.IsType<ContentSearchOutcome.Failure>(await SearchAsync(store,
            query with { ExpectedRevision = first.Revision, Offset = 1 })).Issue);
    }

    private sealed class FirstTwoTimersFail : TimeProvider
    {
        private int _attempts;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            ++_attempts <= 2 ? throw new InvalidOperationException("Synthetic timer failure.")
            : System.CreateTimer(callback, state, dueTime, period);
    }
}
