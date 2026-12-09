using System.Threading.Channels;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Storage;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using DatabaseFixture = LocalFileIntelligence.IntegrationTests.ScanAndJobRepositoryTests.DatabaseFixture;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class BackgroundJobProcessorTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private const string Key = "HOT.TXT";
    private const string Other = "OTHER.TXT";
    private static readonly string Digest = new('b', 64);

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
        fixture.Clock.Advance(duration);
        Assert.Equal(2, (await fixture.Jobs.ClaimPathAsync("second", duration, [], default))?.Attempt);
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
            Assert.Equal(PathJobOutcome.Stopped, (await fixture.NextAsync()).Outcome);
            PathRecheckLease fresh = Assert.IsType<PathRecheckLease>(
                await fixture.Jobs.ClaimPathAsync("fresh", duration, [], default));
            Assert.NotEqual(old.Id, fresh.Id);
            Assert.Equal(1, fresh.Attempt);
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
        Assert.True(drained.Task.IsCompletedSuccessfully);
        Assert.Equal(1, await fixture.AttemptsAsync(1));
        Assert.Equal(staysBusy ? "queued" : "completed",
            await fixture.Database.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", result.JobId));
        Assert.Equal(staysBusy ? null : Digest, (await fixture.Entries.GetByPathAsync(1, Key))?.Sha256);
    }

    [Theory]
    [InlineData(PathJobOutcome.HashBusy, true)]
    [InlineData(PathJobOutcome.HashReadFailed, true)]
    [InlineData(PathJobOutcome.PathAccessDenied, false)]
    [InlineData(PathJobOutcome.PathUnsafe, false)]
    [InlineData(PathJobOutcome.PathInvalidMetadata, false)]
    [InlineData(PathJobOutcome.PathBusy, false)]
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
        FileEntry? entry = await fixture.Entries.GetByPathAsync(1, Key);
        Assert.Equal(metadataOnly, entry is not null);
        Assert.Null(entry?.Sha256);
        Assert.Equal(metadataOnly ? "completed" : "failed", await fixture.Database.ScalarTextAsync(
            "SELECT status FROM index_jobs WHERE id = $id;", observed.JobId));
        Assert.Equal(1, await fixture.Database.ScalarAsync("SELECT count(*) FROM index_jobs;"));
        Assert.Equal(0, await fixture.Database.ScalarAsync("SELECT count(*) FROM path_recheck_jobs;"));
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
        public VerifiedPathLookup Open(IndexRoot root, RootExclusionSnapshot exclusions, string pathKey, CancellationToken token) =>
            Lookup(root, pathKey, token);
        public PathJobOutcome? ProbeRoot(IndexRoot root, CancellationToken token) => Probe(root, token);
    }

    private sealed class TestStorageFailure(PathJobOutcome outcome) : Exception
    {
        internal PathJobOutcome Outcome { get; } = outcome;
    }

    private sealed class ProbedJobs(IPathRecheckJobRepository inner) : IPathRecheckJobRepository
    {
        internal Action? BeforeClaim { get; set; }
        internal Action? BeforeCurrentCheck { get; set; }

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

        public Task<PathJobOutcome> SettlePathAsync(
            PathRecheckLease lease, PathRecheckContext? context, PathRecheckResult result, CancellationToken token) =>
            inner.SettlePathAsync(lease, context, result, token);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new(Wait + Wait);
        private readonly BackgroundJobProcessor _processor;

        private Fixture(DatabaseFixture database)
        {
            Database = database;
            Clock = new(BackgroundJobProcessorTests.Start)
            {
                TimerCreated = due =>
                {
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
                observation => Observations.Writer.TryWrite(observation), Clock);
        }

        internal DatabaseFixture Database { get; }
        internal TestClock Clock { get; }
        internal SqliteIndexJobRepository Jobs { get; }
        internal SqliteIndexRootRepository Roots { get; }
        internal SqliteFileEntryRepository Entries { get; }
        internal ProbedJobs JobHooks { get; }
        internal TestReader Reader { get; } = new();
        internal Channel<PathJobObservation> Observations { get; } = Channel.CreateUnbounded<PathJobObservation>();
        internal Channel<byte> Polling { get; } = Channel.CreateUnbounded<byte>();
        internal Channel<byte> PolicyTimers { get; } = Channel.CreateUnbounded<byte>();
        internal Task Run { get; private set; } = Task.CompletedTask;

        internal static async Task<Fixture> CreateAsync() => new(await DatabaseFixture.CreateAsync());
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
