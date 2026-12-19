using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.FtsAssertions;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class SqliteIndexRootRepositoryTests
{
    [Fact]
    public async Task FirstSettingWritesSerializeAndTheWinnerSurvivesReopen()
    {
        using TemporaryDirectory directory = new();
        LocalIndexSettings saved;
        using (SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path))
        {
            IpcCredential credential = await SeedControlAsync(factory);
            SqliteLocalSettingsRepository settings = new(factory);
            Assert.Equal(LocalIndexSettings.Default, (await settings.ReadAsync(default)).Settings);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            LocalSettingsWrite[] edits = await Task.WhenAll(new[] { 45, 90 }.Select(minutes => Task.Run(() =>
                settings.SaveAsync(minutes, Guid.Empty, false, credential, now, default))));
            var winner = Assert.Single(edits, static edit => edit.Committed);
            Assert.Single(edits, static edit => edit.State.Status == LocalSettingsStatus.Conflict);
            saved = Assert.IsType<LocalIndexSettings>(winner.State.Settings);
            Assert.NotEqual(Guid.Empty, saved.Revision);
            Assert.Equal(LocalSettingsStatus.Conflict,
                (await settings.SaveAsync(saved.IntervalMinutes, Guid.Empty, false, credential, now, default)).State.Status);
            LocalSettingsWrite noop = await settings.SaveAsync(saved.IntervalMinutes, saved.Revision, false, credential, now, default);
            Assert.False(noop.Committed);
            Assert.Equal(saved, noop.State.Settings);
        }

        using SqliteConnectionFactory reopened = await CreateMigratedFactoryAsync(directory.Path);
        Assert.Equal(saved, (await new SqliteLocalSettingsRepository(reopened).ReadAsync(default)).Settings);
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"intervalMinutes":10,"revision":"22222222-2222-2222-2222-222222222222"}""", LocalSettingsStatus.Malformed)]
    [InlineData("""{"schemaVersion":1,"intervalMinutes":40,"intervalMinutes":41,"revision":"22222222-2222-2222-2222-222222222222"}""", LocalSettingsStatus.Malformed)]
    [InlineData("""{"schemaVersion":1,"intervalMinutes":40,"revision":"22222222-2222-2222-2222-222222222222","unknown":true}""", LocalSettingsStatus.Malformed)]
    [InlineData("""{"schemaVersion":1}""", LocalSettingsStatus.Malformed)]
    [InlineData("""{"schemaVersion":1,"schemaVersion":2}""", LocalSettingsStatus.Unsupported)]
    [InlineData("""{"schemaVersion":2,"other":true}""", LocalSettingsStatus.Unsupported)]
    [InlineData("""{"intervalMinutes":40}""", LocalSettingsStatus.Unsupported)]
    [InlineData("""{"schemaVersion":1,"\uD800":0}""", LocalSettingsStatus.Unsupported)]
    public async Task OnlyIdentifiableMalformedV1SettingsCanBeReset(string json, LocalSettingsStatus status)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteLocalSettingsRepository settings = new(factory);
        IpcCredential credential = await SeedControlAsync(factory);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.False((await settings.SaveAsync(null, null, true, credential, now, default)).Committed);
        await ExecuteWriterAsync(factory, "INSERT INTO settings (name, value_json, updated_at) VALUES ($key, $json, $now);",
            ("$key", SqliteLocalSettingsRepository.Key), ("$json", json), ("$now", UtcTimestamp.Format(now)));
        Assert.Equal(new(status), await settings.ReadAsync(default));
        Assert.Equal(status, (await settings.SaveAsync(45, Guid.Empty, false, credential, now, default)).State.Status);

        LocalSettingsWrite reset = await settings.SaveAsync(null, null, true, credential, now, default);
        if (status == LocalSettingsStatus.Malformed)
        {
            Assert.True(reset.Committed);
            var repaired = Assert.IsType<LocalIndexSettings>(reset.State.Settings);
            Assert.Equal(30, repaired.IntervalMinutes);
            Assert.NotEqual(Guid.Empty, repaired.Revision);
            Assert.Equal(LocalSettingsStatus.Conflict,
                (await settings.SaveAsync(null, null, true, credential, now, default)).State.Status);
        }
        else
        {
            Assert.False(reset.Committed);
            Assert.Equal(json, await ScalarTextAsync(factory, "SELECT value_json FROM settings;"));
        }
    }

    [Fact]
    public async Task OwnerReadsDoNotTreatAnUnavailableTableAsMalformedData()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository roots = new(factory);
        IndexRoot root = await roots.AddAsync(CreateRegistration());
        await ExecuteWriterAsync(factory, "ALTER TABLE excluded_paths RENAME TO synthetic_unavailable_paths; DROP TABLE settings;");

        await Assert.ThrowsAsync<SqliteException>(() => roots.ReadOwnerPolicyAsync(root.Id, default));
        Assert.Equal(new LocalSettingsRead(LocalSettingsStatus.Unavailable),
            await new SqliteLocalSettingsRepository(factory).ReadAsync(default));
    }

    [Fact]
    public async Task PolicyCommitRechecksCredentialAndRollsBackWhenMarkerCannotBeAdmitted()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository roots = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        IpcCredential credential = await SeedControlAsync(factory);
        IndexRoot initial = await roots.AddAsync(CreateRegistration());
        IndexRoot ready = Assert.IsType<IndexRoot>(
            await roots.UpdateStateAsync(initial.Id, true, IndexRootStatus.Ready, initial.CreatedAt));
        FileEntry file = await entries.UpsertAsync(initial.Id, new("record.txt", IndexEntryType.File, 1,
            initial.CreatedAt, initial.CreatedAt, initial.CreatedAt));
        await SqliteFileEntryRepositoryTests.SetCurrentContentAsync(factory, file, "owneredit");
        FileEntry indexed = Assert.IsType<FileEntry>(await entries.GetByIdAsync(initial.Id, file.Id));
        SqliteIndexJobRepository jobs = new(factory, new RootTreeEnumeratorTests.TestClock(initial.CreatedAt));
        Assert.Equal(PathBatchOutcome.Queued,
            await jobs.TryEnqueuePathsAsync(ready.Id, ready.PolicyRevision, ["RECORD.TXT"], initial.CreatedAt, default));
        long staleJobId = await ScalarAsync(factory, "SELECT job_id FROM path_recheck_jobs;");
        IndexRoot root = Assert.IsType<IndexRoot>(
            await roots.UpdateStateAsync(initial.Id, true, IndexRootStatus.Error, initial.CreatedAt));
        RootExclusionRules rule = new([new("Record.txt", false)]);
        await ExecuteWriterAsync(factory, "UPDATE mcp_clients SET credential_generation = credential_generation + 1;");
        Assert.Equal(OwnerPolicyStatus.Denied, (await ReplaceAsync(root, rule)).Status);
        Assert.Equal(LocalSettingsStatus.Denied, (await new SqliteLocalSettingsRepository(factory)
            .SaveAsync(60, Guid.Empty, false, credential, root.CreatedAt, default)).State.Status);
        credential = await ReadControlAsync(factory);
        await ExecuteWriterAsync(factory,
            """
            CREATE TRIGGER synthetic_reject_marker BEFORE INSERT ON index_jobs WHEN new.job_type = 'reconcile'
            BEGIN SELECT RAISE(IGNORE); END;
            """);
        Assert.Equal(OwnerPolicyStatus.AdmissionFailed, (await ReplaceAsync(root, rule)).Status);
        Assert.Equal(root, await roots.GetByIdAsync(root.Id));
        Assert.Empty(Assert.IsType<RootExclusionRules>((await roots.ReadOwnerPolicyAsync(root.Id, default)).Rules).Rules);
        Assert.Equal(indexed, await entries.GetByIdAsync(root.Id, file.Id));
        Assert.Equal([file.Id], await FtsRowIdsAsync(factory, "owneredit"));
        await AssertFtsIntegrityAsync(factory);
        Assert.Equal("queued", await ReadPathJobStatusAsync());
        Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM index_jobs WHERE dedupe_key = 'root-reconcile';"));
        await ExecuteWriterAsync(factory, "DROP TRIGGER synthetic_reject_marker;");
        Assert.Equal(OwnerPolicyStatus.Queued, (await ReplaceAsync(root, rule)).Status);
        IndexRoot updated = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(root.Id));
        Assert.Equal(root.PolicyRevision + 1, updated.PolicyRevision);
        Assert.Equal(root.IndexRevision + 1, updated.IndexRevision);
        Assert.Empty(await FtsRowIdsAsync(factory, "owneredit"));
        Assert.Equal("cancelled", await ReadPathJobStatusAsync());
        Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM path_recheck_jobs;"));
        FileEntry excluded = Assert.IsType<FileEntry>(await entries.GetByIdAsync(root.Id, file.Id));
        Assert.Equal(FileEntryIndexingStatus.Excluded, excluded.IndexingStatus);
        Assert.Null(excluded.Sha256);
        Assert.Equal(updated.PolicyRevision, await ScalarAsync(factory,
            "SELECT expected_policy_revision FROM index_jobs WHERE status = 'queued' AND dedupe_key = 'root-reconcile';"));
        Assert.Equal(OwnerPolicyStatus.Conflict, (await ReplaceAsync(root, rule)).Status);
        Assert.Equal(OwnerPolicyStatus.Unchanged, (await ReplaceAsync(updated, new([new("RECORD.TXT", false)]))).Status);
        Assert.Equal(OwnerPolicyStatus.ConfirmationRequired, (await ReplaceAsync(updated, new([]))).Status);
        Assert.Equal(updated, await roots.GetByIdAsync(root.Id));
        await AssertFtsIntegrityAsync(factory);

        Task<string> ReadPathJobStatusAsync() => ScalarTextAsync(factory,
            "SELECT status FROM index_jobs WHERE id = $job;", ("$job", staleJobId));

        Task<OwnerPolicyWrite> ReplaceAsync(IndexRoot expected, RootExclusionRules replacement) =>
            roots.ReplaceOwnerPolicyAsync(expected, replacement, false, credential, root.CreatedAt, _ => false, default);
    }

    [Fact]
    public async Task OwnerPolicyCapsDistinctLiveTransitionsForBothDirections()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await CreateMigratedFactoryAsync(directory.Path);
        SqliteIndexRootRepository roots = new(factory);
        IpcCredential credential = await SeedControlAsync(factory);
        IndexRoot root = await roots.AddAsync(CreateRegistration());
        string stamp = UtcTimestamp.Format(root.CreatedAt);
        int cap = SqliteIndexRootRepository.MaximumOwnerTransitions;
        await ExecuteWriterAsync(factory,
            """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i <= $cap)
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension, entry_type,
                created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status)
            SELECT $id, 'Cache\Nested\file-' || i, 'CACHE\NESTED\FILE-' || i, 'CACHE\NESTED', 'file-' || i, '', 'file',
                $stamp, $stamp, $stamp, 'pending', 'pending' FROM n;
            """, ("$id", root.Id), ("$cap", cap), ("$stamp", stamp));
        IndexPathExclusion exact = new(@"Cache\Nested\file-1", false);
        IndexPathExclusion ancestor = new("Cache", true);
        RootExclusionRules broad = new([ancestor, exact]);
        Assert.Equal(OwnerPolicyStatus.Limit, (await ReplaceAsync(broad)).Status);
        Assert.Equal(root, await roots.GetByIdAsync(root.Id));
        Assert.Equal(0, await CountExcludedAsync());
        Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM excluded_paths;"));

        await ExecuteWriterAsync(factory, "UPDATE file_entries SET is_deleted = 1, deleted_at = $stamp WHERE path_key = $key;",
            ("$stamp", stamp), ("$key", $@"CACHE\NESTED\FILE-{cap + 1}"));
        Assert.Equal(OwnerPolicyStatus.Deferred, (await ReplaceAsync(broad)).Status);
        Assert.Equal(cap, await CountExcludedAsync());
        root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(root.Id));

        await ExecuteWriterAsync(factory,
            "UPDATE file_entries SET is_deleted = 0, deleted_at = NULL, indexing_status = 'excluded' WHERE path_key = $key;",
            ("$key", $@"CACHE\NESTED\FILE-{cap + 1}"));

        RootExclusionRules nested = new([ancestor, exact, new(@"Cache\Nested", true)]);
        Assert.Empty(SqliteIndexRootRepository.PlanOwnerTransitionRanges(broad, nested));
        Assert.Empty(SqliteIndexRootRepository.PlanOwnerTransitionRanges(nested, broad));
        Assert.Equal(OwnerPolicyStatus.Deferred, (await ReplaceAsync(nested)).Status);
        root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(root.Id));
        Assert.Equal(OwnerPolicyStatus.ConfirmationRequired, (await ReplaceAsync(broad, confirmExpansion: false)).Status);
        Assert.Equal(OwnerPolicyStatus.Deferred, (await ReplaceAsync(broad)).Status);
        root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(root.Id));

        Assert.Equal(OwnerPolicyStatus.Limit, (await ReplaceAsync(new([]))).Status);
        Assert.Equal(root, await roots.GetByIdAsync(root.Id));
        Assert.Equal(cap + 1, await CountExcludedAsync());
        Assert.Equal(2, await ScalarAsync(factory, "SELECT count(*) FROM excluded_paths;"));

        Assert.Equal(OwnerPolicyStatus.Deferred, (await ReplaceAsync(new([exact]))).Status);
        Assert.Equal(1, await CountExcludedAsync());
        Assert.Equal(0, await ScalarAsync(factory, "SELECT count(*) FROM index_jobs;"));
        await AssertFtsIntegrityAsync(factory);

        Task<long> CountExcludedAsync() => ScalarAsync(factory, "SELECT count(*) FROM file_entries WHERE indexing_status = 'excluded';");
        Task<OwnerPolicyWrite> ReplaceAsync(RootExclusionRules rules, bool confirmExpansion = true) =>
            roots.ReplaceOwnerPolicyAsync(root, rules, confirmExpansion, credential, root.CreatedAt, _ => false, default);
    }

    private static async Task<IpcCredential> SeedControlAsync(SqliteConnectionFactory factory)
    {
        await SeedCredentialAsync(factory, IpcEndpoint.Control);
        return await ReadControlAsync(factory);
    }

    private static async Task<IpcCredential> ReadControlAsync(SqliteConnectionFactory factory) =>
        Assert.IsType<IpcCredential>(await new SqliteIpcAuthorizationReader(factory).FindCredentialAsync(ControlProfile, default));
}
