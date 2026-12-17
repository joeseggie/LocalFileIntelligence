using System.Globalization;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.FtsAssertions;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.ScanAndJobRepositoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class SqliteFileEntryRepositoryTests
{
    private static readonly DateTimeOffset Timestamp =
        DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", CultureInfo.InvariantCulture);

    [Fact]
    public async Task UpsertKeepsStableIdAndInvalidatesStaleHashAndContentOnMetadataChange()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteFileEntryRepository repository = new(factory);
        FileEntry inserted = await repository.UpsertAsync(rootId, Observation("notes.txt"));
        await SetCurrentContentAsync(factory, inserted);
        Assert.Equal(new[] { inserted.Id }, await FtsRowIdsAsync(factory, "stale"));

        FileEntry repeated = await repository.UpsertAsync(
            rootId,
            Observation("notes.txt", lastSeenAt: Timestamp.AddMinutes(1), generation: 2));

        Assert.Equal(inserted.Id, repeated.Id);
        Assert.Equal(inserted.Revision, repeated.Revision);
        Assert.Equal(2, repeated.LastSeenGeneration);
        Assert.Equal(new string('a', 64), repeated.Sha256);
        Assert.Equal(1, await ScalarAsync(factory, "SELECT count(*) FROM file_contents;"));
        Assert.Equal(new[] { inserted.Id }, await FtsRowIdsAsync(factory, "stale"));
        await AssertFtsIntegrityAsync(factory);
        long afterRepeatRevision = await ScalarAsync(
            factory,
            "SELECT index_revision FROM index_roots WHERE id = $id;",
            rootId);
        Assert.Equal(3, afterRepeatRevision);

        FileEntry changed = await repository.UpsertAsync(
            rootId,
            Observation("notes.txt", size: 18, modifiedAt: Timestamp.AddSeconds(1), generation: 3));

        Assert.Equal(inserted.Id, changed.Id);
        Assert.Equal(inserted.Revision + 1, changed.Revision);
        Assert.Null(changed.Sha256);
        Assert.Null(changed.LastIndexedAt);
        Assert.Equal(FileEntryExtractionStatus.Pending, changed.ExtractionStatus);
        Assert.Equal(FileEntryIndexingStatus.Pending, changed.IndexingStatus);
        Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM file_contents;"));
        Assert.Empty(await FtsRowIdsAsync(factory, "stale"));
        await AssertFtsIntegrityAsync(factory);
        Assert.Equal(
            afterRepeatRevision + 1,
            await ScalarAsync(factory, "SELECT index_revision FROM index_roots WHERE id = $id;", rootId));
    }

    [Theory]
    [InlineData(0, 17)]
    [InlineData(1, 18)]
    public async Task LowerGenerationObservationDoesNotTombstoneAFileSeenByTheCurrentScan(long generation, long size)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteFileEntryRepository entries = new(factory);
        SqliteScanRunRepository scans = new(factory);
        SqliteIndexRootRepository roots = new(factory);

        ScanRun first = await scans.StartAsync(rootId, ScanType.Initial, Timestamp);
        await scans.FinishAsync(first, ScanTerminalReason.Cancelled, Timestamp.AddMinutes(1));
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(rootId));
        ScanRepositoryProbe probe = new(scans)
        {
            Complete = async (evidence, time, token) =>
            {
                FileEntry updated = await entries.UpsertAsync(rootId,
                    Observation("seen.txt", size: size, lastSeenAt: time, generation: generation), token);
                await SetCurrentContentAsync(factory, updated);
                return await scans.CompleteAsync(evidence, time, token);
            },
        };
        TestClock clock = new(Timestamp.AddMinutes(2));
        TestReader reader = new(i => i == 0 ? Verified(root, "seen.txt", timestamp: Timestamp) : null);
        RootScanRunner runner = new(probe, new(new(roots, reader, clock, RootEnumerationLimits.MaximumDepth), entries, clock), clock);
        RootScanResult result = await runner.RunAsync(rootId, ScanType.Reconciliation, TestTimeout);

        Assert.Equal(ScanStatus.Completed, result.Finish.Status);
        FileEntry seen = Assert.IsType<FileEntry>(await entries.GetByPathAsync(rootId, "seen.txt"));
        Assert.False(seen.IsDeleted);
        Assert.Equal(result.Run.Generation, seen.LastSeenGeneration);
        Assert.Equal(size, seen.SizeBytes);
        Assert.Equal(new[] { seen.Id }, await FtsRowIdsAsync(factory, "indexed"));
    }

    [Fact]
    public async Task RenameRetainsIdInvalidatesContentAndConflictRollsBack()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteFileEntryRepository repository = new(factory);
        FileEntry original = await repository.UpsertAsync(rootId, Observation("old.txt"));
        FileEntry occupied = await repository.UpsertAsync(rootId, Observation("occupied.txt"));
        await SetCurrentContentAsync(factory, original);
        Assert.Equal(new[] { original.Id }, await FtsRowIdsAsync(factory, "stale"));

        FileEntry renamed = Assert.IsType<FileEntry>(
            await repository.RenameAsync(rootId, "old.txt", Observation("new.txt")));

        Assert.Equal(original.Id, renamed.Id);
        Assert.Equal(original.Revision + 1, renamed.Revision);
        Assert.Equal("new.txt", renamed.RelativePath);
        Assert.Null(renamed.Sha256);
        Assert.Null(await repository.GetByPathAsync(rootId, "old.txt"));
        Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM file_contents;"));
        Assert.Empty(await FtsRowIdsAsync(factory, "stale"));
        await AssertFtsIntegrityAsync(factory);

        await SetCurrentContentAsync(factory, renamed, "fresh text");
        Assert.Equal(new[] { renamed.Id }, await FtsRowIdsAsync(factory, "fresh"));
        await Assert.ThrowsAsync<SqliteException>(
            () => repository.RenameAsync(rootId, "new.txt", Observation("occupied.txt")));

        FileEntry unchanged = Assert.IsType<FileEntry>(await repository.GetByIdAsync(rootId, original.Id));
        Assert.Equal("new.txt", unchanged.RelativePath);
        Assert.Equal(renamed.Revision, unchanged.Revision);
        Assert.Equal(occupied.Id, Assert.IsType<FileEntry>(
            await repository.GetByPathAsync(rootId, "occupied.txt")).Id);
        Assert.Equal(new[] { renamed.Id }, await FtsRowIdsAsync(factory, "fresh"));
        await AssertFtsIntegrityAsync(factory);
    }

    [Fact]
    public async Task RenameRejectsPopulatedDirectoryWithoutChangingDescendantsOrContent()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteFileEntryRepository repository = new(factory);
        FileEntry folder = await repository.UpsertAsync(rootId, Observation("Project", IndexEntryType.Directory, size: 0));
        FileEntry child = await repository.UpsertAsync(rootId, Observation(@"Project\child.txt"));
        await SetCurrentContentAsync(factory, child);
        long rootRevision = await ScalarAsync(
            factory,
            "SELECT index_revision FROM index_roots WHERE id = $id;",
            rootId);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => repository.RenameAsync(
                rootId,
                "Project",
                Observation("Renamed", IndexEntryType.Directory, size: 0)));

        FileEntry unchangedFolder = Assert.IsType<FileEntry>(
            await repository.GetByPathAsync(rootId, "Project"));
        FileEntry unchangedChild = Assert.IsType<FileEntry>(
            await repository.GetByPathAsync(rootId, @"Project\child.txt"));
        Assert.Equal(folder.Id, unchangedFolder.Id);
        Assert.Equal(folder.Revision, unchangedFolder.Revision);
        Assert.Equal(child.Id, unchangedChild.Id);
        Assert.Equal(child.Revision, unchangedChild.Revision);
        Assert.Single(await repository.ListChildrenAsync(rootId, "Project", null, 10));
        Assert.Equal(1, await ScalarAsync(factory, "SELECT count(*) FROM file_contents;"));
        Assert.Equal(rootRevision, await ScalarAsync(
            factory,
            "SELECT index_revision FROM index_roots WHERE id = $id;",
            rootId));
    }

    [Fact]
    public async Task RenameAllowsDirectoryWhoseDescendantsAreAllTombstoned()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteFileEntryRepository repository = new(factory);
        FileEntry folder = await repository.UpsertAsync(rootId, Observation("Project", IndexEntryType.Directory, size: 0));
        await repository.UpsertAsync(rootId, Observation(@"Project\child.txt"));
        await repository.TombstoneAsync(rootId, @"Project\child.txt", Timestamp.AddMinutes(1));
        Assert.Empty(await repository.ListChildrenAsync(rootId, "Project", null, 10));

        FileEntry renamed = Assert.IsType<FileEntry>(
            await repository.RenameAsync(
                rootId,
                "Project",
                Observation("Renamed", IndexEntryType.Directory, size: 0)));

        Assert.Equal(folder.Id, renamed.Id);
        Assert.Equal("Renamed", renamed.RelativePath);
        Assert.Null(await repository.GetByPathAsync(rootId, "Project"));
        Assert.True(Assert.IsType<FileEntry>(
            await repository.GetByPathAsync(rootId, @"Project\child.txt")).IsDeleted);
    }

    [Fact]
    public async Task TombstonesAreIdempotentAndUpsertResurrectsStableEntry()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteFileEntryRepository repository = new(factory);
        FileEntry inserted = await repository.UpsertAsync(rootId, Observation("delete-me.txt"));
        await SetCurrentContentAsync(factory, inserted);
        Assert.Equal(new[] { inserted.Id }, await FtsRowIdsAsync(factory, "stale"));

        FileEntry tombstone = Assert.IsType<FileEntry>(
            await repository.TombstoneAsync(rootId, "delete-me.txt", Timestamp.AddMinutes(1)));
        Assert.Empty(await FtsRowIdsAsync(factory, "stale"));
        FileEntry repeatedTombstone = Assert.IsType<FileEntry>(
            await repository.TombstoneAsync(rootId, "delete-me.txt", Timestamp.AddMinutes(2)));

        Assert.True(tombstone.IsDeleted);
        Assert.Equal(Timestamp.AddMinutes(1), tombstone.DeletedAt);
        Assert.Equal(tombstone.Revision, repeatedTombstone.Revision);
        Assert.Empty(await repository.ListChildrenAsync(rootId, string.Empty, null, 10));
        Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM file_contents;"));
        await AssertFtsIntegrityAsync(factory);

        FileEntry resurrected = await repository.UpsertAsync(
            rootId,
            Observation("delete-me.txt", lastSeenAt: Timestamp.AddMinutes(3)));

        Assert.Equal(inserted.Id, resurrected.Id);
        Assert.Equal(tombstone.Revision + 1, resurrected.Revision);
        Assert.False(resurrected.IsDeleted);
        Assert.Null(resurrected.DeletedAt);
        Assert.Null(resurrected.Sha256);
        Assert.Empty(await FtsRowIdsAsync(factory, "stale"));
        await AssertFtsIntegrityAsync(factory);

        await SetCurrentContentAsync(factory, resurrected, "fresh text");
        Assert.Equal(new[] { resurrected.Id }, await FtsRowIdsAsync(factory, "fresh"));
        Assert.Empty(await FtsRowIdsAsync(factory, "stale"));
        await AssertFtsIntegrityAsync(factory);
    }

    [Fact]
    public async Task DirectoryQueriesReturnOnlyDirectChildrenInStableBoundedPages()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long firstRootId = await AddReadyRootAsync(factory);
        long secondRootId = await AddReadyRootAsync(factory, @"C:\Synthetic2", "Synthetic root 2");
        SqliteFileEntryRepository repository = new(factory);
        await repository.UpsertAsync(firstRootId, Observation("Project", IndexEntryType.Directory, size: 0));
        await repository.UpsertAsync(firstRootId, Observation(@"Project\README.md"));
        await repository.UpsertAsync(firstRootId, Observation(@"Project\Sub", IndexEntryType.Directory, size: 0));
        await repository.UpsertAsync(firstRootId, Observation(@"Project\Sub\deep.txt"));
        await repository.UpsertAsync(firstRootId, Observation("top.txt"));
        await repository.UpsertAsync(secondRootId, Observation("Project"));

        IReadOnlyList<FileEntry> firstPage = await repository.ListChildrenAsync(
            firstRootId, "project", afterRelativePath: null, limit: 1);
        IReadOnlyList<FileEntry> nextPage = await repository.ListChildrenAsync(
            firstRootId, "PROJECT", firstPage[0].RelativePath, limit: 10);
        IReadOnlyList<FileEntry> rootChildren = await repository.ListChildrenAsync(
            firstRootId, string.Empty, afterRelativePath: null, limit: 10);
        IReadOnlyList<FileEntry> otherRootChildren = await repository.ListChildrenAsync(
            secondRootId, string.Empty, afterRelativePath: null, limit: 10);

        Assert.Single(firstPage);
        Assert.Single(nextPage);
        Assert.All(firstPage.Concat(nextPage), entry => Assert.Equal("PROJECT", entry.ParentPathKey));
        Assert.Equal(2, rootChildren.Count);
        Assert.Equal(new[] { "Project" }, otherRootChildren.Select(entry => entry.Name));
        Assert.Equal(IndexEntryType.Directory, rootChildren.Single(entry => entry.Name == "Project").EntryType);

        await using SqliteConnectionLease planLease = await factory.OpenReaderAsync();
        await using SqliteCommand plan = planLease.Connection.CreateCommand();
        plan.CommandText =
            """
            EXPLAIN QUERY PLAN
            SELECT id FROM file_entries
            WHERE root_id = $root_id
              AND parent_path_key = $parent_path_key
              AND is_deleted = 0
              AND path_key > $after_path_key
            ORDER BY path_key
            LIMIT 10;
            """;
        plan.Parameters.AddWithValue("$root_id", firstRootId);
        plan.Parameters.AddWithValue("$parent_path_key", "PROJECT");
        plan.Parameters.AddWithValue("$after_path_key", "PROJECT\\README.MD");
        await using SqliteDataReader planReader = await plan.ExecuteReaderAsync();
        List<string> planDetails = [];
        while (await planReader.ReadAsync())
        {
            planDetails.Add(planReader.GetString(3));
        }

        Assert.Contains(planDetails, detail => detail.Contains("entries_by_parent_path_key", StringComparison.Ordinal));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => repository.ListChildrenAsync(firstRootId, string.Empty, null, 501));
    }

    [Fact]
    public async Task RootScopedLookupsAndMutationsNeverCrossOwnership()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long firstRootId = await AddReadyRootAsync(factory);
        long secondRootId = await AddReadyRootAsync(factory, @"C:\Synthetic2", "Synthetic root 2");
        SqliteFileEntryRepository repository = new(factory);
        FileEntry firstEntry = await repository.UpsertAsync(firstRootId, Observation("private.txt"));

        Assert.Null(await repository.GetByIdAsync(secondRootId, firstEntry.Id));
        Assert.Null(await repository.GetByPathAsync(secondRootId, "private.txt"));
        Assert.Null(await repository.RenameAsync(secondRootId, "private.txt", Observation("renamed.txt")));
        Assert.Null(await repository.TombstoneAsync(secondRootId, "private.txt", Timestamp));

        FileEntry secondEntry = await repository.UpsertAsync(secondRootId, Observation("private.txt"));
        Assert.NotEqual(firstEntry.Id, secondEntry.Id);
        Assert.Equal(firstRootId, Assert.IsType<FileEntry>(
            await repository.GetByIdAsync(firstRootId, firstEntry.Id)).RootId);
        Assert.Equal(secondRootId, Assert.IsType<FileEntry>(
            await repository.GetByIdAsync(secondRootId, secondEntry.Id)).RootId);
    }

    [Fact]
    public async Task NormalizedUnicodePathKeysEnforcePerRootUniqueness()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteFileEntryRepository repository = new(factory);

        FileEntry original = await repository.UpsertAsync(rootId, Observation("Résumé.txt"));
        FileEntry sameKey = await repository.UpsertAsync(rootId, Observation("résumé.txt"));

        Assert.Equal(original.Id, sameKey.Id);
        Assert.Equal(original.Revision + 1, sameKey.Revision);
        Assert.Equal(1, await ScalarAsync(factory, "SELECT count(*) FROM file_entries WHERE root_id = $id;", rootId));
        Assert.Equal(original.Id, Assert.IsType<FileEntry>(
            await repository.GetByPathAsync(rootId, "RÉSUMÉ.TXT")).Id);
    }

    [Fact]
    public async Task GuardedObservationsKeepTheFirstIdentityAndSpellingInAGeneration()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteIndexRootRepository roots = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        SqliteScanRunRepository scans = new(factory);
        ScanRun run = await scans.StartAsync(rootId, ScanType.Initial, Timestamp);
        ScanObservationContext context = new(run);
        FileEntryObservation first = Observation("Report.txt", generation: run.Generation);

        Assert.True(await entries.IsScanContextCurrentAsync(context));
        ScanObservationResult firstResult = await entries.UpsertFromScanAsync(context, first);
        Assert.Equal(ScanObservationOutcome.Applied, firstResult.Outcome);
        Assert.True(firstResult.FirstObservation);
        FileEntry inserted = Assert.IsType<FileEntry>(firstResult.Entry);
        Assert.Equal(inserted, await entries.GetByPathAsync(rootId, first.RelativePath));
        await SetCurrentContentAsync(factory, inserted);
        long revision = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(rootId)).IndexRevision;

        ScanObservationResult replay = await entries.UpsertFromScanAsync(context, first);
        Assert.Equal(ScanObservationOutcome.Applied, replay.Outcome);
        Assert.False(replay.FirstObservation);
        Assert.Equal(new ScanObservationResult(ScanObservationOutcome.Conflict),
            await entries.UpsertFromScanAsync(context, first with { RelativePath = "report.txt" }));
        FileEntryObservation replaced = first with { VolumeFileIdentity = "new-physical-id" };
        Assert.Equal(new ScanObservationResult(ScanObservationOutcome.Conflict), await entries.UpsertFromScanAsync(context, replaced));

        FileEntry unchanged = Assert.IsType<FileEntry>(await entries.GetByIdAsync(rootId, inserted.Id));
        Assert.Equal(first.RelativePath, unchanged.RelativePath);
        Assert.Equal(first.VolumeFileIdentity, unchanged.VolumeFileIdentity);
        Assert.Equal(inserted.Revision, unchanged.Revision);
        Assert.Equal(new string('a', 64), unchanged.Sha256);
        Assert.Equal(revision, (await roots.GetByIdAsync(rootId))?.IndexRevision);
        Assert.Equal(new ScanProgress(1, 1, 0), (await scans.GetLatestAsync(rootId))?.Progress);
        Assert.Equal(new[] { inserted.Id }, await FtsRowIdsAsync(factory, "stale"));

        await scans.FinishAsync(run, ScanTerminalReason.CoverageGaps, Timestamp.AddMinutes(1));
        ScanRun next = await scans.StartAsync(rootId, ScanType.Reconciliation, Timestamp.AddMinutes(2));
        Assert.Equal(ScanObservationOutcome.Applied, (await entries.UpsertFromScanAsync(new(next),
            replaced with { LastSeenGeneration = next.Generation })).Outcome);

        FileEntry updated = Assert.IsType<FileEntry>(await entries.GetByIdAsync(rootId, inserted.Id));
        Assert.Equal(replaced.VolumeFileIdentity, updated.VolumeFileIdentity);
        Assert.Equal(inserted.Revision + 1, updated.Revision);
        Assert.Equal(next.Generation, updated.LastSeenGeneration);
        Assert.Null(updated.Sha256);
        Assert.Empty(await FtsRowIdsAsync(factory, "stale"));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("paused")]
    [InlineData("policy")]
    [InlineData("forged-policy")]
    [InlineData("correlation")]
    [InlineData("finished")]
    [InlineData("cancelled")]
    [InlineData("another-root")]
    [InlineData("run-generation")]
    [InlineData("root-generation")]
    public async Task StaleScanContextDoesNotMutateMetadataOrRootRevision(string scenario)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteIndexRootRepository roots = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        SqliteScanRunRepository scans = new(factory);
        ScanRun run = await scans.StartAsync(rootId, ScanType.Initial, Timestamp);
        FileEntry existing = await entries.UpsertAsync(rootId, Observation("existing.txt", generation: 0));
        switch (scenario)
        {
            case "disabled":
                await roots.UpdateStateAsync(rootId, false, IndexRootStatus.Paused, Timestamp);
                break;
            case "paused":
                await roots.UpdateStateAsync(rootId, true, IndexRootStatus.Paused, Timestamp);
                break;
            case "policy":
            case "forged-policy":
                IndexRoot changed = await roots.ReplaceExclusionsAsync(rootId, run.ExpectedPolicyRevision, [new("elsewhere", true)], Timestamp);
                if (scenario == "forged-policy")
                {
                    run = run with { ExpectedPolicyRevision = changed.PolicyRevision };
                }

                break;
            case "correlation":
                run = run with { CorrelationId = Guid.NewGuid() };
                break;
            case "finished":
            case "cancelled":
                await scans.FinishAsync(run, scenario == "finished" ? ScanTerminalReason.CoverageGaps : ScanTerminalReason.Cancelled,
                    Timestamp);
                await scans.StartAsync(rootId, ScanType.Reconciliation, Timestamp.AddSeconds(1));
                break;
            case "another-root":
                long otherRoot = await AddReadyRootAsync(factory, @"C:\Synthetic2", "Synthetic root 2");
                ScanRun other = await scans.StartAsync(otherRoot, ScanType.Initial, Timestamp);
                run = run with { Id = other.Id };
                break;
            case "run-generation":
            case "root-generation":
                await using (SqliteConnectionLease lease = await factory.OpenWriterAsync())
                await using (SqliteCommand command = lease.Connection.CreateCommand())
                {
                    command.CommandText = "UPDATE index_roots SET scan_generation = scan_generation + 1 WHERE id = $id;";
                    command.Parameters.AddWithValue("$id", rootId);
                    await command.ExecuteNonQueryAsync();
                }

                if (scenario == "run-generation")
                {
                    run = run with { Generation = run.Generation + 1 };
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        ScanObservationContext stale = new(run);
        IndexRoot before = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(rootId));
        Assert.False(await entries.IsScanContextCurrentAsync(stale));
        Assert.Equal(new ScanObservationResult(ScanObservationOutcome.Stale),
            await entries.UpsertFromScanAsync(stale, Observation("existing.txt", size: 50, generation: run.Generation)));
        Assert.Equal(existing, await entries.GetByIdAsync(rootId, existing.Id));
        Assert.Equal(before.IndexRevision, (await roots.GetByIdAsync(rootId))?.IndexRevision);
    }

    [Theory]
    [InlineData(true, IndexRootStatus.Paused)]
    [InlineData(false, IndexRootStatus.Paused)]
    [InlineData(true, IndexRootStatus.Ready)]
    public async Task ResumingARootCannotReenterScanningOrResurrectAnOldContext(bool enabled, IndexRootStatus status)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteIndexRootRepository roots = new(factory);
        SqliteScanRunRepository scans = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        ScanRun run = await scans.StartAsync(rootId, ScanType.Initial, Timestamp);
        ScanObservationContext context = new(run);
        await roots.UpdateStateAsync(rootId, enabled, status, Timestamp);
        IndexRoot resumed = Assert.IsType<IndexRoot>(await roots.UpdateStateAsync(rootId, true, IndexRootStatus.Ready, Timestamp));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => roots.UpdateStateAsync(rootId, true, IndexRootStatus.Scanning, Timestamp.AddSeconds(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => scans.StartAsync(rootId, ScanType.Manual, Timestamp));
        Assert.False(await entries.IsScanContextCurrentAsync(context));
        Assert.Equal(resumed, await roots.GetByIdAsync(rootId));
        Assert.Equal(ScanStatus.Running, (await scans.GetLatestAsync(rootId))?.Status);

        Assert.True(await scans.RecoverInterruptedAsync(rootId, Timestamp));
        ScanRun next = await scans.StartAsync(rootId, ScanType.Manual, Timestamp.AddSeconds(1));
        Assert.Equal(run.Generation + 1, next.Generation);
        Assert.True(await entries.IsScanContextCurrentAsync(new(next)));
        Assert.False(await entries.IsScanContextCurrentAsync(context));
    }

    [Fact]
    public async Task HashCommitPreservesTheCurrentRevisionContentAndFts()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteIndexRootRepository roots = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        ScanRun run = await new SqliteScanRunRepository(factory).StartAsync(rootId, ScanType.Initial, Timestamp);
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(rootId));
        ScanObservationContext context = new(run);
        FileEntryObservation observation = Observation("current.txt", generation: run.Generation) with
        {
            NtfsChangeTimeTicks = Timestamp.UtcDateTime.ToFileTimeUtc(),
        };
        FileEntry file = Assert.IsType<FileEntry>((await entries.UpsertFromScanAsync(context, observation)).Entry);
        await SetCurrentContentAsync(factory, file, seedHash: false);
        FileEntry before = Assert.IsType<FileEntry>(await entries.GetByIdAsync(rootId, file.Id));
        long revision = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(rootId)).IndexRevision;
        string digest = new('b', 64);
        string identity = Assert.IsType<string>(before.VolumeFileIdentity);

        Assert.Equal(HashCommitOutcome.Committed,
            await entries.TryCommitHashAsync(context, before.Id, before.Revision, identity, digest));
        Assert.Equal(HashCommitOutcome.Unchanged,
            await entries.TryCommitHashAsync(context, before.Id, before.Revision, identity, digest));
        Assert.Equal(HashCommitOutcome.FileStale,
            await entries.TryCommitHashAsync(context, before.Id, before.Revision, identity, new string('c', 64)));
        Assert.Equal(before with { Sha256 = digest }, await entries.GetByIdAsync(rootId, before.Id));
        Assert.Equal(revision + 1, (await roots.GetByIdAsync(rootId))?.IndexRevision);
        Assert.Equal(1, await ScalarAsync(factory,
            "SELECT count(*) FROM file_contents WHERE file_revision = 1 AND extracted_text = 'stale indexed content' AND extractor = 'synthetic';"));
        Assert.Equal(new[] { file.Id }, await FtsRowIdsAsync(factory, "stale"));
        await AssertFtsIntegrityAsync(factory);
    }

    [Fact]
    public async Task HashCommitRejectsStaleFilesScanAndPolicyWithoutMutatingRows()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        long foreignRootId = await AddReadyRootAsync(factory, @"C:\Synthetic2", "Synthetic root 2");
        SqliteIndexRootRepository roots = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        SqliteScanRunRepository scans = new(factory);
        ScanRun run = await scans.StartAsync(rootId, ScanType.Initial, Timestamp);
        ScanObservationContext context = new(run);
        long changeTime = Timestamp.UtcDateTime.ToFileTimeUtc();
        FileEntryObservation observation = Observation("changed.txt", generation: run.Generation) with { NtfsChangeTimeTicks = changeTime };
        FileEntry original = Assert.IsType<FileEntry>((await entries.UpsertFromScanAsync(context, observation)).Entry);
        string digest = new('a', 64);
        string identity = Assert.IsType<string>(original.VolumeFileIdentity);
        Assert.Equal(HashCommitOutcome.Committed,
            await entries.TryCommitHashAsync(context, original.Id, original.Revision, identity, digest));
        FileEntry changed = Assert.IsType<FileEntry>((await entries.UpsertFromScanAsync(context,
            observation with { NtfsChangeTimeTicks = changeTime + 1 })).Entry);
        Assert.Equal(changeTime + 1, changed.NtfsChangeTimeTicks);
        Assert.Equal(original.Revision + 1, changed.Revision);
        Assert.Null(changed.Sha256);

        FileEntry folder = await entries.UpsertAsync(rootId, Observation("folder", IndexEntryType.Directory, size: 0));
        FileEntry unseen = await entries.UpsertAsync(rootId, observation with { RelativePath = "unseen.txt", LastSeenGeneration = 0 });
        FileEntry foreign = await entries.UpsertAsync(foreignRootId, observation with { RelativePath = "foreign.txt" });
        FileEntry gone = await entries.UpsertAsync(rootId, observation with { RelativePath = "gone.txt" });
        FileEntry unverified = await entries.UpsertAsync(rootId, Observation("unverified.txt", generation: run.Generation));
        FileEntry tombstone = Assert.IsType<FileEntry>(await entries.TombstoneAsync(rootId, gone.RelativePath, Timestamp));
        long revision = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(rootId)).IndexRevision;

        foreach (FileEntry stale in new[] { original, folder, unseen, foreign, tombstone, unverified })
        {
            Assert.Equal(HashCommitOutcome.FileStale,
                await entries.TryCommitHashAsync(context, stale.Id, stale.Revision, identity, digest));
        }

        Assert.Equal(HashCommitOutcome.FileStale,
            await entries.TryCommitHashAsync(context, changed.Id, changed.Revision, "different-identity", digest));
        Assert.Equal(HashCommitOutcome.ScanStale, await entries.TryCommitHashAsync(
            new(run with { ExpectedPolicyRevision = run.ExpectedPolicyRevision + 1 }), changed.Id, changed.Revision, identity, digest));
        await InsertRawExclusionAsync(factory, rootId, changed.RelativePath, recursive: false);
        Assert.Equal(HashEligibility.Excluded, await entries.CheckHashEligibilityAsync(context, changed.Id, changed.Revision, identity));
        Assert.Equal(HashCommitOutcome.Excluded,
            await entries.TryCommitHashAsync(context, changed.Id, changed.Revision, identity, digest));
        Assert.Equal(changed, await entries.GetByIdAsync(rootId, changed.Id));
        Assert.Equal(revision, (await roots.GetByIdAsync(rootId))?.IndexRevision);
        Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM file_entries WHERE sha256 IS NOT NULL;"));

        await scans.FinishAsync(run, ScanTerminalReason.CoverageGaps, Timestamp.AddSeconds(1));
        Assert.Equal(HashCommitOutcome.ScanStale,
            await entries.TryCommitHashAsync(context, changed.Id, changed.Revision, identity, digest));
    }

    [Theory]
    [InlineData("cache", true, "cache", IndexEntryType.Directory, true)]
    [InlineData("cache", true, "cache-old", IndexEntryType.File, false)]
    [InlineData("cache", true, "cache]", IndexEntryType.File, false)]
    [InlineData("cache", true, "cache]x", IndexEntryType.File, false)]
    [InlineData("cache", true, "cache[x", IndexEntryType.File, false)]
    [InlineData("cache", true, "cache_x", IndexEntryType.File, false)]
    [InlineData("cache", true, @"CACHE\x", IndexEntryType.File, true)]
    [InlineData("cache", true, @"cache\]\y", IndexEntryType.File, true)]
    [InlineData("ca%_che", true, @"ca%_che\file", IndexEntryType.File, true)]
    [InlineData("ca%_che", true, @"caXXche\file", IndexEntryType.File, false)]
    [InlineData("\u00C4", true, "\u00E4\\x", IndexEntryType.File, true)]
    [InlineData("\U0001F680", true, "\U0001F680\\x", IndexEntryType.File, true)]
    [InlineData("caf\u00E9", true, "cafe\u0301\\x", IndexEntryType.File, false)]
    [InlineData("cache", false, "CACHE", IndexEntryType.Directory, true)]
    [InlineData("cache", false, @"cache\x", IndexEntryType.File, false)]
    [InlineData("file", false, "FILE", IndexEntryType.File, true)]
    public async Task ExclusionMatchingAgreesAcrossRuleEditsAndScanGuards(
        string rulePath, bool recursive, string path, IndexEntryType type, bool matches)
    {
        RootExclusionRules rules = new([new(rulePath, recursive)]);
        Assert.Equal(matches, rules.MatchKey(IndexEntryPath.NormalizeKey(path)) != ExclusionMatch.None);

        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteIndexRootRepository roots = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        ScanRun run = await new SqliteScanRunRepository(factory).StartAsync(rootId, ScanType.Initial, Timestamp);
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(rootId));
        ScanObservationContext context = new(run);
        bool file = type == IndexEntryType.File;
        FileEntryObservation observation = Observation(path, type, size: file ? 1 : 0, generation: run.Generation) with
        {
            NtfsChangeTimeTicks = file ? Timestamp.UtcDateTime.ToFileTimeUtc() : null,
        };
        FileEntry entry = Assert.IsType<FileEntry>((await entries.UpsertFromScanAsync(context, observation)).Entry);
        string identity = Assert.IsType<string>(entry.VolumeFileIdentity);
        await InsertRawExclusionAsync(factory, rootId, rulePath, recursive);

        Assert.Equal(matches ? ScanObservationOutcome.Excluded : ScanObservationOutcome.Applied,
            (await entries.UpsertFromScanAsync(context, observation)).Outcome);
        if (file)
        {
            Assert.Equal(matches ? HashEligibility.Excluded : HashEligibility.Eligible,
                await entries.CheckHashEligibilityAsync(context, entry.Id, entry.Revision, identity));
            Assert.Equal(matches ? HashCommitOutcome.Excluded : HashCommitOutcome.Committed,
                await entries.TryCommitHashAsync(context, entry.Id, entry.Revision, identity, new string('b', 64)));
        }

        string parent = path.Contains('\\') ? path[..path.LastIndexOf('\\')] : "";
        Assert.Equal(matches ? 0 : 1, (await entries.ListChildrenAsync(rootId, parent, null, 10)).Count);
        await DeleteRawExclusionsAsync(factory, rootId);
        await roots.ReplaceExclusionsAsync(rootId, root.PolicyRevision, [new(rulePath, recursive)], Timestamp);
        FileEntry tagged = Assert.IsType<FileEntry>(await entries.GetByIdAsync(rootId, entry.Id));
        Assert.Equal(matches ? FileEntryIndexingStatus.Excluded : FileEntryIndexingStatus.Pending, tagged.IndexingStatus);
        Assert.Equal(matches || !file ? null : new string('b', 64), tagged.Sha256);
    }

    [Fact]
    public async Task PagesBelowAnExactExcludedDirectoryAndRejectsRenamingItsPopulatedAncestor()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteIndexRootRepository roots = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        const string parent = @"a\exact";
        FileEntry ancestor = await entries.UpsertAsync(rootId, Observation("a", IndexEntryType.Directory, size: 0));
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(rootId));
        await roots.ReplaceExclusionsAsync(rootId, root.PolicyRevision, [new(parent, false)], Timestamp);
        FileEntry[] children = [
            await entries.UpsertAsync(rootId, Observation(@"a\exact\f1")),
            await entries.UpsertAsync(rootId, Observation(@"a\exact\f2")),
            await entries.UpsertAsync(rootId, Observation(@"a\exact\f3")),
        ];
        Assert.Null(await entries.GetByPathAsync(rootId, parent));

        string? afterPath = null;
        foreach (FileEntry child in children)
        {
            Assert.Equal(child, Assert.Single(await entries.ListChildrenAsync(rootId, parent, afterPath, limit: 1)));
            afterPath = child.RelativePath;
        }

        Assert.Empty(await entries.ListChildrenAsync(rootId, parent, afterPath, limit: 1));
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => entries.RenameAsync(rootId, ancestor.RelativePath, Observation("b", IndexEntryType.Directory, size: 0)));
        Assert.Equal("Renaming a populated directory is not supported.", error.Message);
        Assert.Equal(ancestor, await entries.GetByPathAsync(rootId, ancestor.RelativePath));
        Assert.Null(await entries.GetByPathAsync(rootId, "b"));
        Assert.Equal(children, await entries.ListChildrenAsync(rootId, parent, null, limit: 10));
    }

    [Fact]
    public async Task NonScanMetadataWritesCannotMakeExcludedRowsEligible()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteIndexRootRepository roots = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        FileEntry original = await entries.UpsertAsync(rootId, Observation("input.txt"));
        await SetCurrentContentAsync(factory, original);
        FileEntry deleted = await entries.UpsertAsync(rootId, Observation(@"cache\deleted.txt"));
        await entries.TombstoneAsync(rootId, deleted.RelativePath, Timestamp);
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(rootId));
        await roots.ReplaceExclusionsAsync(rootId, root.PolicyRevision, [new("blocked.txt", false), new("cache", true)], Timestamp);

        await Assert.ThrowsAsync<IndexEntryExcludedException>(() => entries.UpsertAsync(rootId, Observation("blocked.txt")));
        await Assert.ThrowsAsync<IndexEntryExcludedException>(() => entries.UpsertAsync(rootId, Observation(@"cache\new.txt")));
        await HiddenAsync(await entries.RenameAsync(rootId, original.RelativePath, Observation("blocked.txt")), original.Id);
        await HiddenAsync(await entries.UpsertAsync(rootId, Observation("BLOCKED.txt", size: 19)), original.Id);
        await HiddenAsync(await entries.RenameAsync(rootId, "blocked.txt", Observation(@"cache\moved.txt")), original.Id);
        await HiddenAsync(await entries.UpsertAsync(rootId, Observation(deleted.RelativePath)), deleted.Id);

        FileEntry visible = Assert.IsType<FileEntry>(
            await entries.RenameAsync(rootId, @"cache\moved.txt", Observation("eligible.txt")));
        Assert.Equal(original.Id, visible.Id);
        Assert.Equal(FileEntryIndexingStatus.Pending, visible.IndexingStatus);
        Assert.Null(visible.Sha256);
        Assert.Equal(visible, Assert.Single(await entries.ListChildrenAsync(rootId, "", null, 10)));
        Assert.Empty(await FtsRowIdsAsync(factory, "stale"));
        await AssertFtsIntegrityAsync(factory);

        async Task HiddenAsync(FileEntry? entry, long id)
        {
            FileEntry hidden = Assert.IsType<FileEntry>(entry);
            Assert.Equal(id, hidden.Id);
            Assert.False(hidden.IsDeleted);
            Assert.Equal(FileEntryIndexingStatus.Excluded, hidden.IndexingStatus);
            Assert.Null(hidden.Sha256);
            Assert.Null(hidden.LastIndexedAt);
            Assert.Empty(await entries.ListChildrenAsync(rootId, "", null, 10));
            Assert.Empty(await entries.ListChildrenAsync(rootId, "cache", null, 10));
            Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM file_contents;"));
        }
    }

    internal static async Task InsertRawExclusionAsync(
        SqliteConnectionFactory factory, long rootId, string path, bool recursive)
    {
        await using SqliteConnectionLease lease = await factory.OpenWriterAsync();
        await using SqliteCommand command = lease.Connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO excluded_paths (root_id, relative_path, path_key, recursive, created_at)
            VALUES ($root_id, $path, $key, $recursive, $timestamp);
            """;
        command.Parameters.AddWithValue("$root_id", rootId);
        command.Parameters.AddWithValue("$path", IndexEntryPath.Normalize(path));
        command.Parameters.AddWithValue("$key", IndexEntryPath.NormalizeKey(path));
        command.Parameters.AddWithValue("$recursive", recursive ? 1 : 0);
        command.Parameters.AddWithValue("$timestamp", UtcTimestamp.Format(Timestamp));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DeleteRawExclusionsAsync(SqliteConnectionFactory factory, long rootId)
    {
        await using SqliteConnectionLease lease = await factory.OpenWriterAsync();
        await using SqliteCommand command = lease.Connection.CreateCommand();
        command.CommandText = "DELETE FROM excluded_paths WHERE root_id = $id;";
        command.Parameters.AddWithValue("$id", rootId);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task InvalidPathsAndCanceledWritesDoNotPersistEntries()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteFileEntryRepository repository = new(factory);

        foreach (string invalidPath in new[] { @"..\escape.txt", @"C:\absolute.txt", @"\rooted.txt", @"a\\b.txt", "\ud800.txt" })
        {
            await Assert.ThrowsAsync<FormatException>(
                () => repository.UpsertAsync(rootId, Observation(invalidPath)));
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => repository.UpsertAsync(rootId, Observation("bad-directory", IndexEntryType.Directory, size: 1)));

        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => repository.UpsertAsync(rootId, Observation("cancelled.txt"), cancellation.Token));

        Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM file_entries;"));
    }

    [Fact]
    public async Task ChildPagesHideUnavailableRootsButRawLookupsStillFindTheirRows()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        long rootId = await AddReadyRootAsync(factory);
        SqliteFileEntryRepository entries = new(factory);
        FileEntry entry = await entries.UpsertAsync(rootId, Observation("child.txt"));
        foreach (bool enabled in new[] { false, true })
        {
            foreach (IndexRootStatus status in Enum.GetValues<IndexRootStatus>())
            {
                await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
                await using (SqliteCommand update = writer.Connection.CreateCommand())
                {
                    update.CommandText = "UPDATE index_roots SET enabled = $enabled, status = $status WHERE id = $id;";
                    update.Parameters.AddWithValue("$enabled", enabled);
                    update.Parameters.AddWithValue("$id", rootId);
                    update.Parameters.AddWithValue("$status", status == IndexRootStatus.AccessDenied
                        ? "access_denied" : status.ToString().ToLowerInvariant());
                    await update.ExecuteNonQueryAsync();
                }

                bool readable = enabled && status is IndexRootStatus.Pending or IndexRootStatus.Scanning
                    or IndexRootStatus.Ready or IndexRootStatus.Paused;
                Assert.Equal(readable ? new[] { entry.Id } : [],
                    (await entries.ListChildrenAsync(rootId, "", null, 10)).Select(row => row.Id));
                Assert.NotNull(await entries.GetByIdAsync(rootId, entry.Id));
            }
        }
    }

    [Fact]
    public async Task RetentionSeeksOldestTombstonesAndResumesAfterReopen()
    {
        using TemporaryDirectory directory = new();
        long rootId;
        FileEntry revived;
        FileEntry young;
        DateTimeOffset now = Timestamp.AddDays(7);
        using (SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path))
        {
            rootId = await AddReadyRootAsync(factory);
            SqliteFileEntryRepository entries = new(factory);
            young = await entries.UpsertAsync(rootId, Observation("young.txt"));
            await entries.TombstoneAsync(rootId, young.RelativePath, Timestamp.AddMilliseconds(1));
            revived = await entries.UpsertAsync(rootId, Observation("revived.txt"));
            await entries.TombstoneAsync(rootId, revived.RelativePath, Timestamp);
            await entries.UpsertAsync(rootId, Observation(revived.RelativePath));

            await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
            await using (SqliteCommand seed = writer.Connection.CreateCommand())
            {
                seed.CommandText =
                    """
                    WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i < 257)
                    INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension,
                        entry_type, created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status,
                        is_deleted, deleted_at)
                    SELECT $root, 'old' || i, 'OLD' || i, '', 'old' || i, '', 'file', $time, $time, $time,
                        'pending', 'pending', 1, $time FROM n;
                    """;
                seed.Parameters.AddWithValue("$root", rootId);
                seed.Parameters.AddWithValue("$time", UtcTimestamp.Format(Timestamp));
                await seed.ExecuteNonQueryAsync();
                seed.CommandText =
                    """
                    INSERT INTO index_jobs (file_id, root_id, job_type, dedupe_key, status, created_at, completed_at,
                        next_attempt_at, expected_file_revision, expected_policy_revision)
                    SELECT id, root_id, 'extract', 'old-test', 'failed', $time, $time, $time, revision, 1
                    FROM file_entries WHERE root_id = $root AND path_key = 'OLD1';
                    """;
                await seed.ExecuteNonQueryAsync();
                seed.CommandText = "EXPLAIN QUERY PLAN " + SqliteFileEntryRepository.ExpiredTombstoneJobCandidates;
                seed.Parameters.AddWithValue("$cutoff", UtcTimestamp.Format(Timestamp));
                seed.Parameters.AddWithValue("$limit", SqliteFileEntryRepository.TombstoneBatchSize);
                await using SqliteDataReader reader = await seed.ExecuteReaderAsync();
                List<string> plan = [];
                while (await reader.ReadAsync())
                {
                    plan.Add(reader.GetString(3));
                }

                Assert.Contains(plan, step => step.Contains("entries_by_tombstone_age", StringComparison.Ordinal));
                Assert.Contains(plan, step => step.StartsWith("SEARCH ", StringComparison.Ordinal)
                    && step.Contains("jobs_by_file", StringComparison.Ordinal));
            }

            Assert.Equal(255, await entries.PurgeExpiredTombstonesAsync(now, default));
            Assert.Null(await entries.GetByPathAsync(rootId, "old1"));
            Assert.NotNull(await entries.GetByPathAsync(rootId, "old256"));
            Assert.NotNull(await entries.GetByPathAsync(rootId, "old257"));
            Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM index_jobs;"));
        }

        using SqliteConnectionFactory reopened = await CreateMigratedFactoryAsync(directory.Path);
        SqliteFileEntryRepository repository = new(reopened);
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repository.PurgeExpiredTombstonesAsync(now, cancelled.Token));
        FileEntry last = Assert.IsType<FileEntry>(await repository.GetByPathAsync(rootId, "old257"));
        Assert.Equal(2, await repository.PurgeExpiredTombstonesAsync(now, default));
        Assert.Equal(0, await repository.PurgeExpiredTombstonesAsync(now, default));
        Assert.True((await repository.UpsertAsync(rootId, Observation(last.RelativePath))).Id > last.Id);
        Assert.False((await repository.GetByIdAsync(rootId, revived.Id))?.IsDeleted);
        Assert.True((await repository.GetByIdAsync(rootId, young.Id))?.IsDeleted);
        Assert.Equal(0, await ScalarAsync(reopened, "SELECT count(*) FROM pragma_foreign_key_check;"));
        await AssertFtsIntegrityAsync(reopened);
    }

    [Fact]
    public async Task RetentionDrainsFileJobHistoryBeforeDeletingItsTombstone()
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        SqliteFileEntryRepository entries = new(db.Factory);
        const string historyCount = "SELECT count(*) FROM index_jobs WHERE root_id = 1 AND file_id = 1;";
        await db.ExecuteAsync(
            """
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i < 258)
            INSERT INTO index_jobs (file_id, root_id, job_type, dedupe_key, status, created_at, completed_at,
                next_attempt_at, expected_file_revision, expected_policy_revision)
            SELECT 1, 1, 'extract', 'history-' || i, 'failed', $time, $time, $time, 1, 1 FROM n
            UNION ALL
            SELECT 2, 2, 'extract', 'unrelated-file', 'failed', $time, $time, $time, 1, 1
            UNION ALL
            SELECT NULL, 1, 'reconcile', 'root-reconcile', 'queued', $time, NULL, $time, NULL, 1;
            """, ("$time", UtcTimestamp.Format(Timestamp)));
        await entries.TombstoneAsync(1, "one.txt", Timestamp);
        DateTimeOffset now = Timestamp.AddDays(7);

        Assert.Equal(0, await entries.PurgeExpiredTombstonesAsync(now, default));
        Assert.Equal(2, await db.ScalarAsync(historyCount));
        Assert.True((await entries.GetByIdAsync(1, 1))?.IsDeleted);

        await db.ReopenAsync();
        entries = new(db.Factory);
        await db.ExecuteAsync(
            """
            CREATE TRIGGER lfi_test_reject_tombstone_purge BEFORE DELETE ON file_entries
            WHEN OLD.id = 1 BEGIN SELECT RAISE(ABORT, 'synthetic purge failure'); END;
            """);
        await Assert.ThrowsAsync<SqliteException>(() => entries.PurgeExpiredTombstonesAsync(now, default));
        Assert.Equal(2, await db.ScalarAsync(historyCount));
        await db.ExecuteAsync("DROP TRIGGER lfi_test_reject_tombstone_purge;");

        Assert.Equal(1, await entries.PurgeExpiredTombstonesAsync(now, default));
        Assert.Null(await entries.GetByIdAsync(1, 1));
        Assert.Equal(0, await db.ScalarAsync(historyCount));
        Assert.Equal(2, await db.ScalarAsync("SELECT count(*) FROM index_jobs;"));
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM pragma_foreign_key_check;"));
    }

    private static FileEntryObservation Observation(
        string path,
        IndexEntryType type = IndexEntryType.File,
        long size = 17,
        DateTimeOffset? modifiedAt = null,
        DateTimeOffset? lastSeenAt = null,
        long generation = 1)
    {
        return new(
            path,
            type,
            size,
            Timestamp,
            modifiedAt ?? Timestamp,
            lastSeenAt ?? Timestamp,
            "synthetic-file-id",
            generation);
    }

    private static async Task<long> AddReadyRootAsync(
        SqliteConnectionFactory factory,
        string path = @"C:\Synthetic",
        string displayName = "Synthetic root")
    {
        SqliteIndexRootRepository roots = new(factory);
        IndexRoot root = await roots.AddAsync(new(
            path,
            displayName,
            $"volume-{displayName}",
            $"directory-{displayName}",
            Timestamp));
        await roots.UpdateStateAsync(root.Id, enabled: true, IndexRootStatus.Ready, Timestamp.AddSeconds(1));
        return root.Id;
    }

    internal static async Task SetCurrentContentAsync(
        SqliteConnectionFactory factory,
        FileEntry entry,
        string text = "stale indexed content",
        bool seedHash = true)
    {
        await using SqliteConnectionLease lease = await factory.OpenWriterAsync();
        await using SqliteTransaction transaction = lease.Connection.BeginTransaction(deferred: false);
        await using SqliteCommand update = lease.Connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            """
            UPDATE file_entries
            SET sha256 = $sha256, last_indexed_at = $indexed_at,
                extraction_status = 'extracted', indexing_status = 'indexed'
            WHERE root_id = $root_id AND id = $id AND revision = $revision;
            """;
        update.Parameters.AddWithValue("$sha256", seedHash ? new string('a', 64) : DBNull.Value);
        update.Parameters.AddWithValue("$indexed_at", UtcTimestamp.Format(Timestamp));
        update.Parameters.AddWithValue("$root_id", entry.RootId);
        update.Parameters.AddWithValue("$id", entry.Id);
        update.Parameters.AddWithValue("$revision", entry.Revision);
        Assert.Equal(1, await update.ExecuteNonQueryAsync());

        await using SqliteCommand insert = lease.Connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            """
            INSERT INTO file_contents (file_id, file_revision, extracted_text, extractor, extractor_version,
                                       extracted_at, content_length)
            VALUES ($file_id, $revision, $text, 'synthetic', '1', $extracted_at, $length);
            """;
        insert.Parameters.AddWithValue("$file_id", entry.Id);
        insert.Parameters.AddWithValue("$revision", entry.Revision);
        insert.Parameters.AddWithValue("$text", text);
        insert.Parameters.AddWithValue("$extracted_at", UtcTimestamp.Format(Timestamp));
        insert.Parameters.AddWithValue("$length", text.Length);
        await insert.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    private static async Task<SqliteConnectionFactory> CreateMigratedFactoryAsync(string path)
    {
        SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        return factory;
    }

    private static async Task<long> ScalarAsync(
        SqliteConnectionFactory factory,
        string sql,
        long? value = null)
    {
        await using SqliteConnectionLease lease = await factory.OpenReaderAsync();
        await using SqliteCommand command = lease.Connection.CreateCommand();
        command.CommandText = sql;
        if (value is not null)
        {
            command.Parameters.AddWithValue("$id", value.Value);
        }

        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Path = System.IO.Path.Combine(localData, $"lfi-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}
