using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;
using static LocalFileIntelligence.Application.Watching.RootWatchAction;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class RootEventDebouncerTests
{
    [Fact]
    public void QuietWindowCoalescesOutOfOrderWorkAndBothRenameEndpointsByKey()
    {
        TestClock clock = new();
        RootEventDebouncer work = Create();
        work.Add([new(Changed, @"nested\z"), new(Created, "nested/Z"), new(Deleted, @"nested\Z"),
            new(RenameNew, @"nested\C"), new(RenameOld, "case.txt")], clock.GetElapsedTime(0));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        work.Add([new(RenameNew, "CASE.txt"), new(RenameOld, @"nested\b"), new(RenameNew, @"nested\C"),
            new(RenameOld, @"nested\C"), new(RenameNew, @"nested\a"), new(RenameOld, @"nested\lone")], clock.GetElapsedTime(0));
        clock.Advance(TimeSpan.FromMilliseconds(499));
        Assert.Null(work.Take(clock.GetElapsedTime(0)));

        clock.Advance(TimeSpan.FromMilliseconds(1));
        RootRecheckBatch batch = Assert.IsType<RootRecheckBatch>(work.Take(clock.GetElapsedTime(0)));
        Assert.Equal(new[] { "CASE.TXT", @"NESTED\A", @"NESTED\B", @"NESTED\C", @"NESTED\LONE", @"NESTED\Z" }, batch.Keys);
        Assert.Equal((9L, 7L), (batch.RootId, batch.PolicyRevision));
        Assert.False(batch.CoverageGap);
        Assert.Null(work.Take(clock.GetElapsedTime(0)));
        Assert.DoesNotContain("CASE.TXT", batch.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ContinuousSavesCannotDeferTheFirstWindowPastTwoSeconds()
    {
        TestClock clock = new();
        RootEventDebouncer work = Create();
        RootWatchRecord[] changes = [new(Changed, "frequent.txt")];
        for (int i = 0; i < 5; i++)
        {
            work.Add(changes, clock.GetElapsedTime(0));
            Assert.Null(work.Take(clock.GetElapsedTime(0)));
            clock.Advance(TimeSpan.FromMilliseconds(400));
        }

        Assert.Equal("FREQUENT.TXT", Assert.Single(Assert.IsType<RootRecheckBatch>(work.Take(clock.GetElapsedTime(0))).Keys));
    }

    [Fact]
    public void LaterHintsJoinAnAlreadyDueBatchWithoutDelayingCapture()
    {
        RootEventDebouncer work = Create();
        TimeSpan now = TimeSpan.FromMilliseconds(600);
        work.Add([new(Changed, "first.txt")], TimeSpan.Zero);
        work.Add([new(Changed, "later.txt")], now);

        RootRecheckBatch batch = Assert.IsType<RootRecheckBatch>(work.Take(now));
        Assert.Equal(new[] { "FIRST.TXT", "LATER.TXT" }, batch.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaturationDiscardsPartialKeysAndKeepsOnlyOneGapUntilCapture(bool characterLimit)
    {
        RootEventDebouncer work = Create();
        string prefix = string.Join('\\', Enumerable.Repeat(new string('x', 255), 64));
        int limit = characterLimit ? 1 : RootEventDebouncer.MaximumKeys;
        RootWatchRecord Record(int i) => new(Changed, characterLimit ? $@"{prefix}\{i}" : $"file-{i}");
        for (int i = 0; i < limit; i++)
        {
            Assert.False(work.Add([Record(i)], TimeSpan.Zero).Saturated);
            Assert.Equal(i + 1, work.PendingKeys);
            Assert.InRange(work.PendingCharacters, 1, RootEventDebouncer.MaximumCharacters);
        }

        RootWatchRecord[] repeat = Enumerable.Repeat(Record(0), characterLimit ? 1 : 1024).ToArray();
        Assert.False(work.Add(repeat, TimeSpan.Zero).Saturated);
        RootWatchRecord invalid = new(Changed, @"..\rejected.txt");
        Assert.Equal(new HintAdmission(2, true), work.Add([invalid, Record(limit), invalid], TimeSpan.Zero));
        for (int i = 0; i < 6; i++)
        {
            Assert.False(work.Add(repeat, TimeSpan.Zero).Saturated);
            Assert.Equal(0, work.PendingKeys);
            Assert.Equal(0, work.PendingCharacters);
        }

        RootRecheckBatch gap = Assert.IsType<RootRecheckBatch>(work.Take(TimeSpan.Zero));
        Assert.True(gap.CoverageGap);
        Assert.Empty(gap.Keys);
        Assert.Null(work.Take(TimeSpan.Zero));
    }

    [Theory]
    [InlineData("cache", @"Cache\BACKUP~1", false)]
    [InlineData("cache", @"Cache\BACKUP~1", true)]
    [InlineData(@"Backup~2023\node_modules", @"Backup~2023\node_modules", false)]
    [InlineData("BACKUP~1.long", "BACKUP~1.long", false)]
    public void ExcludedBurstsDoNotUseKeyOrCharacterCapacity(string exclusion, string parent, bool includeNestedRule)
    {
        RootEventDebouncer work = Create(includeNestedRule ? [new(exclusion, true), new(parent, true)] : [new(exclusion, true)]);
        var excluded = Enumerable.Range(0, 60)
            .Select(i => new RootWatchRecord(Changed, $@"{parent}\file-{i:D2}-{new string('x', 236)}")).ToArray();
        foreach (TimeSpan now in new[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(600) })
        {
            Assert.Equal(default, work.Add(excluded, now));
            Assert.Equal(0, work.PendingKeys);
            Assert.Equal(0, work.PendingCharacters);
            Assert.Null(work.Due);
        }

        string sibling = $@"{exclusion}-old\eligible";
        work.Add([.. excluded, new(Changed, sibling)], TimeSpan.FromMilliseconds(601));
        RootRecheckBatch batch = Assert.IsType<RootRecheckBatch>(work.Take(TimeSpan.FromMilliseconds(1101)));
        Assert.False(batch.CoverageGap);
        Assert.Equal(IndexEntryPath.NormalizeKey(sibling), Assert.Single(batch.Keys));
    }

    [Theory]
    [InlineData(Created)]
    [InlineData(RenameOld)]
    [InlineData(RenameNew)]
    [InlineData(Deleted)]
    public void ExactExcludedTopologyWithoutTypeInformationSignalsRootOnly(RootWatchAction action)
    {
        RootEventDebouncer work = Create(new("exact", false), new("cache", true));
        work.Add([new(Changed, "exact"), new(Changed, "exact")], TimeSpan.Zero);
        Assert.Null(work.Take(TimeSpan.FromSeconds(1)));
        work.Add([new(action, "exact"), new(Changed, @"cache\blocked")], TimeSpan.FromSeconds(1));
        RootRecheckBatch batch = Assert.IsType<RootRecheckBatch>(work.Take(TimeSpan.FromSeconds(2)));
        Assert.True(batch.RootOnly);
        Assert.False(batch.CoverageGap);
        Assert.Empty(batch.Keys);
    }

    [Fact]
    public void MovesAcrossExclusionsAndSubtreesRetainOnlyEligibleRechecks()
    {
        RootEventDebouncer work = Create(new(@"parent\cache", true), new("ALIAS~1", true), new("exact", false));
        work.Add([new(RenameOld, @"parent\cache"), new(RenameNew, "recovered"),
            new(RenameOld, "formerly-eligible"), new(RenameNew, @"parent\cache"),
            new(RenameOld, "parent"), new(RenameNew, "new-parent"),
            new(Deleted, @"old-dir\move"), new(Created, @"new-dir\move"),
            new(Changed, @"EXACT\child"), new(Changed, @"ALIAS~1\ambiguous")], TimeSpan.Zero);

        RootRecheckBatch batch = Assert.IsType<RootRecheckBatch>(work.Take(TimeSpan.FromSeconds(1)));
        Assert.Equal(new[] { @"ALIAS~1\AMBIGUOUS", @"EXACT\CHILD", "FORMERLY-ELIGIBLE", "NEW-PARENT",
            @"NEW-DIR\MOVE", @"OLD-DIR\MOVE", "PARENT", "RECOVERED" }.Order(StringComparer.Ordinal), batch.Keys);
        Assert.False(batch.CoverageGap);
    }

    [Fact]
    public void RejectsBadNamesIndividuallyAndProjectsOnlyUnambiguousStreams()
    {
        RootEventDebouncer work = Create([new("blocked.txt", false)]);
        string[] invalid = [@"..\escape", @"\\host\share\x", @"\\?\C:\x", @"C:\x", "C:relative",
            "a:Zone.Identifier", @"dir:stream\child", "entry:", "entry:s:$DATA", @"..\base:stream", @"\outside:stream",
            "invalid-\uD800", "COM1.txt"];
        HintAdmission admission = work.Add([.. invalid.Select(static path => new RootWatchRecord(RenameNew, path)),
            new(RenameOld, "eligible-mate"), new(Changed, "synthetic.txt:Zone.Identifier"),
            new(Changed, @"directory\a:Zone.Identifier"), new(Created, "blocked.txt:Zone.Identifier")], TimeSpan.Zero);
        RootRecheckBatch batch = Assert.IsType<RootRecheckBatch>(work.Take(TimeSpan.FromSeconds(1)));

        Assert.Equal(invalid.Length, admission.Rejected);
        Assert.False(admission.Saturated);
        Assert.False(batch.RootOnly);
        Assert.False(batch.CoverageGap);
        Assert.Equal(new[] { @"DIRECTORY\A", "ELIGIBLE-MATE", "SYNTHETIC.TXT" }, batch.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsMalformedNamesWithoutAdmittingWorkWhileGapIsPending(bool waitingForPolicy)
    {
        RootEventDebouncer work = Create();
        if (waitingForPolicy)
        {
            work.InvalidatePolicy(8);
        }
        else
        {
            work.MarkGap();
        }

        HintAdmission admission = work.Add([new(Changed, @"..\rejected.txt"), new(Changed, "valid.txt"),
            new(Changed, "valid.txt:"), new(Changed, "valid.txt:Zone.Identifier")], TimeSpan.Zero);
        Assert.Equal(new HintAdmission(2, false), admission);
        if (waitingForPolicy)
        {
            Assert.Null(work.Take(TimeSpan.Zero));
            work.SetPolicy(new(9, 8, new([])));
        }

        RootRecheckBatch gap = Assert.IsType<RootRecheckBatch>(work.Take(TimeSpan.Zero));
        Assert.True(gap.CoverageGap);
        Assert.Empty(gap.Keys);
    }

    private static RootEventDebouncer Create(params IndexPathExclusion[] rules) => new(new(9, 7, new(rules)));
}
