using System.Globalization;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.FtsAssertions;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class SqliteIndexRootRepositoryTests
{
    private const string FixtureProfileId = "33333333-3333-4333-8333-333333333333";
    private const string FixtureSessionId = "synthetic-session";
    private const string RootSequenceSql = "SELECT seq FROM sqlite_sequence WHERE name = 'index_roots';";
    private const string RootUpdatedAtSql = "SELECT updated_at FROM index_roots WHERE id = $id;";
    private const string FtsCountSql = "SELECT count(*) FROM file_contents_fts WHERE file_contents_fts MATCH $term;";
    private const string AttachedAuditCountSql = "SELECT count(*) FROM audit_events WHERE id = $id AND root_id = $root_id;";
    private const string DetachedAuditCountSql = "SELECT count(*) FROM audit_events WHERE id = $id AND root_id IS NULL;";

    [Fact]
    public async Task StartsEmptyAndAddIsIdempotentForUnicodeNormalizedPath()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        Assert.Empty(await repository.ListAsync());

        DateTimeOffset createdAt = DateTimeOffset.Parse(
            "2026-01-01T03:04:05.678+03:00",
            CultureInfo.InvariantCulture);
        IndexRoot first = await repository.AddAsync(new(
            @"C:\Synthetic\Résumé\",
            "Synthetic root",
            "volume-1",
            "directory-1",
            createdAt));
        IndexRoot second = await repository.AddAsync(new(
            @"c:\sYNTHETIC\rÉSUMÉ",
            "Ignored on idempotent insert",
            "volume-1",
            "directory-1",
            createdAt.AddDays(1)));

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(@"C:\Synthetic\Résumé", first.Path);
        Assert.Equal(@"C:\SYNTHETIC\RÉSUMÉ", first.PathKey);
        Assert.Equal("Synthetic root", second.DisplayName);
        Assert.False(first.Enabled);
        Assert.Equal(IndexRootStatus.Pending, first.Status);
        Assert.Equal(1, first.PolicyRevision);
        Assert.Equal(0, first.IndexRevision);
        Assert.Equal(DateTimeOffset.Parse("2026-01-01T00:04:05.678Z", CultureInfo.InvariantCulture), first.CreatedAt);
        Assert.Equal(first.CreatedAt, first.UpdatedAt);
        Assert.Single(await repository.ListAsync());

        IndexRoot[] concurrentAdds = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(_ => repository.AddAsync(new(
                @"C:\SYNTHETIC\RÉSUMÉ",
                "Another spelling",
                "volume-1",
                "directory-1",
                createdAt.AddDays(2)))));
        Assert.All(concurrentAdds, root => Assert.Equal(first.Id, root.Id));
        Assert.Single(await repository.ListAsync());
    }

    [Fact]
    public async Task UnreadableRootPolicyDoesNotStartEnumeration()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot root = await repository.AddAsync(CreateRegistration());
        await repository.UpdateStateAsync(root.Id, enabled: true, IndexRootStatus.Ready, root.CreatedAt);
        await ExecuteWriterAsync(factory, "UPDATE index_roots SET created_at = $timestamp WHERE id = $id;",
            ("$timestamp", "2026-02-31T00:00:00.000Z"), ("$id", root.Id));

        RootTreeEnumerator enumerator = new(repository, new UnexpectedTreeReader());
        RootEnumerationResult result = Assert.Single(await enumerator.EnumerateSelectedAsync(
            [root.Id], static (_, _, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(10)));

        Assert.Equal(RootEnumerationFailure.PolicyReadFailed, result.Failure);
        ScanTerminalReason reason = Assert.IsType<ScanTerminalReason>(result.ToTerminalReason());
        Assert.Equal(ScanStatus.Incomplete, ScanDiagnostics.Describe(reason).Status);
        Assert.Equal("policy_read_failed", ScanDiagnostics.Describe(reason).Code);
    }

    [Fact]
    public async Task ReplacesExclusionsAtomicallyAndPersistsTheNormalizedPolicy()
    {
        using TemporaryDirectory directory = new();
        IndexRoot updated;
        IndexRoot other;
        using (SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path))
        {
            SqliteIndexRootRepository roots = new(factory);
            SqliteFileEntryRepository entries = new(factory);
            IndexRoot root = await roots.AddAsync(CreateRegistration());
            root = Assert.IsType<IndexRoot>(await roots.UpdateStateAsync(root.Id, true, IndexRootStatus.Ready, root.CreatedAt));
            other = await roots.AddAsync(CreateRegistration(@"C:\OtherSynthetic", directoryIdentity: "other"));
            other = Assert.IsType<IndexRoot>(await roots.UpdateStateAsync(other.Id, true, IndexRootStatus.Ready, root.CreatedAt));
            FileEntry match = await SeedAsync(root.Id, @"Cache\Logs\old.txt", "removedterm");
            FileEntry sibling = await SeedAsync(root.Id, @"Cache\Logs-old\keep.txt", "siblingterm");
            FileEntry foreign = await SeedAsync(other.Id, match.RelativePath, "foreignterm");
            other = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(other.Id));
            root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(root.Id));
            IndexPathExclusion[] rules = [new("Cache/Logs", true), new("notes.txt", false)];

            updated = await roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, rules, root.CreatedAt.AddSeconds(1));

            Assert.Equal(root.PolicyRevision + 1, updated.PolicyRevision);
            Assert.Equal(root.IndexRevision + 1, updated.IndexRevision);
            Assert.Equal(other, await roots.GetByIdAsync(other.Id));
            Assert.Empty(Assert.IsType<RootExclusionSnapshot>(
                await roots.GetExclusionsAsync(other.Id, other.PolicyRevision)).Rules.Rules);
            Assert.Null(await roots.GetExclusionsAsync(root.Id, root.PolicyRevision));
            Assert.Equal(updated, await roots.ReplaceExclusionsAsync(root.Id, updated.PolicyRevision,
                [new("NOTES.TXT", false), new("cache/logs", true)], root.CreatedAt.AddSeconds(2)));
            RootExclusionSnapshot afterSpellingEdit = Assert.IsType<RootExclusionSnapshot>(
                await roots.GetExclusionsAsync(root.Id, updated.PolicyRevision));
            Assert.Equal(new[] { @"Cache\Logs", "notes.txt" }, afterSpellingEdit.Rules.Rules.Select(rule => rule.RelativePath));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, rules, root.CreatedAt));
            FileEntry tagged = Assert.IsType<FileEntry>(await entries.GetByIdAsync(root.Id, match.Id));
            Assert.Equal(FileEntryIndexingStatus.Excluded, tagged.IndexingStatus);
            Assert.Equal(FileEntryExtractionStatus.Pending, tagged.ExtractionStatus);
            Assert.Null(tagged.Sha256);
            Assert.Null(tagged.LastIndexedAt);
            Assert.False(tagged.IsDeleted);
            Assert.Empty(await FtsRowIdsAsync(factory, "removedterm"));
            Assert.Equal([sibling.Id], await FtsRowIdsAsync(factory, "siblingterm"));
            Assert.Equal([foreign.Id], await FtsRowIdsAsync(factory, "foreignterm"));
            await AssertFtsIntegrityAsync(factory);

            async Task<FileEntry> SeedAsync(long id, string path, string term)
            {
                var observation = new FileEntryObservation(path, IndexEntryType.File, 1, root.CreatedAt, root.CreatedAt,
                    root.CreatedAt);
                FileEntry entry = await entries.UpsertAsync(id, observation);
                await SqliteFileEntryRepositoryTests.SetCurrentContentAsync(factory, entry, term);
                return entry;
            }
        }

        using SqliteConnectionFactory reopened = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(reopened);
        RootExclusionSnapshot snapshot = Assert.IsType<RootExclusionSnapshot>(
            await repository.GetExclusionsAsync(updated.Id, updated.PolicyRevision));
        Assert.Equal(updated.Id, snapshot.RootId);
        Assert.Equal(updated.PolicyRevision, snapshot.PolicyRevision);
        Assert.Equal([new(@"Cache\Logs", @"CACHE\LOGS", true), new("notes.txt", "NOTES.TXT", false)],
            snapshot.Rules.Rules);
        await repository.ReplaceExclusionsAsync(updated.Id, updated.PolicyRevision, [new(@"Cache\Logs", false)], updated.UpdatedAt);
        FileEntry eligible = Assert.IsType<FileEntry>(
            await new SqliteFileEntryRepository(reopened).GetByPathAsync(updated.Id, @"Cache\Logs\old.txt"));
        Assert.Equal(FileEntryIndexingStatus.Pending, eligible.IndexingStatus);
        Assert.Null(eligible.Sha256);
        Assert.Empty(await FtsRowIdsAsync(reopened, "removedterm"));
    }

    [Fact]
    public async Task FailedOrCancelledPolicyReplacementLeavesRulesAndDerivedDataUnchanged()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository roots = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        IndexRoot root = await roots.AddAsync(CreateRegistration());
        await roots.UpdateStateAsync(root.Id, true, IndexRootStatus.Ready, root.CreatedAt);
        FileEntry entry = await entries.UpsertAsync(root.Id,
            new("document.txt", IndexEntryType.File, 1, root.CreatedAt, root.CreatedAt, root.CreatedAt));
        await SqliteFileEntryRepositoryTests.SetCurrentContentAsync(factory, entry);
        root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(root.Id));
        root = await roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, [new("previous.txt", false)], root.CreatedAt);
        FileEntry before = Assert.IsType<FileEntry>(await entries.GetByIdAsync(root.Id, entry.Id));

        using CancellationTokenSource cancellation = new();
        await using (SqliteConnectionLease held = await factory.OpenWriterAsync())
        {
            Task<IndexRoot> blocked = roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision,
                [new("document.txt", false)], root.CreatedAt, cancellation.Token);
            Assert.False(blocked.IsCompleted);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        await Assert.ThrowsAsync<FormatException>(() => roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision,
            [new("document.txt", false), new(@"..\elsewhere", true)], root.CreatedAt));
        await ExecuteWriterAsync(factory,
            """
            CREATE TRIGGER lfi_test_abort_exclusions BEFORE UPDATE OF policy_revision ON index_roots
            BEGIN SELECT RAISE(ABORT, 'synthetic exclusion update failure'); END;
            """);
        await Assert.ThrowsAsync<SqliteException>(() => roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision,
            [new("document.txt", false)], root.CreatedAt));

        Assert.Equal(root, await roots.GetByIdAsync(root.Id));
        Assert.Equal(before, await entries.GetByIdAsync(root.Id, entry.Id));
        Assert.Equal([entry.Id], await FtsRowIdsAsync(factory, "stale"));
        await AssertFtsIntegrityAsync(factory);
        RootExclusionSnapshot snapshot = Assert.IsType<RootExclusionSnapshot>(
            await roots.GetExclusionsAsync(root.Id, root.PolicyRevision));
        Assert.Equal("previous.txt", Assert.Single(snapshot.Rules.Rules).RelativePath);
    }

    [Theory]
    [InlineData("mismatch")]
    [InlineData("noncanonical")]
    [InlineData("unsupported-component")]
    [InlineData("invalid-encoding")]
    [InlineData("oversized")]
    public async Task InvalidPersistedExclusionPolicyFailsClosedUntilExplicitReplacement(string scenario)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository roots = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        IndexRoot root = await roots.AddAsync(CreateRegistration());
        root = Assert.IsType<IndexRoot>(await roots.UpdateStateAsync(root.Id, true, IndexRootStatus.Ready, root.CreatedAt));
        FileEntry previouslyExcluded = await entries.UpsertAsync(root.Id, Observation("old.txt"));
        FileEntry newlyExcluded = await entries.UpsertAsync(root.Id, Observation("new.txt"));
        await SqliteFileEntryRepositoryTests.SetCurrentContentAsync(factory, previouslyExcluded, "oldterm");
        await SqliteFileEntryRepositoryTests.SetCurrentContentAsync(factory, newlyExcluded, "newterm");
        root = await roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, [new("old.txt", false)], root.CreatedAt);

        string values = scenario switch
        {
            "mismatch" => "'data', 'WRONG'",
            "noncanonical" => @"'folder/file', 'FOLDER\FILE'",
            "unsupported-component" => @"'..\file', '..\FILE'",
            "invalid-encoding" => "CAST(X'FF' AS TEXT), CAST(X'FF' AS TEXT)",
            "oversized" => "hex(zeroblob(60000)), hex(zeroblob(60000))",
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        await ExecuteWriterAsync(factory,
            $"""
            DELETE FROM excluded_paths WHERE root_id = $id;
            INSERT INTO excluded_paths (root_id, relative_path, path_key, created_at) VALUES ($id, {values}, $at);
            """,
            ("$id", root.Id), ("$at", UtcTimestamp.Format(root.CreatedAt)));

        RootEnumerationResult result = Assert.Single(await new RootTreeEnumerator(roots, new UnexpectedTreeReader())
            .EnumerateSelectedAsync([root.Id], static (_, _, _) => ValueTask.CompletedTask, TimeSpan.FromSeconds(10)));

        Assert.Equal(RootEnumerationFailure.PolicyReadFailed, result.Failure);
        Assert.False(result.Exhausted);
        Assert.Equal(FileEntryIndexingStatus.Excluded,
            (await entries.GetByIdAsync(root.Id, previouslyExcluded.Id))?.IndexingStatus);
        Assert.Equal([newlyExcluded.Id], await FtsRowIdsAsync(factory, "newterm"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision - 1, [new("new.txt", false)], root.CreatedAt));
        await Assert.ThrowsAsync<IndexRootReadException>(() => roots.GetExclusionsAsync(root.Id, root.PolicyRevision));
        Assert.Equal(new OwnerPolicyRead(OwnerPolicyStatus.Malformed), await roots.ReadOwnerPolicyAsync(root.Id, default));

        IndexRoot repaired = await roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, [new("new.txt", false)],
            root.UpdatedAt.AddSeconds(1));

        Assert.Equal(root.PolicyRevision + 1, repaired.PolicyRevision);
        Assert.Equal(root.IndexRevision + 1, repaired.IndexRevision);
        RootExclusionSnapshot snapshot = Assert.IsType<RootExclusionSnapshot>(
            await roots.GetExclusionsAsync(root.Id, repaired.PolicyRevision));
        Assert.Equal(new RootExclusionRules.Rule("new.txt", "NEW.TXT", false), Assert.Single(snapshot.Rules.Rules));
        FileEntry restored = Assert.IsType<FileEntry>(await entries.GetByIdAsync(root.Id, previouslyExcluded.Id));
        Assert.Equal(FileEntryIndexingStatus.Pending, restored.IndexingStatus);
        Assert.Null(restored.Sha256);
        FileEntry marked = Assert.IsType<FileEntry>(await entries.GetByIdAsync(root.Id, newlyExcluded.Id));
        Assert.Equal(FileEntryIndexingStatus.Excluded, marked.IndexingStatus);
        Assert.Null(marked.Sha256);
        Assert.Empty(await FtsRowIdsAsync(factory, "oldterm OR newterm"));
        await AssertFtsIntegrityAsync(factory);

        FileEntryObservation Observation(string path) =>
            new(path, IndexEntryType.File, 1, root.CreatedAt, root.CreatedAt, root.CreatedAt);
    }

    [Fact]
    public async Task RejectsNormalizedPathCollisionWithDifferentIdentity()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        await repository.AddAsync(CreateRegistration());

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.AddAsync(
            CreateRegistration(path: @"c:\SYNTHETIC", directoryIdentity: "different-directory")));

        Assert.Single(await repository.ListAsync());
    }

    [Theory]
    [InlineData(@"C:\Synthetic\A", "volume-1", "directory-1", @"C:\Synthetic\B", "volume-1", "directory-1", false)]
    [InlineData(@"C:\A", "volume-1", "directory-1", @"D:\A\B", "volume-1", "directory-2", false)]
    [InlineData(@"C:\A", "volume-1", "directory-1", @"D:\AB", "volume-1", "directory-2", true)]
    [InlineData(@"C:\A", "volume-1", "directory-1", @"D:\A", "volume-2", "directory-2", true)]
    [InlineData(@"C:\A", "volume-1", "directory-1", @"D:\B", "volume-2", "directory-1", true)]
    public async Task EnforcesSelectionUniquenessAndOverlap(
        string existingPath,
        string existingVolume,
        string existingDirectory,
        string candidatePath,
        string candidateVolume,
        string candidateDirectory,
        bool accepted)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot existing = await repository.AddAsync(CreateRegistration(
            existingPath, volumeIdentity: existingVolume, directoryIdentity: existingDirectory));
        IndexRootRegistration candidate = CreateRegistration(
            candidatePath, volumeIdentity: candidateVolume, directoryIdentity: candidateDirectory);

        if (accepted)
        {
            IndexRoot added = await repository.AddAsync(candidate);
            Assert.Equal([existing, added], await repository.ListAsync());
            return;
        }

        long sequence = await ScalarAsync(factory, RootSequenceSql);
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => repository.AddAsync(candidate));

        Assert.Contains("overlaps an existing root", error.Message);
        Assert.Equal(existing, Assert.Single(await repository.ListAsync()));
        Assert.Equal(sequence, await ScalarAsync(factory, RootSequenceSql));
    }

    [Fact]
    public async Task RejectsRootBeyondMaximumSelectedFolders()
    {
        const int maximumRoots = 32;
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);

        for (int i = 0; i < maximumRoots; i++)
        {
            string suffix = i.ToString("D2", CultureInfo.InvariantCulture);
            await repository.AddAsync(CreateRegistration(
                $@"C:\Synthetic\Root{suffix}", directoryIdentity: $"directory-{suffix}"));
        }

        IReadOnlyList<IndexRoot> before = await repository.ListAsync();
        Assert.Equal(maximumRoots, before.Count);
        long sequence = await ScalarAsync(factory, RootSequenceSql);
        IndexRootRegistration extra = CreateRegistration(@"C:\Synthetic\Root32", directoryIdentity: "directory-32");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => repository.AddAsync(extra));

        Assert.Contains("At most 32 folders", error.Message);
        Assert.Equal(before, await repository.ListAsync());
        Assert.Equal(sequence, await ScalarAsync(factory, RootSequenceSql));
    }

    [Theory]
    [InlineData(@"C:\Synthetic\Parent", "already associated with another directory identity")]
    [InlineData(@"C:\Synthetic\Parent\Child", "overlaps an existing root")]
    public async Task ConflictingAddsPersistOnlyOneRoot(string candidatePath, string expectedConflict)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRootRegistration[] registrations =
        [
            CreateRegistration(@"C:\Synthetic\Parent", directoryIdentity: "directory-1"),
            CreateRegistration(candidatePath, directoryIdentity: "directory-2"),
        ];

        (IndexRoot? Root, InvalidOperationException? Error)[] results = await RunQueuedWritesAsync(
            factory, registrations.Length, AddCandidateAsync);

        IndexRoot winner = Assert.IsType<IndexRoot>(Assert.Single(results, result => result.Root is not null).Root);
        InvalidOperationException conflict = Assert.IsType<InvalidOperationException>(
            Assert.Single(results, result => result.Error is not null).Error);
        Assert.Contains(expectedConflict, conflict.Message);
        Assert.Equal(winner, Assert.Single(await repository.ListAsync()));

        async Task<(IndexRoot? Root, InvalidOperationException? Error)> AddCandidateAsync(
            int index, CancellationToken cancellationToken)
        {
            try
            {
                return (await repository.AddAsync(registrations[index], cancellationToken), null);
            }
            catch (InvalidOperationException error)
            {
                return (null, error);
            }
        }
    }

    [Theory]
    [InlineData(true, IndexRootStatus.Offline)]
    [InlineData(false, IndexRootStatus.Paused)]
    [InlineData(true, IndexRootStatus.AccessDenied)]
    [InlineData(true, IndexRootStatus.Paused)]
    public async Task FailedStateInvalidationRollsBackAllChanges(bool enabled, IndexRootStatus status)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot added = await repository.AddAsync(CreateRegistration());
        IndexRoot root = Assert.IsType<IndexRoot>(
            await repository.UpdateStateAsync(added.Id, enabled: true, IndexRootStatus.Ready, added.CreatedAt));
        string leaseUntil = UtcTimestamp.Format(root.CreatedAt.AddMinutes(1));

        await using (SqliteConnectionLease lease = await factory.OpenWriterAsync())
        {
            await SeedIndexedContentAsync(lease.Connection, root, fileId: 1, "data");
            await ExecuteAsync(
                lease.Connection,
                """
                INSERT INTO index_jobs (root_id, job_type, dedupe_key, status, created_at, next_attempt_at,
                                        expected_policy_revision, started_at, lease_owner, lease_until)
                VALUES ($root_id, 'scan', 'queued-scan', 'queued', $timestamp, $timestamp,
                        $revision, NULL, NULL, NULL),
                       ($root_id, 'scan', 'running-scan', 'running', $timestamp, $timestamp,
                        $revision, $timestamp, 'worker-1', $lease_until);
                CREATE TRIGGER fail_job_cancellation
                BEFORE UPDATE OF status ON index_jobs
                WHEN NEW.status = 'cancelled'
                BEGIN
                    SELECT RAISE(ABORT, 'synthetic invalidation failure');
                END;
                """,
                ("$root_id", root.Id),
                ("$timestamp", UtcTimestamp.Format(root.CreatedAt)),
                ("$revision", root.PolicyRevision),
                ("$lease_until", leaseUntil));
        }

        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(factory, "data"));
        SqliteException exception = await Assert.ThrowsAsync<SqliteException>(() => repository.UpdateStateAsync(
            root.Id, enabled, status, root.CreatedAt.AddMinutes(1)));

        Assert.Contains("synthetic invalidation failure", exception.Message);
        Assert.Equal(root, await repository.GetByIdAsync(root.Id));
        Assert.Equal("data", await ScalarTextAsync(factory, "SELECT extracted_text FROM file_contents;"));
        Assert.Equal(1, await ScalarAsync(factory, FtsCountSql, ("$term", "data")));
        Assert.Equal("extracted", await ScalarTextAsync(factory, "SELECT extraction_status FROM file_entries;"));
        Assert.Equal(1, await ScalarAsync(factory,
            "SELECT count(*) FROM index_jobs WHERE status = 'queued' AND completed_at IS NULL AND lease_owner IS NULL AND lease_until IS NULL;"));
        Assert.Equal(1, await ScalarAsync(factory,
            "SELECT count(*) FROM index_jobs WHERE status = 'running' AND completed_at IS NULL AND lease_owner = 'worker-1';"));
        Assert.Equal(leaseUntil, await ScalarTextAsync(factory,
            "SELECT lease_until FROM index_jobs WHERE status = 'running';"));
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(factory, "data"));
        await AssertFtsIntegrityAsync(factory);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("details")]
    [InlineData("state")]
    [InlineData("disable")]
    [InlineData("remove")]
    [InlineData("owner-exclusions")]
    public async Task MutationWaitingForWriterLeaseHonorsCancellation(string operation)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot added = await repository.AddAsync(CreateRegistration());
        IndexRoot root = Assert.IsType<IndexRoot>(
            await repository.UpdateStateAsync(added.Id, enabled: true, IndexRootStatus.Ready, added.CreatedAt));
        DateTimeOffset changedAt = root.CreatedAt.AddMinutes(1);

        const string term = "preservedownercontent";
        const string priorRule = "previous.txt";
        SqliteFileEntryRepository entries = new(factory);
        IpcCredential? credential = null;
        FileEntry? indexed = null;
        long pathJobId = 0;
        if (operation == "owner-exclusions")
        {
            credential = await SeedControlAsync(factory);
            FileEntry file = await entries.UpsertAsync(root.Id,
                new("record.txt", IndexEntryType.File, 1, root.CreatedAt, root.CreatedAt, root.CreatedAt));
            await SqliteFileEntryRepositoryTests.SetCurrentContentAsync(factory, file, term);
            indexed = Assert.IsType<FileEntry>(await entries.GetByIdAsync(root.Id, file.Id));
            root = await repository.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, [new(priorRule, false)], root.CreatedAt);
            SqliteIndexJobRepository jobs = new(factory, new RootTreeEnumeratorTests.TestClock(root.CreatedAt));
            Assert.Equal(PathBatchOutcome.Queued,
                await jobs.TryEnqueuePathsAsync(root.Id, root.PolicyRevision, [indexed.PathKey], root.CreatedAt, default));
            pathJobId = await ScalarAsync(factory, "SELECT job_id FROM path_recheck_jobs;");
        }

        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            using CancellationTokenSource cancellation = new();
            Task mutation = operation switch
            {
                "add" => repository.AddAsync(CreateRegistration(path: @"C:\OtherSynthetic"), cancellation.Token),
                "details" => repository.UpdateDetailsAsync(root.Id, "Renamed root", changedAt, cancellation.Token),
                "state" => repository.UpdateStateAsync(
                    root.Id, enabled: true, IndexRootStatus.Offline, changedAt, cancellation.Token),
                "disable" => repository.UpdateStateAsync(
                    root.Id, enabled: false, IndexRootStatus.Paused, changedAt, cancellation.Token),
                "remove" => repository.RemoveAsync(root.Id, cancellation.Token),
                "owner-exclusions" when credential is not null => repository.ReplaceOwnerPolicyAsync(root,
                    new([new(priorRule, false), new("record.txt", false)]), false, credential, changedAt, _ => false, cancellation.Token),
                _ => throw new ArgumentOutOfRangeException(nameof(operation)),
            };

            Assert.False(mutation.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => mutation.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        Assert.Equal(root, await repository.GetByIdAsync(root.Id));
        Assert.Single(await repository.ListAsync());
        if (indexed is not null)
        {
            OwnerPolicyRead saved = await repository.ReadOwnerPolicyAsync(root.Id, default);
            Assert.Equal(OwnerPolicyStatus.Current, saved.Status);
            Assert.Equal(new RootExclusionRules.Rule(priorRule, "PREVIOUS.TXT", false),
                Assert.Single(Assert.IsType<RootExclusionRules>(saved.Rules).Rules));
            Assert.Equal(indexed, await entries.GetByIdAsync(root.Id, indexed.Id));
            Assert.Equal([indexed.Id], await FtsRowIdsAsync(factory, term));
            await AssertFtsIntegrityAsync(factory);
            Assert.Equal("queued", await ScalarTextAsync(factory,
                "SELECT status FROM index_jobs WHERE id = $job;", ("$job", pathJobId)));
            Assert.Equal(pathJobId, await ScalarAsync(factory, "SELECT job_id FROM path_recheck_jobs;"));
            Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM index_jobs WHERE dedupe_key = 'root-reconcile';"));
        }
    }

    [Fact]
    public async Task DetailsAndStateUpdatesAreTransactionalAndIdempotent()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot added = await repository.AddAsync(CreateRegistration());
        DateTimeOffset changedAt = DateTimeOffset.Parse("2026-01-02T03:04:05.678+03:00", CultureInfo.InvariantCulture);

        IndexRoot renamed = Assert.IsType<IndexRoot>(
            await repository.UpdateDetailsAsync(added.Id, "Renamed root", changedAt));
        IndexRoot repeatedRename = Assert.IsType<IndexRoot>(
            await repository.UpdateDetailsAsync(added.Id, "Renamed root", changedAt.AddHours(1)));
        Assert.Equal("Renamed root", renamed.DisplayName);
        Assert.Equal(1, renamed.IndexRevision);
        Assert.Equal(1, repeatedRename.IndexRevision);
        Assert.Equal(renamed.UpdatedAt, repeatedRename.UpdatedAt);
        Assert.Equal(DateTimeOffset.Parse("2026-01-02T00:04:05.678Z", CultureInfo.InvariantCulture), renamed.UpdatedAt);

        IndexRoot enabled = Assert.IsType<IndexRoot>(
            await repository.UpdateStateAsync(added.Id, enabled: true, IndexRootStatus.Ready, changedAt.AddHours(2)));
        IndexRoot repeatedState = Assert.IsType<IndexRoot>(
            await repository.UpdateStateAsync(added.Id, enabled: true, IndexRootStatus.Ready, changedAt.AddHours(3)));
        Assert.True(enabled.Enabled);
        Assert.Equal(IndexRootStatus.Ready, enabled.Status);
        Assert.Equal(2, enabled.PolicyRevision);
        Assert.Equal(2, enabled.IndexRevision);
        Assert.Equal(enabled.UpdatedAt, repeatedState.UpdatedAt);

        SqliteScanRunRepository scans = new(factory);
        await scans.StartAsync(added.Id, ScanType.Initial, changedAt.AddHours(3));
        IndexRoot scanning = Assert.IsType<IndexRoot>(await repository.GetByIdAsync(added.Id));
        Assert.Equal(scanning, await repository.UpdateStateAsync(added.Id, enabled: true, IndexRootStatus.Scanning, changedAt.AddHours(4)));
        IndexRoot readyAgain = Assert.IsType<IndexRoot>(
            await repository.UpdateStateAsync(added.Id, enabled: true, IndexRootStatus.Ready, changedAt.AddHours(3)));
        Assert.Equal(2, scanning.PolicyRevision);
        Assert.Equal(3, scanning.IndexRevision);
        Assert.Equal(2, readyAgain.PolicyRevision);
        Assert.Equal(4, readyAgain.IndexRevision);

        await using (SqliteConnectionLease lease = await factory.OpenWriterAsync())
        {
            await ExecuteAsync(
                lease.Connection,
                """
                INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension,
                                          entry_type, size_bytes, created_at_fs, modified_at_fs, last_seen_at,
                                          extraction_status, indexing_status)
                VALUES ($root_id, 'note.txt', 'NOTE.TXT', '', 'note.txt', '.txt', 'file', 4,
                        '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z',
                        'extracted', 'indexed');
                INSERT INTO file_contents
                VALUES (last_insert_rowid(), 1, 'data', 'plain-text', '1', '2026-01-01T00:00:00.000Z', 4);
                """,
                ("$root_id", added.Id));
        }

        IndexRoot disabled = Assert.IsType<IndexRoot>(
            await repository.UpdateStateAsync(added.Id, enabled: false, IndexRootStatus.Paused, changedAt.AddHours(4)));
        Assert.False(disabled.Enabled);
        Assert.Equal(IndexRootStatus.Paused, disabled.Status);
        Assert.Equal(3, disabled.PolicyRevision);
        Assert.Equal(5, disabled.IndexRevision);
        Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM file_contents;"));
        Assert.Null(await repository.UpdateDetailsAsync(999, "Missing", changedAt));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.UpdateStateAsync(
            added.Id,
            enabled: false,
            (IndexRootStatus)999,
            changedAt.AddHours(5)));
        Assert.Equal(disabled, await repository.GetByIdAsync(added.Id));
    }

    [Fact]
    public async Task DetailsUpdateTruncatesTimestampToMilliseconds()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot root = await repository.AddAsync(CreateRegistration());
        DateTimeOffset expected = root.UpdatedAt.AddMinutes(1).AddMilliseconds(1);
        DateTimeOffset requested = expected.AddTicks(TimeSpan.TicksPerMillisecond - 1);

        IndexRoot renamed = Assert.IsType<IndexRoot>(
            await repository.UpdateDetailsAsync(root.Id, "Renamed root", requested));

        Assert.Equal(expected, renamed.UpdatedAt);
        Assert.Equal("2026-01-01T00:01:00.001Z",
            await ScalarTextAsync(factory, RootUpdatedAtSql, ("$id", root.Id)));
    }

    [Fact]
    public async Task RootStateSurvivesReopenAndIdempotentReplay()
    {
        const string newName = "Renamed Alpha";
        using TemporaryDirectory directory = new();
        IndexRootRegistration alpha = CreateRegistration(@"C:\Synthetic\Alpha", directoryIdentity: "directory-1");
        IndexRootRegistration beta = CreateRegistration(@"C:\Synthetic\Beta", directoryIdentity: "directory-2");
        IndexRoot paused;
        IndexRoot untouched;
        IReadOnlyList<IndexRoot> snapshot;

        using (SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path))
        {
            SqliteIndexRootRepository repository = new(factory);
            IndexRoot added = await repository.AddAsync(alpha);
            untouched = await repository.AddAsync(beta);
            IndexRoot renamed = Assert.IsType<IndexRoot>(
                await repository.UpdateDetailsAsync(added.Id, newName, added.CreatedAt.AddMinutes(1)));
            Assert.Equal(newName, renamed.DisplayName);
            IndexRoot enabled = Assert.IsType<IndexRoot>(await repository.UpdateStateAsync(
                added.Id, enabled: true, IndexRootStatus.Ready, renamed.UpdatedAt.AddMinutes(1)));
            DateTimeOffset pausedAt = enabled.UpdatedAt.AddMinutes(1);

            IndexRoot?[] results = await RunQueuedWritesAsync(factory, 4,
                (_, cancellationToken) => repository.UpdateStateAsync(
                    added.Id, enabled: false, IndexRootStatus.Paused, pausedAt, cancellationToken));

            paused = Assert.IsType<IndexRoot>(results[0]);
            Assert.All(results, result => Assert.Equal(paused, result));
            Assert.False(paused.Enabled);
            Assert.Equal(IndexRootStatus.Paused, paused.Status);
            Assert.Equal(enabled.PolicyRevision + 1, paused.PolicyRevision);
            Assert.Equal(enabled.IndexRevision + 1, paused.IndexRevision);
            Assert.Equal(pausedAt, paused.UpdatedAt);
            snapshot = await repository.ListAsync();
            Assert.Equal([paused, untouched], snapshot);
        }

        using SqliteConnectionFactory reopenedFactory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository reopened = new(reopenedFactory);
        Assert.Empty(Directory.GetFiles(directory.Path, "*.pre-upgrade-*.bak"));
        Assert.Equal(snapshot, await reopened.ListAsync());

        DateTimeOffset replayAt = paused.UpdatedAt.AddHours(1);
        Assert.Equal(paused, await reopened.AddAsync(alpha));
        Assert.Equal(untouched, await reopened.AddAsync(beta));
        Assert.Equal(paused, await reopened.UpdateDetailsAsync(paused.Id, newName, replayAt));
        Assert.Equal(paused, await reopened.UpdateStateAsync(paused.Id, enabled: false, IndexRootStatus.Paused, replayAt));
        Assert.Equal(snapshot, await reopened.ListAsync());
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("details")]
    public async Task FailedInsertOrDetailsUpdateRollsBack(string operation)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot seed = await repository.AddAsync(CreateRegistration(@"C:\Synthetic\Seed", directoryIdentity: "directory-1"));

        switch (operation)
        {
            case "insert":
                {
                    IndexRootRegistration candidate = CreateRegistration(@"C:\Synthetic\Gamma", directoryIdentity: "directory-3");
                    await ExecuteWriterAsync(factory,
                        """
                        CREATE TRIGGER corrupt_root_insert AFTER INSERT ON index_roots
                        BEGIN
                            UPDATE index_roots SET created_at = '2026-02-30T00:00:00.000Z' WHERE id = NEW.id;
                        END;
                        """);

                    await Assert.ThrowsAsync<FormatException>(() => repository.AddAsync(candidate));

                    await ExecuteWriterAsync(factory, "DROP TRIGGER corrupt_root_insert;");
                    Assert.Equal(seed, Assert.Single(await repository.ListAsync()));
                    Assert.Equal(seed.Id, await ScalarAsync(factory, RootSequenceSql));
                    Assert.Equal(seed.Id + 1, (await repository.AddAsync(candidate)).Id);
                    break;
                }
            case "details":
                {
                    string originalTimestamp = await ScalarTextAsync(factory, RootUpdatedAtSql, ("$id", seed.Id));
                    await ExecuteWriterAsync(factory,
                        """
                        CREATE TRIGGER corrupt_root_details AFTER UPDATE OF display_name ON index_roots
                        BEGIN
                            UPDATE index_roots SET updated_at = '2026-02-30T00:00:00.000Z' WHERE id = NEW.id;
                        END;
                        """);

                    await Assert.ThrowsAsync<FormatException>(() => repository.UpdateDetailsAsync(
                        seed.Id, "Renamed", seed.UpdatedAt.AddMinutes(1)));

                    await ExecuteWriterAsync(factory, "DROP TRIGGER corrupt_root_details;");
                    Assert.Equal(seed, await repository.GetByIdAsync(seed.Id));
                    Assert.Equal(originalTimestamp, await ScalarTextAsync(factory, RootUpdatedAtSql, ("$id", seed.Id)));
                    break;
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    [Fact]
    public async Task RemoveIsIdempotentAndDoesNotReuseRootIds()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot original = await repository.AddAsync(CreateRegistration());

        Assert.True(await repository.RemoveAsync(original.Id));
        Assert.False(await repository.RemoveAsync(original.Id));
        Assert.Null(await repository.GetByIdAsync(original.Id));

        IndexRoot replacement = await repository.AddAsync(CreateRegistration());
        Assert.True(replacement.Id > original.Id);
        Assert.Single(await repository.ListAsync());
    }

    [Theory]
    [InlineData(false, IndexRootStatus.Paused)]
    [InlineData(true, IndexRootStatus.Offline)]
    [InlineData(true, IndexRootStatus.AccessDenied)]
    [InlineData(false, null)]
    [InlineData(true, IndexRootStatus.Paused)]
    public async Task UnavailableRootsPurgeOnlyTheirFtsRowsAndDigests(bool enabled, IndexRootStatus? status)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot target = await repository.AddAsync(CreateRegistration());
        IndexRoot control = await repository.AddAsync(CreateRegistration(
            path: @"C:\SyntheticControl",
            displayName: "Control root",
            directoryIdentity: "control-directory"));
        await repository.UpdateStateAsync(target.Id, enabled: true, IndexRootStatus.Ready, target.CreatedAt);
        await repository.UpdateStateAsync(control.Id, enabled: true, IndexRootStatus.Ready, control.CreatedAt);

        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await SeedIndexedContentAsync(writer.Connection, target, fileId: 1, "target");
            await SeedIndexedContentAsync(writer.Connection, control, fileId: 2, "control");
            await ExecuteAsync(writer.Connection, "UPDATE file_entries SET sha256 = $sha256;", ("$sha256", new string('a', 64)));
        }

        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(factory, "target"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(factory, "control"));

        if (status is IndexRootStatus revokedStatus)
        {
            Assert.NotNull(await repository.UpdateStateAsync(
                target.Id, enabled, revokedStatus, target.CreatedAt.AddMinutes(1)));
        }
        else
        {
            Assert.True(await repository.RemoveAsync(target.Id));
        }

        bool retained = enabled && status == IndexRootStatus.Paused;
        long[] targetRows = retained ? [1] : [];
        Assert.Equal(targetRows, await FtsRowIdsAsync(factory, "target"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(factory, "control"));
        await AssertFtsIntegrityAsync(factory);
        const string HashCount = "SELECT count(*) FROM file_entries WHERE root_id = $id AND sha256 IS NOT NULL;";
        Assert.Equal(retained ? 1 : 0, await ScalarAsync(factory, HashCount, ("$id", target.Id)));
        Assert.Equal(1, await ScalarAsync(factory, HashCount, ("$id", control.Id)));

        if (status.HasValue)
        {
            Assert.NotNull(await repository.UpdateStateAsync(
                target.Id, enabled: true, IndexRootStatus.Ready, target.CreatedAt.AddMinutes(2)));
            Assert.Equal(targetRows, await FtsRowIdsAsync(factory, "target"));
            Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(factory, "control"));
            Assert.Equal(retained ? 1 : 0, await ScalarAsync(factory, HashCount, ("$id", target.Id)));
            await AssertFtsIntegrityAsync(factory);
        }
    }

    [Fact]
    public async Task RemovingPopulatedRootCascadesAndPreservesOtherRoot()
    {
        using TemporaryDirectory directory = new();
        IndexRootRegistration alpha = CreateRegistration(@"C:\Synthetic\Alpha", directoryIdentity: "directory-1");
        IndexRootRegistration beta = CreateRegistration(@"C:\Synthetic\Beta", directoryIdentity: "directory-2");
        IndexRoot removed;
        IndexRoot survivor;
        long removedAuditId;

        using (SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path))
        {
            SqliteIndexRootRepository repository = new(factory);
            IndexRoot beforeBeta = await repository.AddAsync(beta);
            IndexRoot beforeAlpha = await repository.AddAsync(alpha);
            survivor = Assert.IsType<IndexRoot>(await repository.UpdateStateAsync(
                beforeBeta.Id, enabled: true, IndexRootStatus.Ready, beforeBeta.CreatedAt.AddMinutes(1)));
            removed = Assert.IsType<IndexRoot>(await repository.UpdateStateAsync(
                beforeAlpha.Id, enabled: true, IndexRootStatus.Ready, beforeAlpha.CreatedAt.AddMinutes(1)));
            Assert.True(removed.Id > survivor.Id);

            await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
            {
                await SeedClientSessionAsync(writer.Connection, removed.UpdatedAt);
                await SeedDependentsAsync(writer.Connection, removed, "alphaword");
                await SeedDependentsAsync(writer.Connection, survivor, "betaword");
            }

            (long removedFileId, long alphaAuditId) = await ReadDependentIdsAsync(factory, removed.Id);
            removedAuditId = alphaAuditId;
            (long survivorFileId, long survivorAuditId) = await ReadDependentIdsAsync(factory, survivor.Id);
            await AssertDependentCountsAsync(factory, removed.Id, removedFileId, 1);
            await AssertDependentCountsAsync(factory, survivor.Id, survivorFileId, 1);
            Assert.Equal(1, await ScalarAsync(factory, FtsCountSql, ("$term", "alphaword")));
            Assert.Equal(1, await ScalarAsync(factory, FtsCountSql, ("$term", "betaword")));

            bool[] results = await RunQueuedWritesAsync(factory, 4,
                (_, cancellationToken) => repository.RemoveAsync(removed.Id, cancellationToken));
            Assert.Single(results, result => result);

            await AssertDependentCountsAsync(factory, removed.Id, removedFileId, 0);
            await AssertDependentCountsAsync(factory, survivor.Id, survivorFileId, 1);
            Assert.Equal(1, await ScalarAsync(factory, DetachedAuditCountSql, ("$id", removedAuditId)));
            Assert.Equal(1, await ScalarAsync(factory, AttachedAuditCountSql,
                ("$id", survivorAuditId), ("$root_id", survivor.Id)));
            Assert.Equal(0, await ScalarAsync(factory, FtsCountSql, ("$term", "alphaword")));
            Assert.Equal(1, await ScalarAsync(factory, FtsCountSql, ("$term", "betaword")));
            Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM pragma_foreign_key_check;"));
            Assert.Equal(1, await ScalarAsync(factory,
                "SELECT count(*) FROM mcp_clients WHERE profile_id = $profile_id;", ("$profile_id", FixtureProfileId)));
            Assert.Equal(1, await ScalarAsync(factory,
                "SELECT count(*) FROM agent_sessions WHERE id = $id;", ("$id", FixtureSessionId)));

            DateTimeOffset later = removed.UpdatedAt.AddMinutes(1);
            Assert.Null(await repository.UpdateStateAsync(removed.Id, enabled: false, IndexRootStatus.Paused, later));
            Assert.Null(await repository.UpdateDetailsAsync(removed.Id, "Missing", later));
            Assert.Null(await repository.GetByIdAsync(removed.Id));
            Assert.Equal(survivor, Assert.Single(await repository.ListAsync()));
            Assert.False(await repository.RemoveAsync(removed.Id));
        }

        using SqliteConnectionFactory reopenedFactory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository reopened = new(reopenedFactory);
        Assert.Equal(removed.Id, await ScalarAsync(reopenedFactory, RootSequenceSql));

        IndexRoot replacement = await reopened.AddAsync(alpha);
        Assert.Equal(removed.Id + 1, replacement.Id);
        Assert.False(replacement.Enabled);
        Assert.Equal(IndexRootStatus.Pending, replacement.Status);
        Assert.Equal(1, replacement.PolicyRevision);
        Assert.Equal(0, replacement.IndexRevision);
        Assert.Equal([survivor, replacement], await reopened.ListAsync());
        Assert.Equal(0, await ScalarAsync(reopenedFactory,
            "SELECT count(*) FROM client_root_grants WHERE root_id = $root_id;", ("$root_id", replacement.Id)));
        Assert.Equal(0, await ScalarAsync(reopenedFactory,
            "SELECT count(*) FROM file_entries WHERE root_id = $root_id;", ("$root_id", replacement.Id)));
        Assert.Equal(0, await ScalarAsync(reopenedFactory,
            "SELECT count(*) FROM excluded_paths WHERE root_id = $root_id;", ("$root_id", replacement.Id)));
        Assert.Equal(1, await ScalarAsync(reopenedFactory, DetachedAuditCountSql, ("$id", removedAuditId)));
    }

    [Fact]
    public async Task FailedRemoveRollsBackRootAndDependents()
    {
        const string term = "alphaword";
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot added = await repository.AddAsync(CreateRegistration(@"C:\Synthetic\Alpha", directoryIdentity: "directory-1"));
        IndexRoot root = Assert.IsType<IndexRoot>(await repository.UpdateStateAsync(
            added.Id, enabled: true, IndexRootStatus.Ready, added.CreatedAt.AddMinutes(1)));
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await SeedClientSessionAsync(writer.Connection, root.UpdatedAt);
            await SeedDependentsAsync(writer.Connection, root, term);
        }

        (long fileId, long auditId) = await ReadDependentIdsAsync(factory, root.Id);
        await AssertDependentCountsAsync(factory, root.Id, fileId, 1);
        Assert.Equal(1, await ScalarAsync(factory, FtsCountSql, ("$term", term)));

        // FK cascades run before AFTER DELETE triggers; only fault once the entry has been deleted.
        await ExecuteWriterAsync(factory,
            """
            CREATE TRIGGER fail_root_delete AFTER DELETE ON index_roots
            WHEN NOT EXISTS (SELECT 1 FROM file_entries WHERE root_id = OLD.id)
            BEGIN
                SELECT RAISE(ABORT, 'synthetic remove failure');
            END;
            """);

        SqliteException error = await Assert.ThrowsAsync<SqliteException>(() => repository.RemoveAsync(root.Id));

        Assert.Contains("synthetic remove failure", error.Message);
        Assert.Equal(root, await repository.GetByIdAsync(root.Id));
        await AssertDependentCountsAsync(factory, root.Id, fileId, 1);
        Assert.Equal(1, await ScalarAsync(factory, FtsCountSql, ("$term", term)));
        Assert.Equal(1, await ScalarAsync(factory, AttachedAuditCountSql, ("$id", auditId), ("$root_id", root.Id)));

        await ExecuteWriterAsync(factory, "DROP TRIGGER fail_root_delete;");
        Assert.True(await repository.RemoveAsync(root.Id));
        Assert.Empty(await repository.ListAsync());
        await AssertDependentCountsAsync(factory, root.Id, fileId, 0);
    }

    [Fact]
    public async Task MarkingRootOfflineInvalidatesContentAndCancelsQueuedWork()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot root = await repository.AddAsync(CreateRegistration());
        await repository.UpdateStateAsync(root.Id, enabled: true, IndexRootStatus.Ready, root.CreatedAt);

        await using (SqliteConnectionLease lease = await factory.OpenWriterAsync())
        {
            await ExecuteAsync(
                lease.Connection,
                """
                INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension,
                                          entry_type, size_bytes, created_at_fs, modified_at_fs, last_seen_at,
                                          extraction_status, indexing_status)
                VALUES ($root_id, 'note.txt', 'NOTE.TXT', '', 'note.txt', '.txt', 'file', 4,
                        '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z',
                        'extracted', 'indexed');
                INSERT INTO file_contents
                VALUES (1, 1, 'data', 'plain-text', '1', '2026-01-01T00:00:00.000Z', 4);
                INSERT INTO index_jobs (file_id, root_id, job_type, dedupe_key, status, created_at,
                                        next_attempt_at, expected_file_revision, expected_policy_revision)
                VALUES (1, $root_id, 'extract', 'extract-1', 'queued', '2026-01-01T00:00:00.000Z',
                        '2026-01-01T00:00:00.000Z', 1, 2);
                INSERT INTO index_jobs (root_id, job_type, dedupe_key, status, created_at, started_at,
                                        next_attempt_at, expected_policy_revision, lease_owner, lease_until)
                VALUES ($root_id, 'scan', 'scan-1', 'running', '2026-01-01T00:00:00.000Z',
                        '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z', 2, 'worker-1',
                        '2026-01-01T00:01:00.000Z');
                """,
                ("$root_id", root.Id));
        }

        IndexRoot offline = Assert.IsType<IndexRoot>(
            await repository.UpdateStateAsync(root.Id, enabled: true, IndexRootStatus.Offline, root.CreatedAt.AddMinutes(1)));

        Assert.Equal(IndexRootStatus.Offline, offline.Status);
        Assert.Equal(2, offline.PolicyRevision);
        Assert.Equal(2, offline.IndexRevision);
        Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM file_contents;"));
        Assert.Equal("pending", await ScalarTextAsync(factory,
            "SELECT extraction_status FROM file_entries WHERE id = 1;"));
        Assert.Equal("cancelled", await ScalarTextAsync(factory,
            "SELECT status FROM index_jobs WHERE root_id = 1;"));
        Assert.Equal(2, await ScalarAsync(factory,
            "SELECT count(*) FROM index_jobs WHERE status = 'cancelled' AND completed_at IS NOT NULL;"));
        Assert.Equal(0, await ScalarAsync(factory,
            "SELECT count(*) FROM index_jobs WHERE lease_owner IS NOT NULL OR lease_until IS NOT NULL;"));
    }

    [Fact]
    public async Task PausingEnabledRootPreservesConsentAndContentAndCancelsJobs()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot root = await repository.AddAsync(CreateRegistration());
        root = Assert.IsType<IndexRoot>(
            await repository.UpdateStateAsync(root.Id, enabled: true, IndexRootStatus.Ready, root.CreatedAt));
        string leaseUntil = UtcTimestamp.Format(root.CreatedAt.AddMinutes(1));

        await using (SqliteConnectionLease lease = await factory.OpenWriterAsync())
        {
            await ExecuteAsync(
                lease.Connection,
                """
                INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension,
                                          entry_type, size_bytes, created_at_fs, modified_at_fs, last_seen_at,
                                          extraction_status, indexing_status)
                VALUES ($root_id, 'note.txt', 'NOTE.TXT', '', 'note.txt', '.txt', 'file', 4,
                        $timestamp, $timestamp, $timestamp, 'extracted', 'indexed');
                INSERT INTO file_contents
                VALUES (last_insert_rowid(), 1, 'pausefixturetoken', 'plain-text', '1', $timestamp, 17);
                INSERT INTO index_jobs (root_id, job_type, dedupe_key, status, created_at, next_attempt_at,
                                        expected_policy_revision)
                VALUES ($root_id, 'scan', 'queued-scan', 'queued', $timestamp, $timestamp, $revision);
                INSERT INTO index_jobs (root_id, job_type, dedupe_key, status, created_at, started_at,
                                        next_attempt_at, expected_policy_revision, lease_owner, lease_until)
                VALUES ($root_id, 'scan', 'running-scan', 'running', $timestamp, $timestamp, $timestamp,
                        $revision, 'worker-1', $lease_until);
                """,
                ("$root_id", root.Id),
                ("$timestamp", UtcTimestamp.Format(root.CreatedAt)),
                ("$revision", root.PolicyRevision),
                ("$lease_until", leaseUntil));
        }

        IndexRoot paused = Assert.IsType<IndexRoot>(
            await repository.UpdateStateAsync(root.Id, enabled: true, IndexRootStatus.Paused, root.CreatedAt.AddMinutes(1)));

        Assert.True(paused.Enabled);
        Assert.Equal(IndexRootStatus.Paused, paused.Status);
        Assert.Equal(root.PolicyRevision, paused.PolicyRevision);
        Assert.Equal(root.IndexRevision + 1, paused.IndexRevision);
        Assert.Equal("pausefixturetoken", await ScalarTextAsync(factory, "SELECT extracted_text FROM file_contents;"));
        Assert.Equal(1, await ScalarAsync(factory,
            "SELECT count(*) FROM file_contents_fts WHERE file_contents_fts MATCH 'pausefixturetoken';"));
        Assert.Equal(2, await ScalarAsync(factory,
            "SELECT count(*) FROM index_jobs WHERE status = 'cancelled' AND completed_at IS NOT NULL;"));
        Assert.Equal(0, await ScalarAsync(factory,
            "SELECT count(*) FROM index_jobs WHERE status IN ('queued', 'running') OR lease_owner IS NOT NULL OR lease_until IS NOT NULL;"));
    }

    [Fact]
    public async Task RejectsMalformedPathsDisplayNamesAndUtcTimestamps()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);

        await Assert.ThrowsAsync<FormatException>(() => repository.AddAsync(CreateRegistration(path: @"C:\..")));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.AddAsync(CreateRegistration(displayName: " ")));
        await Assert.ThrowsAsync<FormatException>(
            () => repository.AddAsync(CreateRegistration(path: @"C:\Synthetic\" + '\uD800')));
        await Assert.ThrowsAsync<ArgumentException>(
            () => repository.AddAsync(CreateRegistration(displayName: "Invalid " + '\uD800')));
        Assert.Throws<FormatException>(() => UtcTimestamp.Parse("2026-02-30T00:00:00.000Z"));
        Assert.Throws<FormatException>(() => UtcTimestamp.Parse("2026-01-01T03:00:00+03:00"));
    }

    [Fact]
    public async Task NormalizesUnicodeKeysWithoutCultureOrCompositionChanges()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;

        try
        {
            CultureInfo turkish = CultureInfo.GetCultureInfo("tr-TR");
            CultureInfo.CurrentCulture = turkish;
            CultureInfo.CurrentUICulture = turkish;

            IndexRoot istanbul = await repository.AddAsync(CreateRegistration(@"C:\Synthetic\istanbul"));
            Assert.Equal(istanbul, await repository.AddAsync(CreateRegistration(@"C:\SYNTHETIC\ISTANBUL")));
            Assert.Equal(@"C:\Synthetic\istanbul", istanbul.Path);
            Assert.Equal(@"C:\SYNTHETIC\ISTANBUL", istanbul.PathKey);

            const string nfcPath = @"C:\Synthetic\" + "Caf\u00E9";
            const string nfdPath = @"C:\Synthetic\" + "Cafe\u0301";
            IndexRoot nfc = await repository.AddAsync(CreateRegistration(nfcPath, directoryIdentity: "directory-2"));
            IndexRoot nfd = await repository.AddAsync(CreateRegistration(nfdPath, directoryIdentity: "directory-3"));
            Assert.NotEqual(nfc.Id, nfd.Id);
            Assert.Equal(nfcPath, nfc.Path);
            Assert.Equal(nfdPath, nfd.Path);
            Assert.Equal(@"C:\SYNTHETIC\" + "CAF\u00C9", nfc.PathKey);
            Assert.Equal(@"C:\SYNTHETIC\" + "CAFE\u0301", nfd.PathKey);

            const string pathPrefix = @"C:\Synthetic\";
            const string supplementaryName = "\U0001F4C1 Files";
            const string supplementaryPath = pathPrefix + supplementaryName;
            const string directoryIdentity = "directory-4-e\u0301";
            IndexRoot supplementary = await repository.AddAsync(
                CreateRegistration(supplementaryPath, displayName: supplementaryName, directoryIdentity: directoryIdentity));
            IndexRoot stored = Assert.IsType<IndexRoot>(await repository.GetByIdAsync(supplementary.Id));
            Assert.True(char.IsSurrogatePair(stored.Path, pathPrefix.Length));
            Assert.Equal(supplementaryPath, stored.Path);
            Assert.Equal(@"C:\SYNTHETIC\" + "\U0001F4C1" + " FILES", stored.PathKey);
            Assert.Equal(supplementaryName, stored.DisplayName);
            Assert.Equal(directoryIdentity, stored.DirectoryIdentity);
            Assert.Equal([istanbul, nfc, nfd, stored], await repository.ListAsync());
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task RejectsNonPositiveRootIds(long id)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot root = await repository.AddAsync(CreateRegistration());
        DateTimeOffset later = root.UpdatedAt.AddMinutes(1);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("id", () => repository.GetByIdAsync(id));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("id", () => repository.UpdateDetailsAsync(id, "Renamed", later));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("id",
            () => repository.UpdateStateAsync(id, enabled: true, IndexRootStatus.Ready, later));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("id", () => repository.RemoveAsync(id));

        Assert.Equal(root, Assert.Single(await repository.ListAsync()));
    }

    [Theory]
    [InlineData(nameof(IndexRootRegistration.DisplayName), "null")]
    [InlineData(nameof(IndexRootRegistration.VolumeIdentity), "null")]
    [InlineData(nameof(IndexRootRegistration.DirectoryIdentity), "null")]
    [InlineData(nameof(IndexRootRegistration.DisplayName), "too-long")]
    [InlineData(nameof(IndexRootRegistration.VolumeIdentity), "too-long")]
    [InlineData(nameof(IndexRootRegistration.DirectoryIdentity), "too-long")]
    [InlineData(nameof(IndexRootRegistration.DisplayName), "too-many-code-units")]
    [InlineData(nameof(IndexRootRegistration.VolumeIdentity), "too-many-code-units")]
    [InlineData(nameof(IndexRootRegistration.DirectoryIdentity), "too-many-code-units")]
    [InlineData(nameof(IndexRootRegistration.VolumeIdentity), "whitespace")]
    [InlineData(nameof(IndexRootRegistration.DisplayName), "control")]
    [InlineData(nameof(IndexRootRegistration.VolumeIdentity), "lone-low-surrogate")]
    [InlineData(nameof(IndexRootRegistration.DirectoryIdentity), "reversed-surrogates")]
    public async Task RejectsMalformedIdentityAndDisplayName(string field, string input)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        int maximumLength = field == nameof(IndexRootRegistration.DisplayName) ? 256 : 1024;
        string? value = CreateMalformedText(input, maximumLength);
        IndexRootRegistration valid = CreateRegistration();
        IndexRootRegistration invalid = field switch
        {
            nameof(IndexRootRegistration.DisplayName) => valid with { DisplayName = value! },
            nameof(IndexRootRegistration.VolumeIdentity) => valid with { VolumeIdentity = value! },
            nameof(IndexRootRegistration.DirectoryIdentity) => valid with { DirectoryIdentity = value! },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        await Assert.ThrowsAsync<ArgumentException>(field, () => repository.AddAsync(invalid));
        Assert.Empty(await repository.ListAsync());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("whitespace")]
    [InlineData("too-long")]
    [InlineData("too-many-code-units")]
    [InlineData("control")]
    [InlineData("lone-high-surrogate")]
    [InlineData("reversed-surrogates")]
    public async Task RejectsMalformedDisplayNameOnUpdate(string input)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRoot root = await repository.AddAsync(CreateRegistration());
        string? value = CreateMalformedText(input, 256);

        await Assert.ThrowsAsync<ArgumentException>("displayName",
            () => repository.UpdateDetailsAsync(root.Id, value!, root.UpdatedAt.AddMinutes(1)));

        Assert.Equal(root, await repository.GetByIdAsync(root.Id));
    }

    [Fact]
    public async Task AcceptsDisplayNameAndIdentityAtMaximumLengths()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        string identitySuffix = RepeatFolderSymbol(511);
        IndexRootRegistration registration = CreateRegistration(
            displayName: RepeatFolderSymbol(128),
            volumeIdentity: "v-" + identitySuffix,
            directoryIdentity: "d-" + identitySuffix);

        IndexRoot added = await repository.AddAsync(registration);

        IndexRoot stored = Assert.Single(await repository.ListAsync());
        Assert.Equal(added.Id, stored.Id);
        Assert.Equal(registration.DisplayName, stored.DisplayName);
        Assert.Equal(registration.VolumeIdentity, stored.VolumeIdentity);
        Assert.Equal(registration.DirectoryIdentity, stored.DirectoryIdentity);

        string newName = "r-" + RepeatFolderSymbol(127);
        IndexRoot renamed = Assert.IsType<IndexRoot>(
            await repository.UpdateDetailsAsync(stored.Id, newName, stored.UpdatedAt.AddMinutes(1)));
        Assert.Equal(newName, renamed.DisplayName);
        Assert.Equal(renamed, await repository.GetByIdAsync(stored.Id));
    }

    [Theory]
    [InlineData("created_at", "2026-02-30T00:00:00.000Z")]
    [InlineData("created_at", "abcd-ef-ghTij:kl:mn.opqZ")]
    [InlineData("created_at", "2026-01-01T25:00:00.000Z")]
    [InlineData("updated_at", "2026-02-30T00:00:00.000Z")]
    [InlineData("updated_at", "abcd-ef-ghTij:kl:mn.opqZ")]
    [InlineData("updated_at", "2026-01-01T25:00:00.000Z")]
    [InlineData("last_scan_at", "2026-02-30T00:00:00.000Z")]
    [InlineData("last_scan_at", "abcd-ef-ghTij:kl:mn.opqZ")]
    [InlineData("last_scan_at", "2026-01-01T25:00:00.000Z")]
    public async Task RejectsMalformedStoredTimestamps(string column, string invalidTimestamp)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        IndexRootRegistration registration = CreateRegistration();
        IndexRoot root = await repository.AddAsync(registration);
        (string corrupt, string read) = column switch
        {
            "created_at" => ("UPDATE index_roots SET created_at = $value WHERE id = $id;",
                "SELECT created_at FROM index_roots WHERE id = $id;"),
            "updated_at" => ("UPDATE index_roots SET updated_at = $value WHERE id = $id;", RootUpdatedAtSql),
            "last_scan_at" => ("UPDATE index_roots SET last_scan_at = $value WHERE id = $id;",
                "SELECT last_scan_at FROM index_roots WHERE id = $id;"),
            _ => throw new ArgumentOutOfRangeException(nameof(column)),
        };
        await ExecuteWriterAsync(factory, corrupt, ("$id", root.Id), ("$value", invalidTimestamp));

        DateTimeOffset later = root.UpdatedAt.AddMinutes(1);
        IndexRootReadException readError = await Assert.ThrowsAsync<IndexRootReadException>(
            () => repository.GetByIdAsync(root.Id));
        Assert.IsType<FormatException>(readError.InnerException);
        await Assert.ThrowsAsync<FormatException>(() => repository.ListAsync());
        await Assert.ThrowsAsync<FormatException>(() => repository.AddAsync(registration));
        await Assert.ThrowsAsync<FormatException>(() => repository.UpdateDetailsAsync(root.Id, "Renamed", later));
        await Assert.ThrowsAsync<FormatException>(
            () => repository.UpdateStateAsync(root.Id, enabled: true, IndexRootStatus.Ready, later));

        Assert.Equal(invalidTimestamp, await ScalarTextAsync(factory, read, ("$id", root.Id)));
        Assert.Equal(1, await ScalarAsync(factory, "SELECT count(*) FROM index_roots;"));
        Assert.Equal(1, await ScalarAsync(factory,
            """
            SELECT count(*) FROM index_roots WHERE id = $id AND display_name = $name
                AND enabled = 0 AND status = 'pending' AND policy_revision = 1 AND index_revision = 0;
            """,
            ("$id", root.Id), ("$name", root.DisplayName)));

        Assert.True(await repository.RemoveAsync(root.Id));
        Assert.Empty(await repository.ListAsync());
    }

    [Fact]
    public async Task CanceledInsertDoesNotCreateRoot()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository repository = new(factory);
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => repository.AddAsync(CreateRegistration(), cancellation.Token));

        Assert.Empty(await repository.ListAsync());
    }

    private static IndexRootRegistration CreateRegistration(
        string path = @"C:\Synthetic",
        string displayName = "Synthetic root",
        string volumeIdentity = "volume-1",
        string directoryIdentity = "directory-1")
    {
        return new(
            path,
            displayName,
            volumeIdentity,
            directoryIdentity,
            DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", CultureInfo.InvariantCulture));
    }

    private static string? CreateMalformedText(string input, int maximumLength)
    {
        // Unpaired surrogates do not survive encoding as attribute string arguments.
        string? value = input switch
        {
            "null" => null,
            "too-long" => new string('x', maximumLength + 1),
            "too-many-code-units" => RepeatFolderSymbol(maximumLength / 2) + "x",
            "whitespace" => " ",
            "control" => "name\u0001",
            "lone-high-surrogate" => new string(['x', '\uD800']),
            "lone-low-surrogate" => new string(['x', '\uDC00']),
            "reversed-surrogates" => new string(['\uDC00', '\uD800']),
            _ => throw new ArgumentOutOfRangeException(nameof(input)),
        };
        if (input == "lone-high-surrogate")
        {
            Assert.NotNull(value);
            Assert.True(char.IsHighSurrogate(value[^1]));
        }
        else if (input == "lone-low-surrogate")
        {
            Assert.NotNull(value);
            Assert.Equal('x', value[0]);
            Assert.True(char.IsLowSurrogate(value[1]));
        }
        else if (input == "reversed-surrogates")
        {
            Assert.NotNull(value);
            Assert.True(char.IsLowSurrogate(value[0]));
            Assert.True(char.IsHighSurrogate(value[1]));
        }

        return value;
    }

    private static string RepeatFolderSymbol(int count) => string.Concat(Enumerable.Repeat("\U0001F4C1", count));

    private static async Task<SqliteConnectionFactory> CreateMigratedFactoryAsync(string path)
    {
        SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        return factory;
    }

    private static Task SeedIndexedContentAsync(SqliteConnection connection, IndexRoot root, long fileId, string text)
    {
        return ExecuteAsync(
            connection,
            """
            INSERT INTO file_entries (id, root_id, relative_path, path_key, parent_path_key, name, extension,
                                      entry_type, size_bytes, created_at_fs, modified_at_fs, last_seen_at,
                                      extraction_status, indexing_status)
            VALUES ($file_id, $root_id, 'note.txt', 'NOTE.TXT', '', 'note.txt', '.txt', 'file', $length,
                    $timestamp, $timestamp, $timestamp, 'extracted', 'indexed');
            INSERT INTO file_contents
            VALUES ($file_id, 1, $text, 'plain-text', '1', $timestamp, $length);
            """,
            ("$file_id", fileId),
            ("$root_id", root.Id),
            ("$text", text),
            ("$length", text.Length),
            ("$timestamp", UtcTimestamp.Format(root.CreatedAt)));
    }

    private static async Task<T[]> RunQueuedWritesAsync<T>(
        SqliteConnectionFactory factory, int count, Func<int, CancellationToken, Task<T>> write)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        Task<T>[] writes;
        bool allQueued;
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync(deadline.Token))
        {
            writes = Enumerable.Range(0, count).Select(index => write(index, deadline.Token)).ToArray();
            allQueued = writes.All(task => !task.IsCompleted);
        }

        // Give canceled writes time to release their leases before the hard timeout.
        T[] results = await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(allQueued, "All writes must wait until the held writer lease is released.");
        return results;
    }

    private static Task SeedClientSessionAsync(SqliteConnection connection, DateTimeOffset startedAt)
    {
        return ExecuteAsync(
            connection,
            """
            INSERT INTO mcp_clients (profile_id, display_name, capability_sha256, enabled, created_at)
            VALUES ($profile_id, 'Synthetic client', zeroblob(32), 1, $timestamp);
            INSERT INTO agent_sessions (id, client_id, owner_sid, started_at, last_seen_at)
            VALUES ($session_id, last_insert_rowid(), 'S-1-5-21-0-0-0-1001', $timestamp, $timestamp);
            """,
            ("$profile_id", FixtureProfileId),
            ("$session_id", FixtureSessionId),
            ("$timestamp", UtcTimestamp.Format(startedAt)));
    }

    private static Task SeedDependentsAsync(SqliteConnection connection, IndexRoot root, string term)
    {
        Assert.True(root.Enabled);
        return ExecuteAsync(
            connection,
            """
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension,
                                      entry_type, size_bytes, created_at_fs, modified_at_fs, last_seen_at,
                                      extraction_status, indexing_status)
            VALUES ($root_id, 'note.txt', 'NOTE.TXT', '', 'note.txt', '.txt', 'file', $length,
                    $timestamp, $timestamp, $timestamp, 'extracted', 'indexed');
            INSERT INTO file_contents (file_id, file_revision, extracted_text, extractor, extractor_version,
                                        extracted_at, content_length)
            VALUES (last_insert_rowid(), 1, $term, 'plain-text', '1', $timestamp, $length);
            INSERT INTO scan_runs (root_id, generation, scan_type, status, started_at, completed_at)
            VALUES ($root_id, 1, 'initial', 'completed', $timestamp, $timestamp);
            INSERT INTO index_jobs (root_id, job_type, dedupe_key, status, created_at, next_attempt_at,
                                    expected_policy_revision)
            VALUES ($root_id, 'scan', 'queued-scan', 'queued', $timestamp, $timestamp, $revision);
            INSERT INTO excluded_paths (root_id, relative_path, path_key, created_at)
            VALUES ($root_id, 'excluded', 'EXCLUDED', $timestamp);
            INSERT INTO pending_operations (root_id, requested_by_session, operation_type, payload_json,
                                            status, requested_at, expires_at)
            VALUES ($root_id, $session_id, 'synthetic-operation', '{}', 'pending_approval', $timestamp, $expiry);
            INSERT INTO client_root_grants (client_id, root_id, allow_metadata, allow_content, granted_at)
            SELECT client_id, $root_id, 1, 1, $timestamp FROM agent_sessions WHERE id = $session_id;
            INSERT INTO audit_events (client_id, session_id, root_id, operation, outcome, correlation_id, created_at)
            SELECT client_id, id, $root_id, 'synthetic-query', 'allowed', $correlation_id, $timestamp
            FROM agent_sessions WHERE id = $session_id;
            """,
            ("$root_id", root.Id),
            ("$term", term),
            ("$length", term.Length),
            ("$timestamp", UtcTimestamp.Format(root.UpdatedAt)),
            ("$expiry", UtcTimestamp.Format(root.UpdatedAt.AddMinutes(1))),
            ("$revision", root.PolicyRevision),
            ("$session_id", FixtureSessionId),
            ("$correlation_id", Guid.NewGuid().ToString("D")));
    }

    private static async Task<(long FileId, long AuditId)> ReadDependentIdsAsync(
        SqliteConnectionFactory factory, long rootId)
    {
        return (
            await ScalarAsync(factory, "SELECT id FROM file_entries WHERE root_id = $root_id;", ("$root_id", rootId)),
            await ScalarAsync(factory, "SELECT id FROM audit_events WHERE root_id = $root_id;", ("$root_id", rootId)));
    }

    private static async Task AssertDependentCountsAsync(
        SqliteConnectionFactory factory, long rootId, long fileId, long count)
    {
        (string Name, object Value) root = ("$root_id", rootId);
        Assert.Equal(count, await ScalarAsync(factory, "SELECT count(*) FROM file_entries WHERE root_id = $root_id;", root));
        Assert.Equal(count, await ScalarAsync(factory, "SELECT count(*) FROM file_contents WHERE file_id = $file_id;",
            ("$file_id", fileId)));
        Assert.Equal(count, await ScalarAsync(factory, "SELECT count(*) FROM scan_runs WHERE root_id = $root_id;", root));
        Assert.Equal(count, await ScalarAsync(factory, "SELECT count(*) FROM index_jobs WHERE root_id = $root_id;", root));
        Assert.Equal(count, await ScalarAsync(factory, "SELECT count(*) FROM excluded_paths WHERE root_id = $root_id;", root));
        Assert.Equal(count, await ScalarAsync(factory, "SELECT count(*) FROM pending_operations WHERE root_id = $root_id;", root));
        Assert.Equal(count, await ScalarAsync(factory, "SELECT count(*) FROM client_root_grants WHERE root_id = $root_id;", root));
    }

    private static async Task ExecuteWriterAsync(
        SqliteConnectionFactory factory,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        await ExecuteAsync(writer.Connection, sql, parameters);
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        ConfigureCommand(command, sql, parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static void ConfigureCommand(
        SqliteCommand command, string sql, (string Name, object Value)[] parameters)
    {
        command.CommandText = sql;
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
    }

    private static Task<long> ScalarAsync(
        SqliteConnectionFactory factory, string sql, params (string Name, object Value)[] parameters) =>
        ReadScalarAsync<long>(factory, sql, parameters);

    private static Task<string> ScalarTextAsync(
        SqliteConnectionFactory factory, string sql, params (string Name, object Value)[] parameters) =>
        ReadScalarAsync<string>(factory, sql, parameters);

    private static async Task<T> ReadScalarAsync<T>(
        SqliteConnectionFactory factory, string sql, (string Name, object Value)[] parameters)
    {
        await using SqliteConnectionLease lease = await factory.OpenReaderAsync();
        await using SqliteCommand command = lease.Connection.CreateCommand();
        ConfigureCommand(command, sql, parameters);
        return Assert.IsType<T>(await command.ExecuteScalarAsync());
    }

    private sealed class UnexpectedTreeReader : IEnrolledTreeReader
    {
        public IEnrolledTreeCursor Open(IndexRoot root, RootExclusionSnapshot exclusions, int maximumDepth, RootEnumerationMode mode) =>
            throw new InvalidOperationException("An unreadable root must not be opened.");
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
