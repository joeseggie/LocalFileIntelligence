using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class ScanAndJobRepositoryTests
{
    private const string PathKey = "NEW.TXT";
    private const string JobStatus = "SELECT status FROM index_jobs WHERE id = $id;";
    private static readonly string PathDigest = new('a', 64);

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
        Assert.Equal(IRootReconciliationScheduler.DedupeKey, (await jobs.ClaimNextAsync(Worker, clock.Now, JobLease))?.DedupeKey);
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

        Assert.Equal(PathJobOutcome.HashVerified, await jobs.SettlePathAsync(claimed, context, result, default));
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
        Assert.Equal(PathJobOutcome.HashCurrent, await jobs.SettlePathAsync(replay, replayContext,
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
        Assert.Equal("lease_expired", await fixture.ScalarTextAsync("SELECT error_message FROM index_jobs WHERE id = $id;", third.Id));
        PathRecheckLease successor = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.Equal(1, successor.Attempt);
        Assert.NotEqual(third.Id, successor.Id);
        Assert.Equal(PathJobOutcome.LeaseLost, await jobs.SettlePathAsync(third, null, new(PathJobOutcome.Stopped), default));
        Assert.Equal(PathJobOutcome.Stopped, await jobs.SettlePathAsync(successor, null, new(PathJobOutcome.Stopped), default));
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
            new[] { PathJobOutcome.JobStale, PathJobOutcome.LeaseLost });
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE job_id = $id;", claimed.Id));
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
        await fixture.ExecuteAsync(
            """
            WITH RECURSIVE ids(n) AS (VALUES(3) UNION ALL SELECT n + 1 FROM ids WHERE n < 32)
            INSERT INTO index_roots (id, path, path_key, display_name, enabled, status, volume_identity, directory_identity,
                                     created_at, updated_at)
            SELECT n, 'C:\Synthetic' || n, 'C:\SYNTHETIC' || n, 'Synthetic', 1, 'ready', 'volume-1', 'dir-' || n, $time, $time
            FROM ids;
            """, ("$time", UtcTimestamp.Format(clock.Now)));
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
        Assert.Equal(PathJobOutcome.FileChanged,
            await jobs.SettlePathAsync(first, context, new(PathJobOutcome.FileChanged), default));
        Assert.Equal(1, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE automatic = 0 AND cooldown_seconds = 5;"));
        Assert.Null(await Claim(jobs));
        clock.Now = clock.Now.AddSeconds(5);
        var second = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.Equal(PathJobOutcome.FileChanged,
            await jobs.SettlePathAsync(second, context, new(PathJobOutcome.FileChanged), default));
        Assert.Equal(1, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE automatic = 1 AND cooldown_seconds = 10;"));
    }

    [Fact]
    public async Task ActiveScanPreventsClaimsAndInvalidatesPublicationFromAnEarlierGeneration()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        SqliteScanRunRepository scans = new(fixture.Factory);
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        PathRecheckLease old = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        PathRecheckContext beforeScan = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(old, default));
        ScanRun scan = await scans.StartAsync(1, ScanType.Reconciliation, clock.Now);
        await jobs.TryEnqueuePathsAsync(1, 1, ["ANOTHER.TXT"], clock.Now, default);
        Assert.Null(await Claim(jobs));
        Assert.False(await jobs.IsPathCurrentAsync(old, beforeScan, default));
        Assert.Equal(PathJobOutcome.JobStale, await jobs.SettlePathAsync(old, beforeScan,
            new(PathJobOutcome.HashVerified, Sample(), PathDigest), default));
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM file_entries WHERE path_key = 'NEW.TXT';"));
        Assert.Equal(scan.Generation, (await scans.GetLatestAsync(1))?.Generation);
        Assert.Equal(1, await fixture.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE path_key = 'ANOTHER.TXT';"));
    }

    [Fact]
    public async Task InconclusivePathWaitsUntilItsRootMarkerIsActuallyQueued()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        JobClock clock = new();
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        await jobs.TryEnqueueAsync(1, 1, clock.Now, default);
        IndexJob marker = Assert.IsType<IndexJob>(await jobs.ClaimNextAsync(Worker, clock.Now, JobLease));
        await jobs.TryEnqueuePathsAsync(1, 1, [PathKey], clock.Now, default);
        PathRecheckLease leased = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        PathRecheckContext context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(leased, default));
        Assert.Equal(PathJobOutcome.ReconciliationDeferred,
            await jobs.SettlePathAsync(leased, context, new(PathJobOutcome.RootRecheckRequired), default));
        Assert.Equal("queued", await fixture.ScalarTextAsync(JobStatus, leased.Id));
        Assert.Equal("running", await fixture.ScalarTextAsync(JobStatus, marker.Id));
        Assert.Null(await Claim(jobs));

        await jobs.RetryAsync(marker.Id, Worker, marker.Attempts, clock.Now, clock.Now);
        clock.Now = clock.Now.AddSeconds(30);
        PathRecheckLease retry = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        Assert.Equal(leased.Id, retry.Id);
        Assert.Equal(PathJobOutcome.RootRecheckRequired,
            await jobs.SettlePathAsync(retry, context, new(PathJobOutcome.RootRecheckRequired), default));
        Assert.Equal("completed", await fixture.ScalarTextAsync(JobStatus, retry.Id));
        Assert.Equal("queued", await fixture.ScalarTextAsync(JobStatus, marker.Id));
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
        Assert.Equal(PathJobOutcome.HashDeferred, await jobs.SettlePathAsync(
            first, context, new(PathJobOutcome.HashDeferred, Sample()), default));
        clock.Now = clock.Now.AddSeconds(5);
        PathRecheckLease followUp = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(followUp, default));
        Assert.Equal(PathJobOutcome.HashDeferred, await jobs.SettlePathAsync(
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

    private static VerifiedPathObservation Sample() =>
        new(new(1, 1, "new.txt", IndexEntryType.File, 4, StartTime, StartTime, "sample-file", StartTime.ToFileTime()), []);

    private static Task<PathRecheckLease?> Claim(SqliteIndexJobRepository jobs, string owner = Worker) =>
        jobs.ClaimPathAsync(owner, JobLease, [], default);

    private sealed class JobClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = StartTime;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
