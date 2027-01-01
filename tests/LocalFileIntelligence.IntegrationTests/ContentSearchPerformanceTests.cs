using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Search;
using static LocalFileIntelligence.IntegrationTests.ContentSearchFixture;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class ContentSearchPerformanceTests
{
    [WindowsFact]
    public async Task OversizedLiveCorpusFailsClosedBeforeAnyProbeOrRanking()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var root = await AddRootAsync(store, "oversized");
        await AddBatchAsync(store, root.Id, ContentSearchLimits.MaximumLiveCandidates + 1, "synthetic");
        var probe = new Probe((_, _, _) => throw new InvalidOperationException("An oversized corpus must not be probed."));

        ContentSearchOutcome outcome = await SearchAsync(store, new("synthetic", null, 25, 0, null), probe);

        Assert.Equal(ContentSearchIssue.TooLarge, Assert.IsType<ContentSearchOutcome.Failure>(outcome).Issue);
    }
}
