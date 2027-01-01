using LocalFileIntelligence.Application.Search;
using static LocalFileIntelligence.IntegrationTests.ContentSearchFixture;
using static LocalFileIntelligence.IntegrationTests.MetadataSearchQueriesTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using static LocalFileIntelligence.IntegrationTests.SqliteFileEntryRepositoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class SqliteMetadataSearchReaderTests
{
    [WindowsFact]
    public async Task SearchMatchesLiteralTermsAcrossThePathAndBreaksTiesById()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var first = await AddRootAsync(store, "metadata-first", content: false);
        var second = await AddRootAsync(store, "metadata-second");
        var hidden = await AddRootAsync(store, "metadata-hidden", content: null);
        await AddMetadataEntryAsync(store, first.Id, "2024", directory: true);
        long nested = await AddMetadataEntryAsync(store, first.Id, @"2024\budget.xlsx");
        long early = await AddMetadataEntryAsync(store, second.Id, "Budget_2024.xlsx");
        long late = await AddMetadataEntryAsync(store, first.Id, "Budget_2024.xlsx");
        await AddMetadataEntryAsync(store, first.Id, "budget.xlsx");
        await AddMetadataEntryAsync(store, hidden.Id, "000-budget-2024.xlsx");
        long literal = await AddMetadataEntryAsync(store, first.Id, "2024\\Caf\u00E9%_Plan.txt");
        long decomposed = await AddMetadataEntryAsync(store, first.Id, "Cafe\u0301%_Plan.txt");
        await AddFileAsync(store, first.Id, "ordinary.txt", "contentexclusive");

        Assert.Equal([nested, early, late], await FindAsync("  budget 2024 BUDGET "));
        Assert.Equal([literal], await FindAsync("2024/CAF\u00C9%_"));
        Assert.Equal([literal], await FindAsync("\\CAF\u00C9%_"));
        Assert.Equal([literal], await FindAsync("CAF\u00C9%_"));
        Assert.Equal([decomposed], await FindAsync("CAFE\u0301%_"));
        Assert.Empty(await FindAsync("cafe%_"));
        Assert.Empty(await FindAsync("contentexclusive"));

        async Task<long[]> FindAsync(string query) =>
            (await PageAsync(store, new(query, null, null, 25, 0, null))).Entries.Select(entry => entry.Id).ToArray();
    }

    [WindowsFact]
    public async Task CandidateWindowFiltersEachRootsPolicyAndExtensionBeforeOffset()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        var stricter = await AddRootAsync(store, "metadata-floor");
        var other = await AddRootAsync(store, "metadata-extensions");
        await ExecuteAsync(store, "UPDATE index_roots SET scan_generation=1, visible_generation_floor=1 WHERE id=$root;",
            ("$root", stricter.Id));
        await AddMetadataEntryAsync(store, stricter.Id, "match-below.pdf");
        await AddMetadataEntryAsync(store, stricter.Id, "match-exact.pdf", generation: 1);
        await InsertRawExclusionAsync(store, stricter.Id, "match-exact.pdf", recursive: false);
        await AddMetadataEntryAsync(store, stricter.Id, "match-tree", directory: true, generation: 1);
        await AddMetadataEntryAsync(store, stricter.Id, @"match-tree\match-hidden.pdf", generation: 1);
        await InsertRawExclusionAsync(store, stricter.Id, "match-tree", recursive: true);
        await AddMetadataEntryAsync(store, stricter.Id, "match-directory.pdf", directory: true, generation: 1);
        long permitted = await AddMetadataEntryAsync(store, stricter.Id, "match-open.pdf", generation: 1);
        long otherFloor = await AddMetadataEntryAsync(store, other.Id, "match-below.pdf");
        long unavailable = await AddMetadataEntryAsync(store, other.Id, "match-deleted.pdf");
        long excluded = await AddMetadataEntryAsync(store, other.Id, "match-excluded.pdf");
        await ExecuteAsync(store, """
            UPDATE file_entries SET is_deleted=1, deleted_at=$stamp WHERE id=$unavailable;
            UPDATE file_entries SET indexing_status='excluded' WHERE id=$excluded;
            """, ("$stamp", Stamp), ("$unavailable", unavailable), ("$excluded", excluded));

        var request = new MetadataSearchRequest("match", null, [".PDF", ".pdf"], 1, 0, null);
        var first = await PageAsync(store, request);
        Assert.Equal(otherFloor, Assert.Single(first.Entries).Id);
        Assert.Equal(1, first.NextOffset);
        Assert.False(first.Partial);
        var second = await PageAsync(store, request with { Offset = 1 });
        Assert.Equal(permitted, Assert.Single(second.Entries).Id);
        Assert.Null(second.NextOffset);
        Assert.False(second.Partial);
    }
}
