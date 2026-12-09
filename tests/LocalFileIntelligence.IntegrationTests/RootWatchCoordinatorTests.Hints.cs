using System.Text.Json;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.WindowsService;
using LocalFileIntelligence.WindowsService.Diagnostics;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class RootWatchCoordinatorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativeLossIsDueWithoutWaitingForOrdinaryHints(bool ordinaryFirst)
    {
        TestWatcher watcher = new();
        Scheduler jobs = new();
        TestClock clock = new(Start);
        RootWatchCoordinator coordinator = Create(new(Root(1)), jobs, watcher, clock);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            FakeWatch watch = Assert.Single(watcher.Armed);
            if (ordinaryFirst)
            {
                watch.Emit(new RootWatchRecord(RootWatchAction.Changed, "synthetic.txt"));
                await coordinator.RefreshAsync(CancellationToken.None);
                Assert.Empty(jobs.Requests);
            }

            watch.Emit(RootWatchNotification.Loss);
            clock.Advance(TimeSpan.FromMilliseconds(100));
            watch.Emit(new RootWatchRecord(RootWatchAction.Created, "later.txt"));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal((1L, 1L), Assert.Single(jobs.Requests));
            clock.Advance(TimeSpan.FromSeconds(5));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Single(jobs.Requests);
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("contention")]
    [InlineData("deadline")]
    public async Task PolicyReadMustSucceedBeforeArmAndDelayedArmMarksCoverageGap(string failure)
    {
        TestRoots roots = new(Root(1));
        TestWatcher watcher = new();
        Scheduler jobs = new();
        Observer observer = new();
        TestClock clock = new(Start);
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock, observer);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        roots.ReadingPolicy = async (_, _, token) =>
        {
            calls++;
            if (failure == "missing")
            {
                return null;
            }

            if (failure == "deadline")
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            throw new IndexRootReadException(new SqliteException("synthetic busy", 5));
        };
        try
        {
            Task refresh = coordinator.RefreshAsync(CancellationToken.None);
            if (failure == "deadline")
            {
                await entered.Task.WaitAsync(Wait);
                clock.Advance(TimeSpan.FromSeconds(5));
            }

            await refresh.WaitAsync(Wait);
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(1, calls);
            Assert.Empty(watcher.Armed);
            Assert.Empty(jobs.Requests);
            if (failure == "missing")
            {
                Assert.Empty(observer.Records);
            }
            else
            {
                Assert.Equal(RootWatchEvent.ScheduleFailed, Assert.Single(observer.Records).Event);
            }

            roots.ReadingPolicy = null;
            clock.Advance(TimeSpan.FromSeconds(failure == "missing" ? 5 : 1));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Single(watcher.Armed);
            Assert.Equal((1L, 1L), Assert.Single(jobs.Requests));
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstHintRetriesFromOneSecondAfterArmRecovers(bool hintDuringArm)
    {
        TestRoots roots = new(Root(1))
        {
            ReadFailure = _ => new IndexRootReadException(new SqliteException("synthetic busy", 5)),
        };
        RootWatchRecord hint = new(RootWatchAction.Changed, "synthetic.txt");
        TestWatcher watcher = new() { AfterArm = hintDuringArm ? watch => watch.Emit(hint) : null };
        Scheduler jobs = new();
        TestClock clock = new(Start);
        Observer observer = new();
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock, observer);
        try
        {
            foreach (int seconds in new[] { 1, 5, 30 })
            {
                await coordinator.RefreshAsync(CancellationToken.None);
                Assert.Empty(watcher.Armed);
                clock.Advance(TimeSpan.FromSeconds(seconds));
            }

            roots.ReadFailure = null;
            await coordinator.RefreshAsync(CancellationToken.None);
            FakeWatch watch = Assert.Single(watcher.Armed);
            Assert.Empty(jobs.Requests);
            if (!hintDuringArm)
            {
                watch.Emit(hint);
            }

            clock.Advance(TimeSpan.FromMilliseconds(500));
            jobs.Enqueue = static (_, _, _) => Task.FromException<ReconcileEnqueueOutcome>(new SqliteException("synthetic busy", 5));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal((1L, 1L), Assert.Single(jobs.Requests));
            Assert.False(watch.Disposed);
            Assert.DoesNotContain(observer.Records, record => record.Event == RootWatchEvent.Suspended);

            jobs.Enqueue = null;
            clock.Advance(TimeSpan.FromMilliseconds(999));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Single(jobs.Requests);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(new[] { (1L, 1L), (1L, 1L) }, jobs.Requests);
            Assert.Same(watch, Assert.Single(watcher.Armed));
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task RevisedRulesApplyBeforeAdmissionAndDiscardOldWorkWithoutRearming()
    {
        TestRoots roots = new(Root(1));
        TestWatcher watcher = new();
        Scheduler jobs = new();
        TestClock clock = new(Start);
        Observer observer = new();
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock, observer);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            FakeWatch watch = Assert.Single(watcher.Armed);
            watch.Emit(new RootWatchRecord(RootWatchAction.Created, @"cache\formerly-eligible.txt"));
            roots.Registered[1] = Root(1, revision: 2);
            roots.ReadingPolicy = (id, revision, _) =>
                Task.FromResult<RootExclusionSnapshot?>(new(id, revision, new([new("cache", true)])));
            coordinator.RequestRefresh();
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal((1L, 2L), Assert.Single(jobs.Requests));

            RootWatchRecord[] excluded = Enumerable.Range(0, 90)
                .Select(i => new RootWatchRecord(RootWatchAction.Changed, $@"cache\file-{i}-{new string('x', 220)}")).ToArray();
            watch.Emit(excluded);
            watch.Emit(excluded);
            clock.Advance(TimeSpan.FromSeconds(5));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Single(jobs.Requests);
            Assert.Empty(observer.Records);

            watch.Emit([.. excluded, new(RootWatchAction.Changed, @"cache-old\eligible.txt")]);
            clock.Advance(TimeSpan.FromMilliseconds(500));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(new[] { (1L, 2L), (1L, 2L) }, jobs.Requests);
            Assert.Same(watch, Assert.Single(watcher.Armed));
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task SaturationWhileAdmissionWaitsIsIsolatedAndRateLimited()
    {
        TestRoots roots = new(Root(1), Root(2));
        TestWatcher watcher = new();
        Scheduler jobs = new();
        Observer observer = new();
        TestClock clock = new(Start);
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock, observer);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            FakeWatch busy = watcher.Armed[0];
            busy.Emit(new RootWatchRecord(RootWatchAction.Changed, "first.txt"));
            clock.Advance(TimeSpan.FromMilliseconds(500));
            roots.Reading = async (id, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return roots.Registered.GetValueOrDefault(id);
            };
            Task admission = coordinator.RefreshAsync(CancellationToken.None);
            try
            {
                await entered.Task.WaitAsync(Wait);
                RootWatchRecord[] burst = Enumerable.Range(0, 1000)
                    .Select(i => new RootWatchRecord(RootWatchAction.Changed, $"bulk-{i}.txt")).ToArray();
                for (int i = 0; i < 5; i++)
                {
                    busy.Emit(burst);
                }
            }
            finally
            {
                release.TrySetResult();
                await admission.WaitAsync(Wait);
            }

            Assert.Equal((1L, 1L), Assert.Single(jobs.Requests));
            RootWatchObservation saturation = Assert.Single(observer.Records);
            Assert.Equal(RootWatchEvent.HintSaturated, saturation.Event);
            Assert.Equal(1L, saturation.RootId);
            using JsonDocument document = JsonDocument.Parse(WorkerDiagnosticEvent.FromWatch(saturation).Encode(Guid.NewGuid(), Start));
            Assert.Equal("ROOT_WATCH_HINT_SATURATED", document.RootElement.GetProperty("code").GetString());
            Assert.Equal("info", document.RootElement.GetProperty("level").GetString());
            busy.Emit(Enumerable.Range(0, 33).Select(i => new RootWatchRecord(RootWatchAction.Created, $"next-{i}")).ToArray());
            clock.Advance(TimeSpan.FromSeconds(5));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(new[] { (1L, 1L), (1L, 1L) }, jobs.Requests);
            Assert.Single(observer.Records);
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task RejectsManyMalformedNamesWithoutDroppingEligibleSiblingsOrSignalingLoss()
    {
        TestWatcher watcher = new();
        Scheduler jobs = new();
        Observer observer = new();
        TestClock clock = new(Start);
        RootWatchCoordinator coordinator = Create(new(Root(1)), jobs, watcher, clock, observer);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            FakeWatch watch = Assert.Single(watcher.Armed);
            RootWatchRecord invalid = new(RootWatchAction.Changed, "..");
            watch.Emit([new(RootWatchAction.Created, "first"), .. Enumerable.Repeat(invalid, 3000),
                new(RootWatchAction.Changed, "last")]);
            await coordinator.RefreshAsync(CancellationToken.None);
            AssertRejectedNotice(Assert.Single(observer.Records), 2999);
            Assert.Empty(jobs.Requests);

            TimeSpan quietPeriod = TimeSpan.FromMilliseconds(500);
            clock.Advance(quietPeriod);
            watch.Emit(invalid, invalid, invalid);
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal((1L, 1L), Assert.Single(jobs.Requests));
            Assert.Single(observer.Records);

            clock.Advance(TimeSpan.FromMinutes(5) - quietPeriod);
            watch.Emit(invalid, invalid);
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(2, observer.Records.Count);
            AssertRejectedNotice(observer.Records[1], 4);
            Assert.Single(jobs.Requests);
        }
        finally
        {
            await coordinator.StopAsync();
        }

        static void AssertRejectedNotice(RootWatchObservation observation, int suppressedCount)
        {
            Assert.Equal(RootWatchEvent.HintRejected, observation.Event);
            Assert.Equal(suppressedCount, observation.SuppressedCount);
            using JsonDocument document = JsonDocument.Parse(WorkerDiagnosticEvent.FromWatch(observation).Encode(Guid.NewGuid(), Start));
            Assert.Equal(suppressedCount, document.RootElement.GetProperty("suppressed_count").GetInt32());
        }
    }

    [Theory]
    [InlineData(ReconcileEnqueueOutcome.Queued, 5)]
    [InlineData(ReconcileEnqueueOutcome.AlreadyRunning, 30)]
    public async Task LaterHintsSurviveAnAwaitedEnqueue(ReconcileEnqueueOutcome outcome, int cooldown)
    {
        TestWatcher watcher = new();
        Scheduler jobs = new();
        TestClock clock = new(Start);
        RootWatchCoordinator coordinator = Create(new(Root(1)), jobs, watcher, clock);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            FakeWatch watch = Assert.Single(watcher.Armed);
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<ReconcileEnqueueOutcome> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            jobs.Enqueue = async (_, _, token) =>
            {
                entered.TrySetResult();
                return await release.Task.WaitAsync(token);
            };
            watch.Emit(new RootWatchRecord(RootWatchAction.Changed, "first.txt"));
            clock.Advance(TimeSpan.FromMilliseconds(500));
            Task admission = coordinator.RefreshAsync(CancellationToken.None);
            try
            {
                await entered.Task.WaitAsync(Wait);
                watch.Emit(new RootWatchRecord(RootWatchAction.Deleted, "later.txt"));
                clock.Advance(TimeSpan.FromMilliseconds(500));
            }
            finally
            {
                release.TrySetResult(outcome);
                await admission.WaitAsync(Wait);
            }

            jobs.Enqueue = null;
            clock.Advance(TimeSpan.FromSeconds(cooldown) - TimeSpan.FromMilliseconds(1));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Single(jobs.Requests);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(new[] { (1L, 1L), (1L, 1L) }, jobs.Requests);
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredPathsMergeWithNewArrivalsAndOnlySaturationFallsBack(bool saturate)
    {
        TestRoots roots = new(Root(1), Root(2));
        TestWatcher watcher = new();
        Scheduler markers = new();
        TestClock clock = new(Start);
        Observer observer = new();
        PathScheduler paths = new();
        int wakes = 0;
        RootWatchCoordinator coordinator = new(roots, markers, watcher, _ => false,
            error => WorkerCommand.ClassifyWatchStorageFailure(error, true),
            new Dictionary<long, long> { [1] = 1, [2] = 1 }, new HashSet<long>(), observer, clock, paths, () => wakes++);
        try
        {
            await coordinator.RefreshAsync(default);
            FakeWatch first = watcher.Armed[0];
            FakeWatch second = watcher.Armed[1];
            string[] captured = saturate
                ? Enumerable.Range(0, 32).Select(i => $"CAPTURED{i:D2}.TXT").ToArray() : ["CAPTURED.TXT"];
            first.Emit(captured.Select(key => new RootWatchRecord(RootWatchAction.Changed, key)).ToArray());
            second.Emit(new RootWatchRecord(RootWatchAction.Created, "other.txt"));
            paths.Enqueue = id =>
            {
                if (id == first.RootId)
                {
                    first.Emit(new RootWatchRecord(RootWatchAction.Changed, "later.txt"));
                    return PathBatchOutcome.CapacityDeferred;
                }

                return PathBatchOutcome.Queued;
            };
            clock.Advance(TimeSpan.FromMilliseconds(500));
            await coordinator.RefreshAsync(default);
            Assert.Equal(captured, paths.Requests[0].Keys);
            Assert.Equal((2L, "OTHER.TXT"), (paths.Requests[1].Root, Assert.Single(paths.Requests[1].Keys)));
            Assert.Equal(1, wakes);
            Assert.Empty(markers.Requests);

            paths.Enqueue = _ => PathBatchOutcome.Queued;
            clock.Advance(TimeSpan.FromMilliseconds(4999));
            await coordinator.RefreshAsync(default);
            Assert.Equal(2, paths.Requests.Count);
            Assert.Empty(markers.Requests);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await coordinator.RefreshAsync(default);
            if (saturate)
            {
                Assert.Equal((1L, 1L), Assert.Single(markers.Requests));
                Assert.Single(observer.Records, record => record.Event == RootWatchEvent.HintSaturated);
                Assert.Equal(2, paths.Requests.Count);
                Assert.Equal(1, wakes);
            }
            else
            {
                Assert.Empty(markers.Requests);
                Assert.Equal(new[] { "CAPTURED.TXT", "LATER.TXT" }, paths.Requests.Last().Keys);
                Assert.Equal(2, wakes);
            }
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    private sealed class PathScheduler : IPathRecheckScheduler
    {
        internal List<(long Root, string[] Keys)> Requests { get; } = [];
        internal Func<long, PathBatchOutcome> Enqueue { get; set; } = _ => PathBatchOutcome.Queued;

        public Task<PathBatchOutcome> TryEnqueuePathsAsync(long rootId, long policyRevision, IReadOnlyList<string> keys,
            DateTimeOffset requestedAt, CancellationToken token)
        {
            Requests.Add((rootId, keys.ToArray()));
            return Task.FromResult(Enqueue(rootId));
        }
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("remove")]
    [InlineData("binding")]
    public async Task RevocationCancelsPendingDebounceAndIgnoresRetiredCallbacks(string reason)
    {
        TestRoots roots = new(Root(1));
        TestWatcher watcher = new();
        Scheduler jobs = new();
        TestClock clock = new(Start);
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            FakeWatch retired = Assert.Single(watcher.Armed);
            retired.Emit(new RootWatchRecord(RootWatchAction.RenameOld, "synthetic.txt"));
            switch (reason)
            {
                case "disable":
                    roots.Registered[1] = Root(1, revision: 2, enabled: false);
                    break;
                case "remove":
                    roots.Registered.Remove(1);
                    break;
                case "binding":
                    retired.RecheckFailure = watcher.ArmFailure = new(RootWatchFailureReason.Replaced);
                    break;
            }

            coordinator.RequestRefresh();
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.True(retired.Disposed);
            retired.Emit(RootWatchNotification.Loss);
            retired.Emit(new RootWatchRecord(RootWatchAction.Created, "retired.txt"));
            clock.Advance(TimeSpan.FromSeconds(3));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Empty(jobs.Requests);

            if (reason != "remove")
            {
                watcher.ArmFailure = null;
                roots.Registered[1] = Root(1, revision: 3);
                coordinator.RequestRefresh();
            }

            clock.Advance(TimeSpan.FromSeconds(5));
            await coordinator.RefreshAsync(CancellationToken.None);
            if (reason == "remove")
            {
                Assert.Empty(jobs.Requests);
                Assert.Single(watcher.Armed);
            }
            else
            {
                Assert.NotSame(retired, watcher.Armed[1]);
                Assert.Equal((1L, 3L), Assert.Single(jobs.Requests));
                retired.Emit(RootWatchNotification.Loss);
                clock.Advance(TimeSpan.FromSeconds(6));
                await coordinator.RefreshAsync(CancellationToken.None);
                Assert.Single(jobs.Requests);
            }
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopCancelsPendingWorkWithoutFlushing(bool blockAdmission)
    {
        using CancellationTokenSource stop = new();
        TaskCompletionSource<FakeWatch> armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan window = TimeSpan.FromMilliseconds(500);
        TestRoots roots = new(Root(1));
        TestWatcher watcher = new()
        {
            AfterArm = watch =>
            {
                if (blockAdmission)
                {
                    roots.Reading = async (_, token) =>
                    {
                        entered.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                        return null;
                    };
                }

                watch.Emit(new RootWatchRecord(RootWatchAction.Changed, "unflushed.txt"));
                armed.SetResult(watch);
            },
        };
        Scheduler jobs = new();
        TestClock clock = new(Start)
        {
            TimerCreated = due =>
            {
                if (due == window)
                {
                    waiting.TrySetResult();
                }
            },
        };
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock);
        Task run = coordinator.RunAsync(stop.Token);
        FakeWatch watch;
        try
        {
            watch = await armed.Task.WaitAsync(Wait);
            await waiting.Task.WaitAsync(Wait);
            if (blockAdmission)
            {
                clock.Advance(window);
                await entered.Task.WaitAsync(Wait);
            }
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Wait));
        }

        Assert.True(watch.Disposed);
        clock.Advance(TimeSpan.FromSeconds(10));
        watch.Emit(RootWatchNotification.Loss);
        Assert.Empty(jobs.Requests);
    }
}
