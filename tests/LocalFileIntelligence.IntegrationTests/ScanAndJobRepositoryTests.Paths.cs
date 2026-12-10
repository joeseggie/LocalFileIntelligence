using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class ScanAndJobRepositoryTests
{
    private const string PathKey = "NEW.TXT";
    private const string JobStatus = "SELECT status FROM index_jobs WHERE id = $id;";
    private const string JobDue = "SELECT next_attempt_at FROM index_jobs WHERE id = $id;";
    private const string JobError = "SELECT error_message FROM index_jobs WHERE id = $id;";
    private static readonly string PathDigest = new('a', 64);

    [Fact]
    public async Task VerifiedDirectoryAbsenceRetiresEligibleRowsAndMakesChildReplaysNoOps()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        SqliteFileEntryRepository files = new(fixture.Factory);
        FileEntry directory = await Add("A", IndexEntryType.Directory);
        FileEntry nested = await Add(@"A\B", IndexEntryType.Directory);
        FileEntry leaf = await Add(@"A\B\child.txt");
        FileEntry excluded = await Add(@"A\excluded.txt");
        FileEntry sibling = await Add(@"AA\child.txt");
        FileEntry other = await Add(@"A\B\child.txt", rootId: 2);
        await fixture.SeedContentAsync(leaf.Id, "retiredsynthetic");
        await fixture.SeedContentAsync(sibling.Id, "keptsynthetic");
        await fixture.SeedContentAsync(other.Id, "keptsynthetic");
        IndexRoot root = await roots.ReplaceExclusionsAsync(1, 1, [new(excluded.RelativePath, false)], clock.Now);
        Assert.Equal(FileEntryIndexingStatus.Excluded,
            (await files.TombstoneAsync(1, excluded.RelativePath, clock.Now))?.IndexingStatus);

        (PathRecheckLease lease, PathRecheckContext context) = await LeaseAsync(directory.RelativePath);
        PathRecheckResult absence = Result(lease, "A");
        await Assert.ThrowsAsync<ArgumentException>(() => jobs.SettlePathAsync(lease, context, absence with
        {
            Observation = Sample(),
        }, default));
        Assert.Equal(new(PathJobOutcome.LeaseLost, PathJobDisposition.NotSettled),
            await jobs.SettlePathAsync(lease with { Owner = "other-worker" }, context, absence, default));
        int reads = 0;
        clock.ReadUtc = () => ++reads >= 4 ? lease.LeaseUntil : clock.Now;
        Assert.Equal(new(PathJobOutcome.LeaseLost, PathJobDisposition.NotSettled),
            await jobs.SettlePathAsync(lease, context, absence, default));
        clock.ReadUtc = null;
        Assert.Equal("running", await fixture.ScalarTextAsync(JobStatus, lease.Id));
        Assert.Equal(1, await fixture.FtsMatchesAsync("retiredsynthetic"));
        await fixture.ExecuteAsync(
            """
            CREATE TRIGGER fail_retirement BEFORE UPDATE OF status ON index_jobs WHEN NEW.status = 'completed'
            BEGIN SELECT RAISE(ABORT, 'synthetic'); END;
            """);
        await Assert.ThrowsAsync<SqliteException>(() => jobs.SettlePathAsync(lease, context, absence, default));
        Assert.Equal(1, await fixture.FtsMatchesAsync("retiredsynthetic"));
        Assert.False((await files.GetByIdAsync(1, leaf.Id))?.IsDeleted);
        await fixture.ExecuteAsync("DROP TRIGGER fail_retirement;");
        Assert.Equal(new(PathJobOutcome.PathTombstoned, PathJobDisposition.Completed),
            await jobs.SettlePathAsync(lease, context, absence, default));
        Assert.Equal(root.IndexRevision + 1, (await roots.GetByIdAsync(1))?.IndexRevision);
        foreach (FileEntry original in new[] { directory, nested, leaf })
        {
            FileEntry tombstone = Assert.IsType<FileEntry>(await files.GetByIdAsync(1, original.Id));
            Assert.True(tombstone.IsDeleted);
            Assert.Equal(clock.Now, tombstone.DeletedAt);
            Assert.Equal(original.Revision + 1, tombstone.Revision);
            Assert.Null(tombstone.Sha256);
            Assert.Null(tombstone.LastIndexedAt);
        }
        Assert.False((await files.GetByIdAsync(1, excluded.Id))?.IsDeleted);
        Assert.Equal(0, await fixture.FtsMatchesAsync("retiredsynthetic"));
        Assert.Equal(2, await fixture.FtsMatchesAsync("keptsynthetic"));
        Assert.Empty(await files.ListChildrenAsync(1, @"A\B", null, 10));

        clock.Now = clock.Now.AddSeconds(1);
        (lease, context) = await LeaseAsync(leaf.RelativePath);
        Assert.Equal(new(PathJobOutcome.PathAbsent, PathJobDisposition.Completed),
            await jobs.SettlePathAsync(lease, context, Result(lease, "A"), default));
        Assert.Equal(clock.Now.AddSeconds(-1), (await files.GetByIdAsync(1, leaf.Id))?.DeletedAt);
        Assert.Equal(root.IndexRevision + 1, (await roots.GetByIdAsync(1))?.IndexRevision);
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM index_jobs WHERE dedupe_key = 'root-reconcile';"));
        await FtsAssertions.AssertFtsIntegrityAsync(fixture.Factory);

        Task<FileEntry> Add(string path, IndexEntryType type = IndexEntryType.File, long rootId = 1) =>
            files.UpsertAsync(rootId, new(path, type, type == IndexEntryType.File ? 1 : 0, StartTime, StartTime, StartTime));

        async Task<(PathRecheckLease, PathRecheckContext)> LeaseAsync(string path)
        {
            Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, root.PolicyRevision,
                [IndexEntryPath.NormalizeKey(path)], clock.Now, default));
            PathRecheckLease claimed = Assert.IsType<PathRecheckLease>(await Claim(jobs));
            return (claimed, Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(claimed, default)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AboveCapSubtreeQueuesOneMarkerWithoutRetiringAnyRow(bool textCap)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        SqliteFileEntryRepository files = new(fixture.Factory);
        await files.UpsertAsync(1, new("A", IndexEntryType.Directory, 0, StartTime, StartTime, StartTime));
        int count = textCap ? 3 : 129;
        await fixture.ExecuteAsync(
            """
            WITH RECURSIVE seq(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM seq WHERE i < $count)
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension,
                entry_type, created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status)
            SELECT 1, 'A\f' || i, 'A\F' || i, 'A', 'f' || i, '', 'file', $time, $time, $time, 'pending', 'pending'
            FROM seq;
            """, ("$count", count), ("$time", UtcTimestamp.Format(StartTime)));
        FileEntry leaf = Assert.IsType<FileEntry>(await files.GetByPathAsync(1, @"A\f1"));
        await fixture.SeedContentAsync(leaf.Id, "boundedterm");
        if (textCap)
        {
            for (int index = 2; index <= count; index++)
            {
                FileEntry large = Assert.IsType<FileEntry>(await files.GetByPathAsync(1, $@"A\f{index}"));
                await fixture.SeedContentAsync(large.Id, string.Concat(Enumerable.Repeat("syntheticpayload", 131_072)));
            }
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, 1, ["A"], clock.Now, default));
            PathRecheckLease lease = Assert.IsType<PathRecheckLease>(await Claim(jobs));
            PathRecheckContext context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(lease, default));
            Assert.Equal(new(PathJobOutcome.RootRecheckRequired, PathJobDisposition.Completed),
                await jobs.SettlePathAsync(lease, context, Result(lease, "A"), default));
        }
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM file_entries WHERE is_deleted = 1;"));
        Assert.Equal(1, await fixture.FtsMatchesAsync("boundedterm"));
        Assert.Equal(1, await fixture.ScalarAsync("SELECT count(*) FROM index_jobs WHERE dedupe_key = 'root-reconcile';"));
        TestReader gapped = new(i => i == 0 ? new RootEnumerationRecord.Gap(RootEnumerationGap.DepthLimit) : null);
        Assert.Equal(new ScanFinishResult(ScanStatus.Incomplete, ScanTerminalReason.CoverageGaps),
            (await CreateRunner(fixture.Factory, gapped).RunAsync(1, ScanType.Reconciliation, TestTimeout)).Finish);
        Assert.False((await files.GetByIdAsync(1, leaf.Id))?.IsDeleted);
        Assert.Equal(1, await fixture.FtsMatchesAsync("boundedterm"));
        object[][] plan = await fixture.ReadRowsAsync("EXPLAIN QUERY PLAN " + SqliteIndexJobRepository.RetirementDescendants,
            ("$root", 1), ("$key", "A"));
        Assert.Contains(plan, row => row[3] is string detail && detail.Contains("path_key>? AND path_key<?", StringComparison.Ordinal));
        await FtsAssertions.AssertFtsIntegrityAsync(fixture.Factory);
    }

    private static PathRecheckResult Result(PathRecheckLease lease, string missing) =>
        new(PathJobOutcome.PathTombstoned, Absence: new(lease.RootId, lease.PolicyRevision, lease.PathKey, missing, []));

    [Fact]
    public async Task PathsClaimOnceAndPublishAtomicallyWithoutLegacyOrReplaySideEffects()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        SqliteFileEntryRepository files = new(fixture.Factory);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        await jobs.TryEnqueueAsync(1, 1, clock.Now, default);
        Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, 1, [PathKey, PathKey], clock.Now, default));
        Assert.Null(await jobs.ClaimNextAsync(Worker, clock.Now, JobLease));
        PathRecheckLease claimed = Assert.IsType<PathRecheckLease>(Assert.Single(
            (await Task.WhenAll(Claim(jobs, "first"), Claim(jobs, "second"))).OfType<PathRecheckLease>()));
        Assert.Null(await jobs.ClaimNextAsync(Worker, clock.Now, JobLease));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            jobs.CompleteAsync(claimed.Id, claimed.Owner, claimed.Attempt, clock.Now));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            jobs.RetryAsync(claimed.Id, claimed.Owner, claimed.Attempt, clock.Now, clock.Now));

        PathRecheckContext context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(claimed, default));
        VerifiedPathObservation observed = Sample();
        PathRecheckResult result = new(PathJobOutcome.HashVerified, observed, PathDigest);
        await fixture.ExecuteAsync(
            """
            CREATE TRIGGER fail_path_settlement BEFORE UPDATE OF status ON index_jobs WHEN NEW.status = 'completed'
            BEGIN SELECT RAISE(ABORT, 'synthetic'); END;
            """);
        await Assert.ThrowsAsync<SqliteException>(() => jobs.SettlePathAsync(claimed, context, result, default));
        Assert.Null(await files.GetByPathAsync(1, PathKey));
        Assert.Equal("running", await fixture.ScalarTextAsync(JobStatus, claimed.Id));
        await fixture.ExecuteAsync("DROP TRIGGER fail_path_settlement;");

        Assert.Equal(new(PathJobOutcome.HashVerified, PathJobDisposition.Completed),
            await jobs.SettlePathAsync(claimed, context, result, default));
        FileEntry published = Assert.IsType<FileEntry>(await files.GetByPathAsync(1, PathKey));
        Assert.Equal(PathDigest, published.Sha256);
        long rootRevision = (await roots.GetByIdAsync(1))!.IndexRevision;
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs;"));
        Assert.DoesNotContain("NEW", await fixture.ScalarTextAsync("SELECT dedupe_key FROM index_jobs WHERE id = $id;", claimed.Id));

        clock.Now = clock.Now.AddSeconds(1);
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        PathRecheckLease replay = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        PathRecheckContext replayContext = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(replay, default));
        Assert.Equal(PathObservationGate.CurrentDigest, await jobs.CheckPathObservationAsync(replay, replayContext, observed, default));
        Assert.Equal(new(PathJobOutcome.HashCurrent, PathJobDisposition.Completed), await jobs.SettlePathAsync(replay, replayContext,
            new(PathJobOutcome.HashCurrent, observed), default));
        Assert.Equal(published, await files.GetByPathAsync(1, PathKey));
        Assert.Equal(rootRevision, (await roots.GetByIdAsync(1))!.IndexRevision);
    }

    [Fact]
    public async Task ExpiryAndStopPreserveNewerHintsEvenWithAQueuedRootMarker()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        await jobs.TryEnqueueAsync(1, 1, clock.Now, default);
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        PathRecheckLease old = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        clock.Now = old.LeaseUntil;
        PathRecheckLease second = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.Equal(old.Id, second.Id);
        Assert.Equal(2, second.Attempt);
        Assert.Equal(0, await fixture.ScalarAsync("SELECT successor FROM path_recheck_jobs;"));
        clock.Now = second.LeaseUntil;
        PathRecheckLease third = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.Equal(3, third.Attempt);
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        await fixture.ReopenAsync();
        jobs = new(fixture.Factory, clock);
        clock.Now = third.LeaseUntil;
        Assert.Equal(1, await jobs.RecoverExpiredLeasesAsync(clock.Now));
        Assert.Equal("failed", await fixture.ScalarTextAsync(JobStatus, third.Id));
        Assert.Equal("lease_expired", await fixture.ScalarTextAsync(JobError, third.Id));
        Assert.Null(await Claim(jobs));
        clock.Now = clock.Now.AddSeconds(60);
        PathRecheckLease successor = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.Equal(1, successor.Attempt);
        Assert.NotEqual(third.Id, successor.Id);
        Assert.Equal(new(PathJobOutcome.LeaseLost, PathJobDisposition.NotSettled),
            await jobs.SettlePathAsync(third, null, new(PathJobOutcome.Stopped), default));
        Assert.Equal(new(PathJobOutcome.Stopped, PathJobDisposition.Cancelled),
            await jobs.SettlePathAsync(successor, null, new(PathJobOutcome.Stopped), default));
        Assert.Equal("cancelled", await fixture.ScalarTextAsync(JobStatus, successor.Id));
        PathRecheckLease restarted = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.Equal(1, restarted.Attempt);
        Assert.NotEqual(successor.Id, restarted.Id);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("pause")]
    [InlineData("disable")]
    [InlineData("offline")]
    [InlineData("denied")]
    [InlineData("policy")]
    [InlineData("remove")]
    [InlineData("admin")]
    [InlineData("revision")]
    public async Task StalePathWorkCannotPublishAfterRevocationOrRevisionChanges(string change)
    {
        const string siblingKey = "OTHER.TXT";
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        SqliteFileEntryRepository files = new(fixture.Factory);
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey, siblingKey], clock.Now, default);
        PathRecheckLease claimed = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        PathRecheckContext context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(claimed, default));
        Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default));
        long sibling = Assert.IsType<long>(Assert.Single(Assert.Single(
            await fixture.ReadRowsAsync("SELECT job_id FROM path_recheck_jobs WHERE path_key = $key;", ("$key", siblingKey)))));
        switch (change)
        {
            case "error":
                await roots.UpdateStateAsync(1, true, IndexRootStatus.Error, clock.Now);
                Assert.Equal(PathBatchOutcome.RootQueued, await jobs.TryEnqueuePathsAsync(1, 1, ["ANOTHER.TXT"], clock.Now, default));
                break;
            case "pause":
                await roots.UpdateStateAsync(1, true, IndexRootStatus.Paused, clock.Now);
                break;
            case "disable":
                await roots.UpdateStateAsync(1, false, IndexRootStatus.Ready, clock.Now);
                break;
            case "offline":
                await roots.UpdateStateAsync(1, true, IndexRootStatus.Offline, clock.Now);
                break;
            case "denied":
                await roots.UpdateStateAsync(1, true, IndexRootStatus.AccessDenied, clock.Now);
                break;
            case "policy":
                await roots.ReplaceExclusionsAsync(1, 1, [new("Excluded", true)], clock.Now);
                break;
            case "remove":
                await roots.RemoveAsync(1);
                break;
            case "admin":
                await jobs.CancelAsync(claimed.Id, clock.Now);
                break;
            default:
                await files.UpsertAsync(1, new("new.txt", IndexEntryType.File, 1, clock.Now, clock.Now, clock.Now));
                break;
        }

        bool queued = change is "error" or "admin" or "revision";
        if (change == "remove")
        {
            Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM index_jobs WHERE id = $id;", sibling));
        }
        else
        {
            Assert.Equal(queued ? "queued" : "cancelled", await fixture.ScalarTextAsync(JobStatus, sibling));
        }

        Assert.Equal(queued ? 1 : 0, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE job_id = $id;", sibling));
        Assert.False(await jobs.IsPathCurrentAsync(claimed, context, default));
        Assert.Contains(await jobs.SettlePathAsync(claimed, context, new(PathJobOutcome.HashVerified, Sample(), PathDigest), default),
            new PathJobSettlement[]
            {
                new(PathJobOutcome.JobStale, PathJobDisposition.Cancelled),
                new(PathJobOutcome.LeaseLost, PathJobDisposition.NotSettled),
            });
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE job_id = $id;", claimed.Id));
        Assert.Equal(change == "revision" ? 1 : 0, (await fixture.ReadRowsAsync(
            "SELECT job_id FROM path_recheck_jobs WHERE path_key = $key;", ("$key", PathKey))).Length);
        Assert.Null((await files.GetByPathAsync(1, PathKey))?.Sha256);

        if (change == "policy")
        {
            IndexRoot current = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1));
            Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(
                1, current.PolicyRevision, [siblingKey], clock.Now, default));
            PathRecheckLease fresh = Assert.IsType<PathRecheckLease>(await Claim(jobs));
            Assert.NotEqual(sibling, fresh.Id);
            Assert.Equal(siblingKey, fresh.PathKey);
            Assert.Equal(current.PolicyRevision, fresh.PolicyRevision);
        }
        else if (change == "error")
        {
            Assert.Null(await Claim(jobs));
        }
    }

    [Fact]
    public async Task PathAdmissionDefersWholeBatchesAndReservesRootMarkers()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        await SeedPathRootCapacityAsync(fixture, clock.Now);
        string[] batch = Enumerable.Range(1, 32).Select(i => $"ITEM{i:D2}.TXT").ToArray();
        Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, 1, batch, clock.Now, default));
        Assert.NotNull(await Claim(jobs));
        Assert.Equal(PathBatchOutcome.CapacityDeferred, await jobs.TryEnqueuePathsAsync(1, 1, [batch[0], "EXTRA.TXT"], clock.Now, default));
        Assert.Equal(0, await fixture.ScalarAsync("SELECT sum(successor) FROM path_recheck_jobs;"));
        for (long root = 2; root <= 31; root++)
        {
            Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(root, 1, batch, clock.Now, default));
        }

        Assert.Equal(PathBatchOutcome.CapacityDeferred, await jobs.TryEnqueuePathsAsync(32, 1, batch, clock.Now, default));
        for (long root = 1; root <= 32; root++)
        {
            Assert.Equal(PathBatchOutcome.RootQueued,
                await jobs.TryEnqueuePathsAsync(root, 1, [@"DIR~1\FILE.TXT"], clock.Now, default));
        }

        Assert.Equal(992, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs;"));
        Assert.Equal(32, await fixture.ScalarAsync("SELECT count(*) FROM index_jobs WHERE dedupe_key = 'root-reconcile';"));
    }

    [Fact]
    public async Task ChangedPathBacksOffAndDoesNotDuplicateANewerHint()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        PathRecheckLease first = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        PathRecheckContext context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(first, default));
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        Assert.Equal(new(PathJobOutcome.FileChanged, PathJobDisposition.Completed),
            await jobs.SettlePathAsync(first, context, new(PathJobOutcome.FileChanged), default));
        Assert.Equal(1, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE automatic = 0 AND cooldown_seconds = 5;"));
        Assert.Null(await Claim(jobs));
        clock.Now = clock.Now.AddSeconds(5);
        var second = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.Equal(new(PathJobOutcome.FileChanged, PathJobDisposition.Completed),
            await jobs.SettlePathAsync(second, context, new(PathJobOutcome.FileChanged), default));
        Assert.Equal(1, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE automatic = 1 AND cooldown_seconds = 10;"));
    }

    [Fact]
    public async Task ActiveScanInvalidatesTheAttemptButPreservesOneRunningSuccessor()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        SqliteScanRunRepository scans = new(fixture.Factory);
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        PathRecheckLease old = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        PathRecheckContext beforeScan = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(old, default));
        Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default));
        ScanRepositoryProbe probe = new(scans)
        {
            Complete = async (evidence, time, token) =>
            {
                Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, 1, ["ANOTHER.TXT"], clock.Now, token));
                Assert.False(await jobs.IsPathCurrentAsync(old, beforeScan, token));
                Assert.Equal(new(PathJobOutcome.JobStale, PathJobDisposition.Cancelled), await jobs.SettlePathAsync(old, beforeScan,
                    new(PathJobOutcome.HashVerified, Sample(), PathDigest), token));
                Assert.Equal("cancelled", await fixture.ScalarTextAsync(JobStatus, old.Id));
                Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM file_entries WHERE path_key = 'NEW.TXT';"));
                Assert.Single(await fixture.ReadRowsAsync(
                    """
                    SELECT p.job_id FROM path_recheck_jobs AS p JOIN index_jobs AS j ON j.id = p.job_id
                    WHERE p.path_key = $key AND p.pacing_only = 0 AND j.status = 'queued';
                    """, ("$key", PathKey)));
                Assert.Null(await Claim(jobs));
                return await scans.CompleteAsync(evidence, time, token);
            },
        };

        var scan = await CreateRunner(fixture.Factory, new TestReader(_ => null), probe)
            .RunAsync(1, ScanType.Reconciliation, TestTimeout);
        Assert.Equal(new ScanFinishResult(ScanStatus.Completed, null), scan.Finish);
        Assert.Equal("ANOTHER.TXT", (await Claim(jobs))?.PathKey);
        PathRecheckLease successor = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.NotEqual(old.Id, successor.Id);
        Assert.Equal(PathKey, successor.PathKey);
        Assert.Equal(1, successor.Attempt);
        Assert.Null(await Claim(jobs));
    }

    [Fact]
    public async Task InconclusivePathWaitsUntilItsRootMarkerIsActuallyQueued()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        await jobs.TryEnqueueAsync(1, 1, clock.Now, default);
        long marker = await SeedLegacyRootLeaseAsync(fixture, clock.Now);
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        PathRecheckLease leased = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        PathRecheckContext context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(leased, default));
        Assert.Equal(new(PathJobOutcome.ReconciliationDeferred, PathJobDisposition.RetryScheduled),
            await jobs.SettlePathAsync(leased, context, new(PathJobOutcome.RootRecheckRequired), default));
        Assert.Equal("queued", await fixture.ScalarTextAsync(JobStatus, leased.Id));
        Assert.Equal("running", await fixture.ScalarTextAsync(JobStatus, marker));
        Assert.Null(await Claim(jobs));

        await jobs.RetryAsync(marker, Worker, 1, clock.Now, clock.Now);
        clock.Now = clock.Now.AddSeconds(30);
        PathRecheckLease retry = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.Equal(leased.Id, retry.Id);
        Assert.Equal(new(PathJobOutcome.RootRecheckRequired, PathJobDisposition.Completed),
            await jobs.SettlePathAsync(retry, context, new(PathJobOutcome.RootRecheckRequired), default));
        Assert.Equal("completed", await fixture.ScalarTextAsync(JobStatus, retry.Id));
        Assert.Equal("queued", await fixture.ScalarTextAsync(JobStatus, marker));
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs;"));
    }

    [Fact]
    public async Task ExcludedKeyCausesPathFreeFallbackForTheWholeBatch()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        IndexRoot root = await roots.ReplaceExclusionsAsync(1, 1, [new("private", true)], clock.Now);
        Assert.Equal(PathBatchOutcome.RootQueued, await jobs.TryEnqueuePathsAsync(
            1, root.PolicyRevision, ["PUBLIC.TXT", @"PRIVATE\ITEM.TXT"], clock.Now, default));
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs;"));
        Assert.Equal(IRootReconciliationScheduler.DedupeKey, await fixture.ScalarTextAsync("SELECT dedupe_key FROM index_jobs;"));
    }

    [Fact]
    public async Task UnusedPacingSlotDefersAFullBurstUntilExpiryWithoutLeavingHistory()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        PathRecheckLease first = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        PathRecheckContext context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(first, default));
        Assert.Equal(new(PathJobOutcome.HashDeferred, PathJobDisposition.Completed), await jobs.SettlePathAsync(
            first, context, new(PathJobOutcome.HashDeferred, Sample()), default));
        clock.Now = clock.Now.AddSeconds(5);
        PathRecheckLease followUp = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(followUp, default));
        Assert.Equal(new(PathJobOutcome.HashDeferred, PathJobDisposition.Completed), await jobs.SettlePathAsync(
            followUp, context, new(PathJobOutcome.HashDeferred, Sample()), default));
        string[] burst = Enumerable.Range(1, PathRecheckLimits.BatchKeys).Select(i => $"BURST{i:D2}.TXT").ToArray();
        Assert.Equal(PathBatchOutcome.CapacityDeferred, await jobs.TryEnqueuePathsAsync(1, 1, burst, clock.Now, default));
        Assert.Equal(1, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs;"));
        Assert.Equal(1, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE pacing_only = 1;"));
        clock.Now = clock.Now.AddSeconds(10);
        Assert.Null(await Claim(jobs));
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs;"));
        Assert.Equal(2, await fixture.ScalarAsync("SELECT count(*) FROM index_jobs WHERE status = 'completed';"));
        Assert.Equal(2, await fixture.ScalarAsync("SELECT count(*) FROM index_jobs;"));
        Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, 1, burst, clock.Now, default));
        Assert.Equal(burst.Length, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs;"));
    }

    [Theory]
    [InlineData(PathJobOutcome.PathBusy, "path_busy")]
    [InlineData(PathJobOutcome.HashBusy, "hash_busy")]
    [InlineData(PathJobOutcome.StorageBusy, "storage_busy")]
    public async Task RetryScheduleAndAttemptCapPersistAcrossReopen(PathJobOutcome outcome, string reason)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);

        PathRecheckLease first = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.Equal(new(outcome, PathJobDisposition.RetryScheduled), await SettleAsync(first));
        DateTimeOffset secondDue = clock.Now.AddSeconds(30);
        Assert.Equal(UtcTimestamp.Format(secondDue), await fixture.ScalarTextAsync(JobDue, first.Id));
        Assert.Equal(reason, await fixture.ScalarTextAsync(JobError, first.Id));

        await fixture.ReopenAsync();
        jobs = new(fixture.Factory, clock);
        clock.Now = secondDue.AddMilliseconds(-1);
        Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default));
        Assert.Null(await Claim(jobs));
        clock.Now = secondDue;
        PathRecheckLease second = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(2, second.Attempt);
        Assert.Equal(new(PathJobOutcome.LeaseLost, PathJobDisposition.NotSettled),
            await jobs.SettlePathAsync(first, null, new(PathJobOutcome.StorageBusy), default));
        Assert.Equal(new(outcome, PathJobDisposition.RetryScheduled), await SettleAsync(second));

        DateTimeOffset thirdDue = clock.Now.AddSeconds(60);
        Assert.Equal(UtcTimestamp.Format(thirdDue), await fixture.ScalarTextAsync(JobDue, first.Id));
        clock.Now = thirdDue.AddMilliseconds(-1);
        Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default));
        Assert.Null(await Claim(jobs));
        clock.Now = thirdDue;
        PathRecheckLease third = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.Equal(first.Id, third.Id);
        Assert.Equal(3, third.Attempt);
        Assert.Equal(new(outcome, PathJobDisposition.Failed), await SettleAsync(third));
        Assert.Equal("failed", await fixture.ScalarTextAsync(JobStatus, first.Id));
        Assert.Equal(reason, await fixture.ScalarTextAsync(JobError, first.Id));
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE job_id = $id;", first.Id));
        Assert.Equal(1, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE pacing_only = 1;"));
        clock.Now = clock.Now.AddSeconds(60);
        Assert.Null(await Claim(jobs));

        async Task<PathJobSettlement> SettleAsync(PathRecheckLease lease)
        {
            PathRecheckContext context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(lease, default));
            return await jobs.SettlePathAsync(lease, context, new(outcome, outcome == PathJobOutcome.HashBusy ? Sample() : null),
                default);
        }
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("pause")]
    [InlineData("disable")]
    public async Task CancellingDelayedRetriesDiscardsTheirDemand(string change)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        PathRecheckLease lease = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        Assert.Equal(new(PathJobOutcome.StorageBusy, PathJobDisposition.RetryScheduled),
            await jobs.SettlePathAsync(lease, null, new(PathJobOutcome.StorageBusy), default));
        if (change == "cancel")
        {
            await jobs.CancelAsync(lease.Id, clock.Now);
        }
        else
        {
            await roots.UpdateStateAsync(1, change == "pause", change == "pause" ? IndexRootStatus.Paused : IndexRootStatus.Ready,
                clock.Now);
            await roots.UpdateStateAsync(1, true, IndexRootStatus.Ready, clock.Now);
        }

        clock.Now = clock.Now.AddMinutes(1);
        Assert.Null(await Claim(jobs));
        Assert.Equal("cancelled", await fixture.ScalarTextAsync(JobStatus, lease.Id));
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs;"));
    }

    [Fact]
    public async Task DenialDelaysNewDemandIncludingARunningSuccessor()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        PathRecheckLease first = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        await DenyPathAsync(jobs, first);
        clock.Now = clock.Now.AddSeconds(59);
        Assert.Null(await Claim(jobs));
        clock.Now = clock.Now.AddSeconds(1);
        PathRecheckLease second = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(1, second.Attempt);
        await DenyPathAsync(jobs, second);

        DateTimeOffset nextDue = clock.Now.AddSeconds(120);
        for (int secondHint = 2; secondHint < 120; secondHint += 2)
        {
            clock.Now = nextDue.AddSeconds(secondHint - 120);
            Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default));
            Assert.Null(await Claim(jobs));
        }

        clock.Now = nextDue;
        PathRecheckLease third = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.Equal(1, third.Attempt);
        Assert.Equal(UtcTimestamp.Format(nextDue), await fixture.ScalarTextAsync(JobDue, third.Id));
        Assert.Null(await Claim(jobs));
        await DenyPathAsync(jobs, third);
    }

    [Fact]
    public async Task ChurningDeniedKeysCannotEvictTheirFirstMinuteOfPacing()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        string[] keys = Enumerable.Range(1, 40).Select(i => $"DENIED{i:D2}.TXT").ToArray();
        await jobs.TryEnqueuePathsAsync(1, 1, keys[..32], clock.Now, default);
        Dictionary<string, DateTimeOffset> lastFailure = new(StringComparer.Ordinal);
        Queue<DateTimeOffset> lastMinute = new();
        int failures = 0;
        int deferrals = 0;
        for (int elapsed = 0; elapsed <= 180; elapsed += 2)
        {
            if (elapsed != 0)
            {
                await OfferAsync(keys[32..]);
                await OfferAsync(keys[..32]);
            }

            while (await Claim(jobs) is { } lease)
            {
                if (lastFailure.TryGetValue(lease.PathKey, out DateTimeOffset previous))
                {
                    Assert.True(clock.Now - previous >= TimeSpan.FromMinutes(1));
                }

                while (lastMinute.TryPeek(out DateTimeOffset oldest) && clock.Now - oldest >= TimeSpan.FromMinutes(1))
                {
                    lastMinute.Dequeue();
                }

                await DenyPathAsync(jobs, lease);
                lastFailure[lease.PathKey] = clock.Now;
                lastMinute.Enqueue(clock.Now);
                Assert.InRange(lastMinute.Count, 1, PathRecheckLimits.SlotsPerRoot);
                failures++;
            }

            clock.Now = clock.Now.AddSeconds(2);
        }

        Assert.True(failures > PathRecheckLimits.SlotsPerRoot);
        Assert.True(deferrals > 0);
        Assert.Equal(failures, await fixture.ScalarAsync("SELECT count(*) FROM index_jobs WHERE status = 'failed';"));

        async Task OfferAsync(string[] batch)
        {
            if (await jobs.TryEnqueuePathsAsync(1, 1, batch, clock.Now, default) == PathBatchOutcome.CapacityDeferred)
            {
                deferrals++;
            }
        }
    }

    [Fact]
    public async Task CapacityEvictsOnlyOldUnmatchedFailureReservationsAndNeverPartially()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        const string quiet = "A-QUIET.TXT", demand = "B-DEMAND.TXT", match = "C-MATCH.TXT", evicted = "D-EVICT.TXT";
        string[] keys = [quiet, demand, match, evicted, .. Enumerable.Range(1, 28).Select(i => $"SLOT{i:D2}.TXT")];
        await jobs.TryEnqueuePathsAsync(1, 1, keys, clock.Now, default);
        await fixture.ExecuteAsync(
            """
            UPDATE path_recheck_jobs SET pacing_only = path_key <> $demand, cooldown_seconds = 120;
            UPDATE index_jobs
            SET next_attempt_at = $due, error_message = CASE WHEN id <> (
                SELECT job_id FROM path_recheck_jobs WHERE path_key = $quiet) THEN 'path_access_denied' END;
            """, ("$demand", demand), ("$quiet", quiet), ("$due", UtcTimestamp.Format(clock.Now.AddSeconds(120))));
        const string ReadSlots = "SELECT job_id, path_key, pacing_only FROM path_recheck_jobs ORDER BY job_id;";
        object[][] initial = await fixture.ReadRowsAsync(ReadSlots);

        clock.Now = clock.Now.AddSeconds(59);
        Assert.Equal(PathBatchOutcome.CapacityDeferred,
            await jobs.TryEnqueuePathsAsync(1, 1, [match, "HEALTHY.TXT"], clock.Now.AddHours(1), default));
        Assert.Equal(initial, await fixture.ReadRowsAsync(ReadSlots));
        clock.Now = clock.Now.AddSeconds(1);
        string[] fullBatch = Enumerable.Range(1, 32).Select(i => $"EXTRA{i:D2}.TXT").ToArray();
        Assert.Equal(PathBatchOutcome.CapacityDeferred,
            await jobs.TryEnqueuePathsAsync(1, 1, fullBatch, clock.Now, default));
        Assert.Equal(initial, await fixture.ReadRowsAsync(ReadSlots));

        Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, 1, [match, "HEALTHY.TXT"], clock.Now, default));
        object[][] admitted = await fixture.ReadRowsAsync(ReadSlots);
        Assert.DoesNotContain(admitted, row => Equals(row[1], evicted));
        Assert.Contains(admitted, row => Equals(row[1], quiet) && Equals(row[2], 1L));
        Assert.Contains(admitted, row => Equals(row[1], demand) && Equals(row[2], 0L));
        Assert.Contains(admitted, row => Equals(row[0], initial[2][0]) && Equals(row[1], match) && Equals(row[2], 0L));
        Assert.Equal("HEALTHY.TXT", (await Claim(jobs))?.PathKey);
        Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, 1, [evicted], clock.Now, default));
        Assert.Equal(evicted, (await Claim(jobs))?.PathKey);
    }

    [Fact]
    public async Task GlobalCapacityPrefersEvictingTheAdmittingRootsOwnReservation()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        await SeedPathRootCapacityAsync(fixture, clock.Now);
        string[] keys = Enumerable.Range(1, 32).Select(i => $"SLOT{i:D2}.TXT").ToArray();
        for (int root = 1; root <= 31; root++)
        {
            await jobs.TryEnqueuePathsAsync(root, 1, root == 2 ? keys[..31] : keys, clock.Now, default);
        }

        await jobs.TryEnqueuePathsAsync(32, 1, [keys[0]], clock.Now, default);
        await fixture.ExecuteAsync(
            """
            UPDATE path_recheck_jobs SET pacing_only = 1, cooldown_seconds = 120
            WHERE root_id IN (1, 2) AND path_key IN ('SLOT01.TXT', 'SLOT02.TXT');
            UPDATE index_jobs SET next_attempt_at = $due, error_message = 'path_access_denied',
                created_at = CASE WHEN root_id = 1 THEN $older ELSE created_at END
            WHERE id IN (SELECT job_id FROM path_recheck_jobs WHERE pacing_only = 1);
            """, ("$due", UtcTimestamp.Format(clock.Now.AddSeconds(120))), ("$older", UtcTimestamp.Format(clock.Now.AddSeconds(-1))));
        clock.Now = clock.Now.AddSeconds(60);
        Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(2, 1, ["HEALTHY.TXT"], clock.Now, default));
        Assert.Equal(2, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE root_id = 1 AND pacing_only = 1;"));
        Assert.Equal("SLOT02.TXT", await fixture.ScalarTextAsync("SELECT path_key FROM path_recheck_jobs WHERE root_id = 2 AND pacing_only = 1;"));
        Assert.Equal(PathRecheckLimits.TotalSlots, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs;"));
    }

    private static async Task DenyPathAsync(SqliteIndexJobRepository jobs, PathRecheckLease lease)
    {
        PathRecheckContext context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(lease, default));
        Assert.Equal(new(PathJobOutcome.PathAccessDenied, PathJobDisposition.Failed),
            await jobs.SettlePathAsync(lease, context, new(PathJobOutcome.PathAccessDenied), default));
    }

    private static Task SeedPathRootCapacityAsync(DatabaseFixture fixture, DateTimeOffset now) =>
        fixture.ExecuteAsync(
            """
            WITH RECURSIVE ids(n) AS (VALUES(3) UNION ALL SELECT n + 1 FROM ids WHERE n < 32)
            INSERT INTO index_roots (id, path, path_key, display_name, enabled, status, volume_identity, directory_identity,
                                     created_at, updated_at)
            SELECT n, 'C:\Synthetic' || n, 'C:\SYNTHETIC' || n, 'Synthetic', 1, 'ready', 'volume-1', 'dir-' || n, $time, $time
            FROM ids;
            """, ("$time", UtcTimestamp.Format(now)));

    private static VerifiedPathObservation Sample() =>
        new(new(1, 1, "new.txt", IndexEntryType.File, 4, StartTime, StartTime, "sample-file", StartTime.ToFileTime()), []);

    private static Task<PathRecheckLease?> Claim(SqliteIndexJobRepository jobs, string owner = Worker) =>
        jobs.ClaimPathAsync(owner, JobLease, [], default);

    private sealed class JobClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = StartTime;
        internal Func<DateTimeOffset>? ReadUtc { get; set; }
        public override DateTimeOffset GetUtcNow() => ReadUtc?.Invoke() ?? Now;
    }
}
