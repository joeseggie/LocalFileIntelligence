using System.Threading.Channels;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Storage;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using DatabaseFixture = LocalFileIntelligence.IntegrationTests.ScanAndJobRepositoryTests.DatabaseFixture;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class BackgroundJobProcessorTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private const string Key = "HOT.TXT";
    private const string Other = "OTHER.TXT";
    private static readonly string Digest = new('b', 64);

    [Fact]
    public async Task RetentionRunsAtStartupAndOnceAMinuteWithNoEligibleRoots()
    {
        await using Fixture fixture = await Fixture.CreateAsync(maintenance: static entries => entries);
        DateTimeOffset cutoff = Start.AddDays(-7);
        FileEntry first = await fixture.Entries.UpsertAsync(1, new(Key, IndexEntryType.File, 0, cutoff, cutoff, cutoff));
        FileEntry second = await fixture.Entries.UpsertAsync(2, new(Other, IndexEntryType.File, 0, cutoff, cutoff, cutoff));
        await fixture.Entries.TombstoneAsync(1, Key, cutoff);
        await fixture.Entries.TombstoneAsync(2, Other, cutoff.AddSeconds(1));
        await fixture.Roots.UpdateStateAsync(1, false, IndexRootStatus.Ready, Start);
        await fixture.Roots.UpdateStateAsync(2, true, IndexRootStatus.Paused, Start);
        fixture.Start();

        await fixture.Polling.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        Assert.Null(await fixture.Entries.GetByIdAsync(1, first.Id));
        Assert.NotNull(await fixture.Entries.GetByIdAsync(2, second.Id));
        fixture.Clock.Advance(TimeSpan.FromSeconds(59));
        await fixture.Polling.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        Assert.NotNull(await fixture.Entries.GetByIdAsync(2, second.Id));
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        fixture.Signal();
        await fixture.Polling.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        Assert.Null(await fixture.Entries.GetByIdAsync(2, second.Id));
        Assert.Equal(0, await fixture.Database.ScalarAsync("SELECT count(*) FROM index_jobs;"));
    }

    [Fact]
    public async Task CacheDrainRotatesPendingRootsWithoutIdleWaitsOrBlockingPaths()
    {
        List<RootCacheDrainResult> batches = [];
        TaskCompletionSource<RootCacheDrainResult[]> finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Fixture fixture = await Fixture.CreateAsync(maintenance: entries => new TestMaintenance(async (after, token) =>
        {
            RootCacheDrainResult? batch = await entries.DrainRootCacheAsync(after, token);
            if (batch is { } drained)
            {
                batches.Add(drained);
            }
            else
            {
                finished.TrySetResult([.. batches]);
            }

            return batch;
        }));
        await fixture.Database.ExecuteAsync(
            """
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i < $count)
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension,
                entry_type, created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status, sha256)
            SELECT r.id, 'cached' || i, 'CACHED' || i, '', 'cached' || i, '', 'file',
                $time, $time, $time, 'pending', 'pending', $digest FROM n CROSS JOIN index_roots r;
            UPDATE index_roots SET status = 'error', cache_state = 'pending', cache_fence_generation = scan_generation;
            """, ("$count", SqliteRootCache.BatchSize + 1), ("$time", UtcTimestamp.Format(Start)), ("$digest", Digest));
        IndexRoot root = await fixture.Roots.AddAsync(new(@"C:\Synthetic3", "Synthetic root 3", "volume-1", "directory-3", Start));
        root = Assert.IsType<IndexRoot>(await fixture.Roots.UpdateStateAsync(root.Id, true, IndexRootStatus.Ready, Start));
        Assert.Equal(PathBatchOutcome.Queued,
            await fixture.Jobs.TryEnqueuePathsAsync(root.Id, root.PolicyRevision, [Key], Start, default));
        fixture.JobHooks.BeforeSettle = _ => Assert.Equal(new RootCacheDrainResult(1, false), Assert.Single(batches));
        fixture.Start();

        PathJobObservation path = await fixture.NextAsync();
        Assert.Equal(root.Id, path.RootId);
        Assert.Equal(PathJobOutcome.HashVerified, path.Outcome);
        Assert.Equal(new RootCacheDrainResult[] { new(1, false), new(2, false), new(1, true), new(2, true) },
            await finished.Task.WaitAsync(Wait));
    }

    [Theory]
    [InlineData(IndexMaintenanceIssue.StorageBusy)]
    [InlineData(IndexMaintenanceIssue.StorageUnavailable)]
    [InlineData(IndexMaintenanceIssue.Deadline)]
    public async Task DeferredCacheDrainReportsFailureAndRetriesWithoutBlockingPaths(IndexMaintenanceIssue expected)
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource retried = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Fixture fixture = await Fixture.CreateAsync(maintenance: _ => new TestMaintenance(DrainAsync));
        await fixture.HintAsync(1, Key);
        fixture.Start();

        await entered.Task.WaitAsync(Wait);
        if (expected == IndexMaintenanceIssue.Deadline)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        }

        Assert.Equal(expected, await fixture.MaintenanceIssues.Reader.ReadAsync().AsTask().WaitAsync(Wait));
        Assert.Equal(PathJobOutcome.HashVerified, (await fixture.NextAsync()).Outcome);
        await fixture.Polling.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        fixture.Clock.Advance(TimeSpan.FromSeconds(4));
        fixture.Signal();
        await fixture.Polling.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        Assert.False(retried.Task.IsCompleted);

        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        fixture.Signal();
        await retried.Task.WaitAsync(Wait);
        Assert.False(fixture.MaintenanceIssues.Reader.TryRead(out _));

        async Task<RootCacheDrainResult?> DrainAsync(long _, CancellationToken token)
        {
            if (!entered.TrySetResult())
            {
                retried.TrySetResult();
                return null;
            }

            switch (expected)
            {
                case IndexMaintenanceIssue.StorageBusy:
                    throw new TestStorageFailure(PathJobOutcome.StorageBusy);
                case IndexMaintenanceIssue.StorageUnavailable:
                    throw new TestStorageFailure(PathJobOutcome.StorageUnavailable);
                case IndexMaintenanceIssue.Deadline:
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return null;
                default:
                    throw new ArgumentOutOfRangeException(nameof(expected));
            }
        }
    }

    [Fact]
    public async Task StopDuringCacheDrainCancelsDispatcherWithoutReportingDeadline()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Fixture fixture = await Fixture.CreateAsync(maintenance: _ => new TestMaintenance(async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        }));
        await fixture.HintAsync(1, Key);
        fixture.Start();

        await entered.Task.WaitAsync(Wait);
        await fixture.CancelAsync();
        Assert.True(fixture.Run.IsCanceled);
        Assert.False(fixture.MaintenanceIssues.Reader.TryRead(out _));
        Assert.Equal(0, await fixture.AttemptsAsync(1));
    }

    [Fact]
    public async Task HashTimeoutsPaceHotHintsWithoutPrefetchingOrBlockingOtherWork()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        Channel<byte> hashing = Channel.CreateUnbounded<byte>();
        fixture.Reader.Lookup = (root, key, _) => new VerifiedPathLookup.Opened(new TestFile(File(root, key), async token =>
        {
            if (key == Key)
            {
                hashing.Writer.TryWrite(0);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return new(PathJobOutcome.HashVerified, Digest);
        }));
        await fixture.HintAsync(1, Key);
        await fixture.HintAsync(2, Other);
        fixture.Start();

        await hashing.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        Assert.Equal(0, await fixture.AttemptsAsync(2));
        for (int second = 5; second <= 60; second += 5)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(5));
            await fixture.HintAsync(1, Key);
            if (second is 10 or 25 or 45)
            {
                Assert.Equal(PathJobOutcome.HashDeferred, (await fixture.NextAsync()).Outcome);
                if (second == 10)
                {
                    PathJobObservation other = await fixture.NextAsync();
                    Assert.Equal(2, other.RootId);
                    Assert.Equal(PathJobOutcome.HashVerified, other.Outcome);
                }
            }

            if (second is 15 or 35)
            {
                await hashing.Reader.ReadAsync().AsTask().WaitAsync(Wait);
            }
        }

        Assert.False(hashing.Reader.TryRead(out _));
        Assert.Equal(3, await fixture.Database.ScalarAsync(
            "SELECT count(*) FROM index_jobs WHERE root_id = 1 AND error_message = 'hash_deferred';"));
        Assert.Null((await fixture.Entries.GetByPathAsync(1, Key))?.Sha256);
        Assert.Equal(Digest, (await fixture.Entries.GetByPathAsync(2, Other))?.Sha256);
    }

    [Fact]
    public async Task RecentMetadataGetsOnlyOneAutomaticFollowUpAndReusesTheQuietDigest()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        int hashes = 0;
        fixture.Reader.Lookup = (root, key, _) => new VerifiedPathLookup.Opened(new TestFile(
            File(root, key, Start, Start.AddSeconds(1)), _ =>
            {
                Interlocked.Increment(ref hashes);
                return ValueTask.FromResult(new VerifiedPathHash(PathJobOutcome.HashVerified, Digest));
            }));
        await fixture.HintAsync(1, Key);
        fixture.Start();
        Assert.Equal(PathJobOutcome.HashRecent, (await fixture.NextAsync()).Outcome);
        Assert.Equal(0, Volatile.Read(ref hashes));
        await fixture.Polling.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(PathJobOutcome.HashRecent, (await fixture.NextAsync()).Outcome);
        Assert.Equal(0, Volatile.Read(ref hashes));
        Assert.Equal(1, await fixture.Database.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE pacing_only = 1;"));

        fixture.Clock.Advance(TimeSpan.FromSeconds(9));
        await fixture.HintAsync(1, Key);
        Assert.Equal(0, Volatile.Read(ref hashes));
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        fixture.Signal();
        Assert.Equal(PathJobOutcome.HashVerified, (await fixture.NextAsync()).Outcome);
        FileEntry written = Assert.IsType<FileEntry>(await fixture.Entries.GetByPathAsync(1, Key));
        Assert.Equal(Digest, written.Sha256);

        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.HintAsync(1, Key);
        Assert.Equal(PathJobOutcome.HashCurrent, (await fixture.NextAsync()).Outcome);
        Assert.Equal(1, Volatile.Read(ref hashes));
        Assert.Equal(written, await fixture.Entries.GetByPathAsync(1, Key));
    }

    [Fact]
    public async Task FailedVolumeHoldsOnlyItsOwnRootUntilProbePasses()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        PathJobOutcome? probeFailure = PathJobOutcome.RootUnavailable;
        fixture.Reader.Probe = (_, _) => probeFailure;
        fixture.Reader.Lookup = (root, key, _) =>
            root.Id == 1 && probeFailure is not null ? new VerifiedPathLookup.Rejected(PathJobOutcome.RootUnavailable)
                : new VerifiedPathLookup.Opened(new TestFile(File(root, key)));
        await fixture.HintAsync(1, Key, Other);
        await fixture.HintAsync(2, Other);
        fixture.Start();

        Assert.Equal(PathJobOutcome.RootUnavailable, (await fixture.NextAsync()).Outcome);
        Assert.Equal(2, (await fixture.NextAsync()).RootId);
        Assert.Equal(1, await fixture.AttemptsAsync(1));
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        await fixture.HintAsync(2, Other);
        Assert.Equal(2, (await fixture.NextAsync()).RootId);
        Assert.Equal(1, await fixture.AttemptsAsync(1));

        probeFailure = PathJobOutcome.RootUnverified;
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        await fixture.HintAsync(2, Other);
        PathJobObservation failedProbe = await fixture.NextAsync();
        Assert.Equal(new PathJobObservation(null, 1, PathJobOutcome.RootUnverified), failedProbe);
        Assert.Equal(2, (await fixture.NextAsync()).RootId);
        Assert.Equal(1, await fixture.AttemptsAsync(1));

        probeFailure = null;
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        fixture.Signal();
        Assert.Equal(PathJobOutcome.HashVerified, (await fixture.NextAsync()).Outcome);
        Assert.Equal(PathJobOutcome.HashVerified, (await fixture.NextAsync()).Outcome);
    }

    [Theory]
    [InlineData(PathJobOutcome.RootUnverified, PathJobDisposition.RetryScheduled)]
    [InlineData(PathJobOutcome.RootAccessDenied, PathJobDisposition.Failed)]
    public async Task AFailedRootVerificationChargesOnlyTheDiscoveringJob(
        PathJobOutcome failure, PathJobDisposition disposition)
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        int rootAvailable = 0;
        int opens = 0;
        int probes = 0;
        fixture.Reader.Lookup = (root, key, _) =>
        {
            Interlocked.Increment(ref opens);
            return Volatile.Read(ref rootAvailable) == 0 ? new VerifiedPathLookup.Rejected(failure)
                : new VerifiedPathLookup.Opened(new TestFile(File(root, key)));
        };
        fixture.Reader.Probe = (_, _) =>
        {
            Interlocked.Increment(ref probes);
            return Volatile.Read(ref rootAvailable) == 0 ? failure : null;
        };
        await fixture.HintAsync(1, Key, Other);
        fixture.Start();

        PathJobObservation observed = await fixture.NextAsync();
        Assert.Equal(failure, observed.Outcome);
        Assert.Equal(disposition, observed.Disposition);
        Assert.Equal(disposition == PathJobDisposition.Failed ? "failed" : "queued",
            await fixture.Database.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", observed.JobId));
        Assert.Equal(1, await fixture.AttemptsAsync(1));
        await fixture.Polling.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        // The first five-second timer after the advance belongs to ProbeRoot; the next is the idle poll.
        await fixture.Polling.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        await fixture.Polling.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        Assert.Equal(1, Volatile.Read(ref probes));
        Assert.Equal(1, Volatile.Read(ref opens));
        Assert.Equal(1, await fixture.AttemptsAsync(1));

        Volatile.Write(ref rootAvailable, 1);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        PathJobObservation resumed = await fixture.NextAsync();
        Assert.Equal(PathJobDisposition.Completed, resumed.Disposition);
        Assert.NotEqual(observed.JobId, resumed.JobId);
        if (disposition == PathJobDisposition.RetryScheduled)
        {
            Assert.Equal(new PathJobObservation(observed.JobId, 1, PathJobOutcome.HashVerified, PathJobDisposition.Completed),
                await fixture.NextAsync());
        }
        else
        {
            Assert.Equal("root_access_denied",
                await fixture.Database.ScalarTextAsync("SELECT error_message FROM index_jobs WHERE id = $id;", observed.JobId));
        }

        Assert.NotNull(await fixture.Entries.GetByPathAsync(1, Other));
    }

    [Fact]
    public async Task PauseCancelsAndDrainsAnInProgressHashBeforeSettlement()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Reader.Lookup = (root, key, _) => new VerifiedPathLookup.Opened(new TestFile(File(root, key), async token =>
        {
            entered.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                cancelled.SetResult();
                await drain.Task.WaitAsync(Wait);
            }

            return new(PathJobOutcome.HashVerified, Digest);
        }));
        await fixture.HintAsync(1, Key);
        fixture.Start();
        try
        {
            await entered.Task.WaitAsync(Wait);
            await fixture.PolicyTimers.Reader.ReadAsync().AsTask().WaitAsync(Wait);
            await fixture.Roots.UpdateStateAsync(1, true, IndexRootStatus.Paused, fixture.Clock.GetUtcNow());
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(250));
            await cancelled.Task.WaitAsync(Wait);
            Assert.False(fixture.Observations.Reader.TryRead(out _));
        }
        finally
        {
            drain.TrySetResult();
        }

        Assert.Equal(PathJobOutcome.LeaseLost, (await fixture.NextAsync()).Outcome);
        Assert.Null(await fixture.Entries.GetByPathAsync(1, Key));
        Assert.Equal(0, await fixture.Database.ScalarAsync("SELECT count(*) FROM path_recheck_jobs;"));
    }

    [Fact]
    public async Task StorageDenialIsReportedOnceUntilAnEmptyClaimSucceeds()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        bool denied = true;
        fixture.JobHooks.BeforeClaim = () =>
        {
            if (denied)
            {
                throw new TestStorageFailure(PathJobOutcome.StorageUnavailable);
            }
        };
        fixture.Start();

        PathJobObservation unavailable = new(null, null, PathJobOutcome.StorageUnavailable);
        Assert.Equal(unavailable, await fixture.NextAsync());
        await fixture.Polling.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        await fixture.Polling.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        Assert.False(fixture.Observations.Reader.TryRead(out _));

        denied = false;
        fixture.Signal();
        await fixture.Polling.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        Assert.False(fixture.Observations.Reader.TryRead(out _));

        denied = true;
        fixture.Signal();
        Assert.Equal(unavailable, await fixture.NextAsync());
    }

    [Fact]
    public async Task DispatchContentionBacksOffDespiteWakeSignalsAndResetsAfterAnEmptyClaim()
    {
        Channel<DateTimeOffset> claims = Channel.CreateUnbounded<DateTimeOffset>();
        Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();
        await using Fixture fixture = await Fixture.CreateAsync(due => timers.Writer.TryWrite(due));
        int claimCount = 0;
        fixture.JobHooks.BeforeClaim = () =>
        {
            int claim = Interlocked.Increment(ref claimCount);
            claims.Writer.TryWrite(fixture.Clock.GetUtcNow());
            if (claim != 6)
            {
                throw new TestStorageFailure(PathJobOutcome.StorageBusy);
            }
        };
        fixture.Start();
        DateTimeOffset expected = Start;
        Assert.Equal(expected, await ClaimTimeAsync());
        int completedClaims = 1;
        foreach (int seconds in new[] { 5, 10, 20, 30, 30 })
        {
            await AdvanceBackoffAsync(seconds, completedClaims++);
            Assert.Equal(expected, await ClaimTimeAsync());
        }

        // Let the successful empty claim finish its normal poll before provoking another failure.
        TimeSpan poll = TimeSpan.FromSeconds(5);
        Assert.Equal(poll, await timers.Reader.ReadAsync().AsTask().WaitAsync(Wait));
        fixture.Clock.Advance(poll);
        expected += poll;
        Assert.Equal(expected, await ClaimTimeAsync());
        await AdvanceBackoffAsync(5, completedClaims + 1);
        Assert.Equal(expected, await ClaimTimeAsync());

        Task<DateTimeOffset> ClaimTimeAsync() => claims.Reader.ReadAsync().AsTask().WaitAsync(Wait);

        async Task AdvanceBackoffAsync(int seconds, int attempts)
        {
            TimeSpan delay = TimeSpan.FromSeconds(seconds);
            Assert.Equal(delay, await timers.Reader.ReadAsync().AsTask().WaitAsync(Wait));
            for (int wake = 0; wake < 16; wake++)
            {
                fixture.Signal();
            }

            fixture.Clock.Advance(delay - TimeSpan.FromMilliseconds(1));
            Assert.Equal(attempts, Volatile.Read(ref claimCount));
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(1));
            expected += delay;
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OnlyFaultFreeCancellationReleasesTheThirdAttempt(bool fault, bool stop)
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        await fixture.HintAsync(1, Key);
        var duration = TimeSpan.FromSeconds(60);
        PathRecheckLease old = Assert.IsType<PathRecheckLease>(await fixture.Jobs.ClaimPathAsync("first", duration, [], default));
        Assert.Equal(new(PathJobOutcome.StorageBusy, PathJobDisposition.RetryScheduled),
            await fixture.Jobs.SettlePathAsync(old, null, new(PathJobOutcome.StorageBusy), default));
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        PathRecheckLease second = Assert.IsType<PathRecheckLease>(
            await fixture.Jobs.ClaimPathAsync("second", duration, [], default));
        Assert.Equal(2, second.Attempt);
        Assert.Equal(new(PathJobOutcome.StorageBusy, PathJobDisposition.RetryScheduled),
            await fixture.Jobs.SettlePathAsync(second, null, new(PathJobOutcome.StorageBusy), default));
        fixture.Clock.Advance(duration);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource fail = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Reader.Lookup = (root, key, _) => new VerifiedPathLookup.Opened(new TestFile(File(root, key), async token =>
        {
            entered.TrySetResult();
            if (fault && stop)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            else
            {
                await fail.Task.WaitAsync(token);
            }

            throw new InvalidOperationException("Synthetic job fault.");
        }));
        fixture.Start();
        await entered.Task.WaitAsync(Wait);
        Assert.Equal(3, await fixture.AttemptsAsync(1));
        if (stop)
        {
            await fixture.CancelAsync();
        }
        else
        {
            fail.TrySetResult();
        }

        if (fault)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Run.WaitAsync(Wait));
            Assert.Equal("running", await fixture.Database.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", old.Id));
            fixture.Clock.Advance(duration);
            Assert.Equal(1, await fixture.Jobs.RecoverExpiredLeasesAsync(fixture.Clock.GetUtcNow()));
            Assert.Null(await fixture.Jobs.ClaimPathAsync("fresh", duration, [], default));
            Assert.Equal("failed", await fixture.Database.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", old.Id));
        }
        else
        {
            Assert.Equal(new PathJobObservation(old.Id, 1, PathJobOutcome.Stopped, PathJobDisposition.Cancelled),
                await fixture.NextAsync());
            PathRecheckLease fresh = Assert.IsType<PathRecheckLease>(
                await fixture.Jobs.ClaimPathAsync("fresh", duration, [], default));
            Assert.NotEqual(old.Id, fresh.Id);
            Assert.Equal(3, fresh.Attempt);
            Assert.Equal("storage_busy",
                await fixture.Database.ScalarTextAsync("SELECT error_message FROM index_jobs WHERE id = $id;", fresh.Id));
            Assert.Equal(UtcTimestamp.Format(Start.AddSeconds(90)),
                await fixture.Database.ScalarTextAsync("SELECT next_attempt_at FROM index_jobs WHERE id = $id;", fresh.Id));
            Assert.Equal(new(PathJobOutcome.StorageBusy, PathJobDisposition.Failed),
                await fixture.Jobs.SettlePathAsync(fresh, null, new(PathJobOutcome.StorageBusy), default));
            Assert.Null(await fixture.Jobs.ClaimPathAsync("fresh", duration, [], default));
        }

        Assert.Null(await fixture.Entries.GetByPathAsync(1, Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATransientPolicyPollMissDoesNotConsumeAnAttemptButConsecutiveMissesDrain(bool staysBusy)
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        int checks = 0;
        fixture.JobHooks.BeforeCurrentCheck = () =>
        {
            int check = Interlocked.Increment(ref checks);
            if (check == 2 || (check == 3 && staysBusy))
            {
                throw new TestStorageFailure(PathJobOutcome.StorageBusy);
            }
        };
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Reader.Lookup = (root, key, _) => new VerifiedPathLookup.Opened(new TestFile(File(root, key), async token =>
        {
            entered.SetResult();
            try
            {
                await release.Task.WaitAsync(token);
                return new(PathJobOutcome.HashVerified, Digest);
            }
            finally
            {
                drained.SetResult();
            }
        }));
        await fixture.HintAsync(1, Key);
        fixture.Start();
        await entered.Task.WaitAsync(Wait);

        TimeSpan cadence = TimeSpan.FromMilliseconds(250);
        await fixture.PolicyTimers.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        fixture.Clock.Advance(cadence);
        await fixture.PolicyTimers.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        Assert.False(drained.Task.IsCompleted);
        fixture.Clock.Advance(cadence);
        if (!staysBusy)
        {
            await fixture.PolicyTimers.Reader.ReadAsync().AsTask().WaitAsync(Wait);
            release.SetResult();
        }

        PathJobObservation result = await fixture.NextAsync();
        Assert.Equal(staysBusy ? PathJobOutcome.StorageBusy : PathJobOutcome.HashVerified, result.Outcome);
        Assert.Equal(staysBusy ? PathJobDisposition.RetryScheduled : PathJobDisposition.Completed, result.Disposition);
        Assert.True(drained.Task.IsCompletedSuccessfully);
        Assert.Equal(1, await fixture.AttemptsAsync(1));
        Assert.Equal(staysBusy ? "queued" : "completed",
            await fixture.Database.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", result.JobId));
        Assert.Equal(staysBusy ? null : Digest, (await fixture.Entries.GetByPathAsync(1, Key))?.Sha256);
    }

    [Theory]
    [InlineData(PathJobOutcome.HashBusy)]
    [InlineData(PathJobOutcome.PathBusy)]
    public async Task SharingFailuresDelayOnlyTheAffectedJobAndRecoverWithoutAnotherHint(PathJobOutcome failure)
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        int shared = 1;
        bool metadataOnly = failure == PathJobOutcome.HashBusy;
        fixture.Reader.Lookup = (root, key, _) => root.Id == 1 && Volatile.Read(ref shared) != 0
            ? metadataOnly
                ? new VerifiedPathLookup.Opened(new TestFile(File(root, key), _ => ValueTask.FromResult(new VerifiedPathHash(failure))))
                : new VerifiedPathLookup.Rejected(failure)
            : new VerifiedPathLookup.Opened(new TestFile(File(root, key)));
        await fixture.HintAsync(1, Key);
        await fixture.HintAsync(2, Other);
        fixture.Start();

        PathJobObservation first = await fixture.NextAsync();
        Assert.Equal(failure, first.Outcome);
        Assert.Equal(PathJobDisposition.RetryScheduled, first.Disposition);
        Assert.Equal(2, (await fixture.NextAsync()).RootId);
        FileEntry? entry = await fixture.Entries.GetByPathAsync(1, Key);
        Assert.Equal(metadataOnly, entry is not null);
        Assert.Null(entry?.Sha256);
        await fixture.Polling.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        Volatile.Write(ref shared, 0);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(new PathJobObservation(first.JobId, 1, PathJobOutcome.HashVerified, PathJobDisposition.Completed),
            await fixture.NextAsync());
        Assert.Equal(Digest, (await fixture.Entries.GetByPathAsync(1, Key))?.Sha256);
    }

    [Theory]
    [InlineData(PathJobOutcome.HashReadFailed, true)]
    [InlineData(PathJobOutcome.PathAccessDenied, false)]
    [InlineData(PathJobOutcome.PathUnsafe, false)]
    [InlineData(PathJobOutcome.PathInvalidMetadata, false)]
    [InlineData(PathJobOutcome.NativeIoFailed, false)]
    [InlineData(PathJobOutcome.NativeProtocolError, false)]
    public async Task KnownNativeOutcomesSettleWithoutRetryingOrPublishingUnverifiedBytes(PathJobOutcome expected, bool metadataOnly)
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        fixture.Reader.Lookup = (root, key, _) => metadataOnly
            ? new VerifiedPathLookup.Opened(new TestFile(File(root, key), _ => ValueTask.FromResult(new VerifiedPathHash(expected))))
            : new VerifiedPathLookup.Rejected(expected);
        await fixture.HintAsync(1, Key);
        fixture.Start();

        PathJobObservation observed = await fixture.NextAsync();
        Assert.Equal(expected, observed.Outcome);
        Assert.Equal(PathJobDisposition.Failed, observed.Disposition);
        FileEntry? entry = await fixture.Entries.GetByPathAsync(1, Key);
        Assert.Equal(metadataOnly, entry is not null);
        Assert.Null(entry?.Sha256);
        Assert.Equal("failed", await fixture.Database.ScalarTextAsync(
            "SELECT status FROM index_jobs WHERE id = $id;", observed.JobId));
        Assert.Equal(0, await fixture.Database.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE job_id = $id;", observed.JobId));
        Assert.Equal(1, await fixture.Database.ScalarAsync("SELECT count(*) FROM path_recheck_jobs WHERE pacing_only = 1;"));
    }

    [Fact]
    public async Task CleanupContentionLeavesTheLeaseUnsettledWithoutACommittedRetry()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        List<PathJobOutcome> calls = [];
        fixture.JobHooks.BeforeSettle = result =>
        {
            calls.Add(result.Outcome);
            throw new TestStorageFailure(PathJobOutcome.StorageBusy);
        };
        await fixture.HintAsync(1, Key);
        fixture.Start();

        PathJobObservation observed = await fixture.NextAsync();
        Assert.Equal(PathJobOutcome.StorageBusy, observed.Outcome);
        Assert.Equal(PathJobDisposition.NotSettled, observed.Disposition);
        Assert.Equal([PathJobOutcome.HashVerified, PathJobOutcome.StorageBusy], calls);
        Assert.Equal("running",
            await fixture.Database.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", observed.JobId));
        Assert.Null(await fixture.Entries.GetByPathAsync(1, Key));
    }

    [Fact]
    public async Task WholeAttemptDeadlineDelaysTheLeaseWithoutPublishingOrStoppingDispatch()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Reader.Lookup = (root, key, token) =>
        {
            if (key == Key)
            {
                entered.TrySetResult();
                Assert.True(token.WaitHandle.WaitOne(Wait));
                token.ThrowIfCancellationRequested();
            }

            return new VerifiedPathLookup.Opened(new TestFile(File(root, key)));
        };
        await fixture.HintAsync(1, Key);
        await fixture.HintAsync(2, Other);
        fixture.Start();
        await entered.Task.WaitAsync(Wait);
        fixture.Clock.Advance(TimeSpan.FromSeconds(20));
        PathJobObservation delayed = await fixture.NextAsync();
        Assert.Equal(PathJobOutcome.JobDeadline, delayed.Outcome);
        Assert.Equal(PathJobDisposition.RetryScheduled, delayed.Disposition);
        Assert.Equal(UtcTimestamp.Format(Start.AddSeconds(50)), await fixture.Database.ScalarTextAsync(
            "SELECT next_attempt_at FROM index_jobs WHERE id = $id AND status = 'queued';", delayed.JobId));
        Assert.Equal(PathJobOutcome.HashVerified, (await fixture.NextAsync()).Outcome);
        Assert.Null(await fixture.Entries.GetByPathAsync(1, Key));
    }

    private static VerifiedPathObservation File(IndexRoot root, string key, DateTimeOffset? modified = null,
        DateTimeOffset? changed = null) =>
        new(new(root.Id, root.PolicyRevision, key.ToLowerInvariant(), IndexEntryType.File, 4, Start.AddDays(-1),
            modified ?? Start.AddDays(-1), "synthetic-file", (changed ?? Start.AddDays(-1)).ToFileTime()), []);

    private sealed class TestFile(
        VerifiedPathObservation observation, Func<CancellationToken, ValueTask<VerifiedPathHash>>? hash = null) : IVerifiedPathFile
    {
        public VerifiedPathObservation Observation => observation;
        public ValueTask<VerifiedPathHash> HashAsync(CancellationToken token) =>
            hash?.Invoke(token) ?? ValueTask.FromResult(new VerifiedPathHash(PathJobOutcome.HashVerified, Digest));
        public PathJobOutcome? Recheck(CancellationToken token) => null;
        public void Dispose() { }
    }

    private sealed class TestReader : IVerifiedPathReader
    {
        internal Func<IndexRoot, string, CancellationToken, VerifiedPathLookup> Lookup { get; set; } =
            (root, key, _) => new VerifiedPathLookup.Opened(new TestFile(File(root, key)));
        internal Func<IndexRoot, CancellationToken, PathJobOutcome?> Probe { get; set; } = (_, _) => null;
        public VerifiedPathLookup Open(IndexRoot root, RootExclusionSnapshot exclusions, string pathKey, CancellationToken token,
            IndexedPathEndpoint? indexed = null) =>
            Lookup(root, pathKey, token);
        public VerifiedRootProbe ProbeRoot(IndexRoot root, CancellationToken token) => new(Probe(root, token));
    }

    private sealed class TestStorageFailure(PathJobOutcome outcome) : Exception
    {
        internal PathJobOutcome Outcome { get; } = outcome;
    }

    private sealed class TestMaintenance(Func<long, CancellationToken, Task<RootCacheDrainResult?>> drain) : IIndexMaintenance
    {
        public Task<RootCacheDrainResult?> DrainRootCacheAsync(long afterRootId, CancellationToken cancellationToken) =>
            drain(afterRootId, cancellationToken);

        public Task<int> PurgeExpiredTombstonesAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.FromResult(0);
    }

    private sealed class ProbedJobs(IPathRecheckJobRepository inner) : IPathRecheckJobRepository
    {
        internal Action? BeforeClaim { get; set; }
        internal Action? BeforeCurrentCheck { get; set; }
        internal Action<PathRecheckResult>? BeforeSettle { get; set; }

        public Task<PathBatchOutcome> TryEnqueuePathsAsync(
            long rootId, long policyRevision, IReadOnlyList<string> keys, DateTimeOffset requestedAt, CancellationToken token) =>
            inner.TryEnqueuePathsAsync(rootId, policyRevision, keys, requestedAt, token);

        public Task<PathRecheckLease?> ClaimPathAsync(
            string owner, TimeSpan duration, IReadOnlyCollection<long> deferredRoots, CancellationToken token)
        {
            BeforeClaim?.Invoke();
            return inner.ClaimPathAsync(owner, duration, deferredRoots, token);
        }

        public Task<PathRecheckContext?> ReadPathContextAsync(PathRecheckLease lease, CancellationToken token) =>
            inner.ReadPathContextAsync(lease, token);

        public Task<bool> IsPathCurrentAsync(PathRecheckLease lease, PathRecheckContext context, CancellationToken token)
        {
            BeforeCurrentCheck?.Invoke();
            return inner.IsPathCurrentAsync(lease, context, token);
        }

        public Task<PathObservationGate> CheckPathObservationAsync(
            PathRecheckLease lease, PathRecheckContext context, VerifiedPathObservation observation, CancellationToken token) =>
            inner.CheckPathObservationAsync(lease, context, observation, token);

        public Task<PathJobSettlement> SettlePathAsync(
            PathRecheckLease lease, PathRecheckContext? context, PathRecheckResult result, CancellationToken token)
        {
            BeforeSettle?.Invoke(result);
            return inner.SettlePathAsync(lease, context, result, token);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new(Wait + Wait);
        private readonly BackgroundJobProcessor _processor;

        private Fixture(DatabaseFixture database, Action<TimeSpan>? observeTimer,
            Func<IIndexMaintenance, IIndexMaintenance>? maintenance)
        {
            Database = database;
            Clock = new(BackgroundJobProcessorTests.Start)
            {
                TimerCreated = due =>
                {
                    observeTimer?.Invoke(due);
                    if (due == TimeSpan.FromSeconds(5))
                    {
                        Polling.Writer.TryWrite(0);
                    }
                    else if (due == TimeSpan.FromMilliseconds(250))
                    {
                        PolicyTimers.Writer.TryWrite(0);
                    }
                },
            };
            Jobs = new(database.Factory, Clock);
            Roots = new(database.Factory);
            Entries = new(database.Factory);
            JobHooks = new(Jobs);
            _processor = new(JobHooks, Roots, Reader, _ => false, new HashSet<long>(), error => (error as TestStorageFailure)?.Outcome,
                observation => Observations.Writer.TryWrite(observation), Clock, maintenance: maintenance?.Invoke(Entries),
                observeMaintenance: issue => MaintenanceIssues.Writer.TryWrite(issue));
        }

        internal DatabaseFixture Database { get; }
        internal TestClock Clock { get; }
        internal SqliteIndexJobRepository Jobs { get; }
        internal SqliteIndexRootRepository Roots { get; }
        internal SqliteFileEntryRepository Entries { get; }
        internal ProbedJobs JobHooks { get; }
        internal TestReader Reader { get; } = new();
        internal Channel<PathJobObservation> Observations { get; } = Channel.CreateUnbounded<PathJobObservation>();
        internal Channel<IndexMaintenanceIssue> MaintenanceIssues { get; } = Channel.CreateUnbounded<IndexMaintenanceIssue>();
        internal Channel<byte> Polling { get; } = Channel.CreateUnbounded<byte>();
        internal Channel<byte> PolicyTimers { get; } = Channel.CreateUnbounded<byte>();
        internal Task Run { get; private set; } = Task.CompletedTask;

        internal static async Task<Fixture> CreateAsync(
            Action<TimeSpan>? observeTimer = null, Func<IIndexMaintenance, IIndexMaintenance>? maintenance = null) =>
            new(await DatabaseFixture.CreateAsync(), observeTimer, maintenance);
        internal void Start() => Run = _processor.RunAsync(_stop.Token);
        internal void Signal() => _processor.SignalWork();
        internal async Task HintAsync(long root, params string[] keys)
        {
            Assert.Equal(PathBatchOutcome.Queued, await Jobs.TryEnqueuePathsAsync(root, 1, keys, Clock.GetUtcNow(), default));
            Signal();
        }

        internal Task<PathJobObservation> NextAsync() => Observations.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        internal async Task<long> AttemptsAsync(long root) => Assert.IsType<long>(Assert.Single(Assert.Single(
            await Database.ReadRowsAsync("SELECT sum(attempts) FROM index_jobs WHERE root_id = $root;", ("$root", root)))));

        internal async Task CancelAsync()
        {
            await _stop.CancelAsync();
            Assert.Same(Run, await Task.WhenAny(Run, Task.Delay(Wait)));
            await Run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await CancelAsync();
            }
            finally
            {
                _stop.Dispose();
                await Database.DisposeAsync();
            }
        }
    }
}
