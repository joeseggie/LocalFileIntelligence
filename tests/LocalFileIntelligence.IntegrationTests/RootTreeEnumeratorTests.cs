using System.Diagnostics.CodeAnalysis;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Indexer;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class RootTreeEnumeratorTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private static readonly IndexRoot EnabledRoot = new(1, @"C:\Synthetic", @"C:\SYNTHETIC", "Synthetic", true,
        IndexRootStatus.Ready, "volume", "directory", 2, 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null);

    [Fact]
    public async Task EmptyOrPreCancelledSelectionDoesNotLookUpOrOpenARoot()
    {
        TestRootRepository roots = new(EnabledRoot);
        TestReader reader = new(_ => throw new InvalidOperationException("The root must not be read."));
        RootTreeEnumerator enumerator = new(roots, reader);
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        Assert.Empty(await enumerator.EnumerateSelectedAsync([], Ignore, Budget, cancellation.Token));
        RootEnumerationResult result = Assert.Single(await enumerator.EnumerateSelectedAsync(
            [1, 2], Ignore, Budget, cancellation.Token));

        Assert.Equal(1, result.RootId);
        Assert.Equal(ScanStatus.Cancelled, result.ToNonSuccessStatus());
        Assert.Equal(0, roots.Reads);
        Assert.Equal(0, reader.Opens);
    }

    [Theory]
    [InlineData(true, RootEnumerationFailure.RootIneligible)]
    [InlineData(false, RootEnumerationFailure.RootNotFound)]
    public async Task DisabledAndUnknownSelectionsNeverReachTheReader(bool exists, RootEnumerationFailure reason)
    {
        TestRootRepository roots = new(exists ? EnabledRoot with { Enabled = false } : null);
        TestReader reader = new(_ => throw new InvalidOperationException("The root must not be read."));
        RootEnumerationResult result = Assert.Single(await new RootTreeEnumerator(roots, reader)
            .EnumerateSelectedAsync([1], Ignore, Budget));

        Assert.Equal(reason, result.Failure);
        Assert.Equal(ScanStatus.Incomplete, result.ToNonSuccessStatus());
        Assert.Equal(0, reader.Opens);
    }

    [Fact]
    public async Task DisposedRootRepositoryIsNotReportedAsAnOrdinaryScanFailure()
    {
        TestRootRepository roots = new(EnabledRoot)
        {
            OnRead = () => throw new ObjectDisposedException("Synthetic repository"),
        };
        TestReader reader = new(Discovery);
        RootTreeEnumerator enumerator = new(roots, reader);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => enumerator.EnumerateSelectedAsync([1], Ignore, Budget));

        Assert.Equal(0, reader.Opens);
    }

    [Fact]
    public async Task FrozenClockUsesOnlyBookendReadsForAWideDirectoryWalk()
    {
        TestRootRepository roots = new(EnabledRoot);
        TestReader reader = new(index => index < 1000 ? Discovery(index) : null);
        RootTreeEnumerator enumerator = new(roots, reader, new TestClock(), maximumDepth: 2);
        int consumed = 0;
        RootEnumerationResult result = Assert.Single(await enumerator.EnumerateSelectedAsync([1], (_, _, _) =>
        {
            consumed++;
            return ValueTask.CompletedTask;
        }, Budget));

        Assert.True(result.Exhausted);
        Assert.Null(result.ToNonSuccessStatus());
        Assert.Equal(1000, consumed);
        Assert.Equal(2, roots.Reads);
        Assert.Equal(1, reader.Rechecks);
        Assert.True(reader.Disposed);
    }

    [Fact]
    public async Task ActivePullThrottlesPolicyReadsButChecksAgainAtExhaustion()
    {
        TestClock clock = new();
        List<long> lookupMilliseconds = [];
        TestRootRepository roots = new(EnabledRoot)
        {
            OnRead = () => lookupMilliseconds.Add(clock.GetTimestamp() / TimeSpan.TicksPerMillisecond),
        };
        TestReader reader = new(index =>
        {
            if (index < 50)
            {
                return Discovery(index);
            }

            roots.Current = EnabledRoot with { PolicyRevision = 3 };
            return null;
        });
        RootTreeEnumerator enumerator = new(roots, reader, clock, maximumDepth: 2);
        RootEnumerationResult result = Assert.Single(await enumerator.EnumerateSelectedAsync([1], (_, _, _) =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(10));
            return ValueTask.CompletedTask;
        }, Budget));

        Assert.Equal(new long[] { 0, 250, 500, 500 }, lookupMilliseconds);
        Assert.Equal(RootEnumerationFailure.PolicyChanged, result.Failure);
        Assert.False(result.Exhausted);
    }

    [Theory]
    [InlineData(false, 50)]
    [InlineData(true, 49)]
    public async Task ActiveWalkStopsDispatchWhenPolicyRefreshObservesAPauseOrRevisionChange(
        bool revise, int expectedDeliveries)
    {
        TestClock clock = new();
        TimeSpan tick = TimeSpan.FromMilliseconds(10);
        TestRootRepository roots = new(EnabledRoot);
        TestReader reader = new(index =>
        {
            if (revise && index == 49)
            {
                clock.Advance(tick);
            }

            return index < 60 ? Discovery(index) : null;
        });
        RootTreeEnumerator enumerator = new(roots, reader, clock, maximumDepth: 2);
        int delivered = 0;
        RootEnumerationResult result = Assert.Single(await enumerator.EnumerateSelectedAsync([1], (_, _, _) =>
        {
            if (++delivered == 30)
            {
                roots.Current = revise ? EnabledRoot with { PolicyRevision = 3 }
                    : EnabledRoot with { Status = IndexRootStatus.Paused };
            }

            clock.Advance(tick);
            return ValueTask.CompletedTask;
        }, Budget));

        Assert.Equal(RootEnumerationFailure.PolicyChanged, result.Failure);
        Assert.Equal(expectedDeliveries, delivered);
        Assert.Equal(50, reader.Reads);
        Assert.Equal(3, roots.Reads);
        Assert.Equal(0, reader.Rechecks);
        Assert.True(reader.Disposed);
    }

    [Theory]
    [InlineData(false, RootEnumerationFailure.PolicyChanged)]
    [InlineData(true, RootEnumerationFailure.Deadline)]
    public async Task StalledConsumerBackpressuresReadsAndStopsOnPauseOrDeadline(
        bool deadlineExpires, RootEnumerationFailure reason)
    {
        TestClock clock = new();
        TestRootRepository roots = new(EnabledRoot);
        TestReader reader = new(Discovery);
        RootTreeEnumerator enumerator = new(roots, reader, clock, maximumDepth: 2);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource cleanup = new();
        Task<IReadOnlyList<RootEnumerationResult>> scan = enumerator.EnumerateSelectedAsync([1], async (_, _, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, deadlineExpires ? TimeSpan.FromMilliseconds(250) : Budget, cleanup.Token);

        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            if (!deadlineExpires)
            {
                roots.Current = EnabledRoot with { Status = IndexRootStatus.Paused };
            }

            clock.Advance(TimeSpan.FromMilliseconds(249));
            Assert.Equal(1, roots.Reads);
            Assert.Equal(1, reader.Reads);
            Assert.False(scan.IsCompleted);

            clock.Advance(TimeSpan.FromMilliseconds(1));
            RootEnumerationResult result = Assert.Single(await scan.WaitAsync(TestTimeout));
            Assert.Equal(reason, result.Failure);
            Assert.Equal(ScanStatus.Incomplete, result.ToNonSuccessStatus());
            Assert.Equal(1, reader.Reads);
            Assert.Equal(0, reader.Rechecks);
            Assert.True(reader.Disposed);
        }
        finally
        {
            await cleanup.CancelAsync();
            await scan.WaitAsync(TestTimeout);
        }
    }

    private static RootEnumerationRecord Discovery(int index) => new RootEnumerationRecord.Entry(
        new RootEnumerationEntry(1, EnabledRoot.PolicyRevision, $"dir-{index}", IndexEntryType.Directory, "identity",
            FileAttributes.Directory));

    private static ValueTask Ignore(RootEnumerationEntry entry, Guid correlationId, CancellationToken token) =>
        ValueTask.CompletedTask;

    internal sealed class TestRootRepository(IndexRoot? root) : IIndexRootRepository
    {
        private int _reads;
        internal int Reads => Volatile.Read(ref _reads);
        internal IndexRoot? Current { get; set; } = root;
        internal Action? OnRead { get; init; }

        public Task<IndexRoot?> GetByIdAsync(long id, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _reads);
            OnRead?.Invoke();
            IndexRoot? snapshot = Current;
            return Task.FromResult(snapshot?.Id == id ? snapshot : null);
        }

        public Task<IndexRoot> AddAsync(IndexRootRegistration registration, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<IndexRoot>> ListAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<IndexRoot?> UpdateDetailsAsync(
            long id, string displayName, DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<IndexRoot?> UpdateStateAsync(
            long id, bool enabled, IndexRootStatus status, DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<bool> RemoveAsync(long id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class TestReader(Func<int, RootEnumerationRecord?> next) : IEnrolledTreeReader, IEnrolledTreeCursor
    {
        internal int Opens { get; private set; }
        internal int Reads { get; private set; }
        internal int Rechecks { get; private set; }
        internal bool Disposed { get; private set; }

        public IEnrolledTreeCursor Open(IndexRoot root, int maximumDepth)
        {
            Opens++;
            return this;
        }

        public bool TryReadNext([NotNullWhen(true)] out RootEnumerationRecord? record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            record = next(Reads++);
            return record is not null;
        }

        public RootEnumerationFailure? RecheckRoot(CancellationToken cancellationToken)
        {
            Rechecks++;
            return null;
        }

        public void Dispose() => Disposed = true;
    }

    internal sealed class TestClock : TimeProvider
    {
        private readonly List<OneShotTimer> _timers = [];
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _timestamp);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            OneShotTimer timer = new(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        internal void Advance(TimeSpan amount)
        {
            OneShotTimer[] due;
            lock (_timers)
            {
                _timestamp += amount.Ticks;
                due = _timers.Where(timer => timer.Due <= _timestamp).ToArray();
                _timers.RemoveAll(timer => timer.Due <= _timestamp);
            }

            foreach (OneShotTimer timer in due)
            {
                timer.Fire();
            }
        }

        private sealed class OneShotTimer(TestClock clock, TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;
            internal long Due { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                lock (clock._timers)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    clock._timers.Remove(this);
                    if (dueTime != Timeout.InfiniteTimeSpan)
                    {
                        Due = clock._timestamp + dueTime.Ticks;
                        clock._timers.Add(this);
                    }

                    return true;
                }
            }

            internal void Fire() => callback(state);

            public void Dispose()
            {
                lock (clock._timers)
                {
                    _disposed = true;
                    clock._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
