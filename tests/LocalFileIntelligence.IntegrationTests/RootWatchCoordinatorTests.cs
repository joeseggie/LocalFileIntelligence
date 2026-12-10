using System.Text.Json;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using LocalFileIntelligence.WindowsService.Diagnostics;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class RootWatchCoordinatorTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task EveryEligibleRegistrationQueuesOnFirstArm()
    {
        TestRoots roots = new(Root(1), Root(2), Root(3, status: IndexRootStatus.Scanning), Root(4, enabled: false),
            Root(5, status: IndexRootStatus.Error), Root(6, status: IndexRootStatus.Scanning), Root(7));
        TestWatcher watcher = new();
        Scheduler jobs = new();
        TestClock clock = new(Start);
        RootWatchCoordinator coordinator = new(roots, jobs, watcher, root => root.Id == 7,
            error => WorkerCommand.ClassifyWatchStorageFailure(error, true), new Observer(), clock,
            isRecoveryHeld: id => id == 6);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(new long[] { 1, 2, 3, 5 }, watcher.Armed.Select(static watch => watch.RootId));
            Assert.Equal(new long[] { 1, 2, 3, 5 }, jobs.Requests.Select(static request => request.Root));

            roots.Registered[4] = Root(4, revision: 2);
            coordinator.RequestRefresh();
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal((4L, 2L), jobs.Requests.Last());
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task SnapshotContentionPreservesWatchesAndBlocksWritesUntilExhaustion()
    {
        TestRoots roots = new(Root(1), Root(2));
        TestWatcher watcher = new();
        Scheduler jobs = new();
        TestClock clock = new(Start);
        Observer observer = new();
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock, observer);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            roots.ListFailure = new SqliteException("synthetic protocol failure", 15);
            coordinator.RequestRefresh();
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.All(watcher.Armed, static watch => Assert.False(watch.Disposed));
            Assert.Empty(jobs.Requests);

            roots.ListFailure = null;
            clock.Advance(TimeSpan.FromSeconds(1));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Empty(jobs.Requests);
            Assert.Equal(2, watcher.Armed.Count);

            roots.ListFailure = new SqliteException("synthetic busy", 5 | 0x100);
            coordinator.RequestRefresh();
            await coordinator.RefreshAsync(CancellationToken.None);
            watcher.Armed[0].Emit(RootWatchNotification.Loss);
            roots.Registered.Add(3, Root(3));
            foreach (int delay in new[] { 1, 5 })
            {
                clock.Advance(TimeSpan.FromSeconds(delay));
                await coordinator.RefreshAsync(CancellationToken.None);
                Assert.All(watcher.Armed, static watch => Assert.False(watch.Disposed));
                Assert.Empty(jobs.Requests);
                Assert.Equal(2, watcher.Armed.Count);
            }

            clock.Advance(TimeSpan.FromSeconds(30));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.All(watcher.Armed, static watch => Assert.True(watch.Disposed));
            roots.ListFailure = null;
            clock.Advance(TimeSpan.FromSeconds(59));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Empty(jobs.Requests);
            clock.Advance(TimeSpan.FromSeconds(1));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(new long[] { 1, 2, 3 }, jobs.Requests.Select(static request => request.Root).Order());
            RootWatchObservation snapshotFailure = Assert.Single(observer.Records,
                static record => record.Event == RootWatchEvent.SnapshotFailed);
            Assert.Null(snapshotFailure.RootId);
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task UnsafeSnapshotAndWrappedAdmissionSuspendAndRecoverOnlyWhenVerified()
    {
        TestRoots roots = new(Root(1), Root(2));
        TestWatcher watcher = new();
        Scheduler jobs = new();
        TestClock clock = new(Start);
        Observer observer = new();
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock, observer);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            roots.ReadFailure = (id) => id == 1
                ? new IndexRootReadException(new InstalledStorageGuardException(WorkerStorageFailure.UnsafeAcl)) : null;
            watcher.Armed[0].Emit(RootWatchNotification.Loss);
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.True(watcher.Armed[0].Disposed);
            Assert.False(watcher.Armed[1].Disposed);
            Assert.Empty(jobs.Requests);

            roots.ReadFailure = null;
            clock.Advance(TimeSpan.FromSeconds(1));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal((1L, 1L), Assert.Single(jobs.Requests));

            roots.ListFailure = new InvalidDataException("synthetic invalid snapshot");
            coordinator.RequestRefresh();
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.All(watcher.Armed, static watch => Assert.True(watch.Disposed));
            clock.Advance(TimeSpan.FromMinutes(6));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Single(jobs.Requests);
            Assert.Equal(2, observer.Records.Count(static record => record.Event == RootWatchEvent.SnapshotFailed));
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task OverflowCarriesAcrossPolicyChangeAndWaitsForRunningJobWithoutLosingNewSignals()
    {
        TestRoots roots = new(Root(1));
        TestWatcher watcher = new();
        Scheduler jobs = new();
        TestClock clock = new(Start);
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            FakeWatch watch = Assert.Single(watcher.Armed);
            watch.Emit(RootWatchNotification.Loss);
            jobs.Enqueue = (root, revision, token) =>
            {
                if (revision == 1)
                {
                    roots.Registered[root] = Root(root, revision: 2);
                    return Task.FromResult(ReconcileEnqueueOutcome.NotAdmitted);
                }

                if (jobs.Requests.Count == 2)
                {
                    return Task.FromResult(ReconcileEnqueueOutcome.AlreadyRunning);
                }

                if (jobs.Requests.Count == 3)
                {
                    watch.Emit(RootWatchNotification.Loss);
                }

                return Task.FromResult(ReconcileEnqueueOutcome.Queued);
            };
            await coordinator.RefreshAsync(CancellationToken.None);
            clock.Advance(TimeSpan.FromSeconds(1));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(new[] { (1L, 1L), (1L, 2L) }, jobs.Requests);
            clock.Advance(TimeSpan.FromSeconds(29));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(2, jobs.Requests.Count);
            clock.Advance(TimeSpan.FromSeconds(1));
            await coordinator.RefreshAsync(CancellationToken.None);
            await coordinator.RefreshAsync(CancellationToken.None);
            clock.Advance(TimeSpan.FromSeconds(5));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(4, jobs.Requests.Count);
            Assert.Equal((1L, 2L), jobs.Requests[^1]);
            Assert.Same(watch, Assert.Single(watcher.Armed));
            Assert.False(watch.Disposed);
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task PolicyChangeAfterQueuedLossSchedulesAgainWithoutRearming()
    {
        TestRoots roots = new(Root(1));
        TestWatcher watcher = new();
        Scheduler jobs = new();
        TestClock clock = new(Start);
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            FakeWatch watch = Assert.Single(watcher.Armed);
            watch.Emit(RootWatchNotification.Loss);
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal((1L, 1L), Assert.Single(jobs.Requests));

            roots.Registered[1] = Root(1, revision: 2);
            clock.Advance(TimeSpan.FromSeconds(5));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(new[] { (1L, 1L), (1L, 2L) }, jobs.Requests);
            Assert.Same(watch, Assert.Single(watcher.Armed));
            Assert.False(watch.Disposed);
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconcileRejectionSuspendsARootRemovedOrDisabledDuringAdmission(bool removed)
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
            watch.Emit(RootWatchNotification.Loss);
            jobs.Enqueue = (id, _, _) =>
            {
                if (removed)
                {
                    roots.Registered.Remove(id);
                }
                else
                {
                    roots.Registered[id] = Root(id, revision: 2, enabled: false);
                }

                return Task.FromResult(ReconcileEnqueueOutcome.NotAdmitted);
            };
            await coordinator.RefreshAsync(CancellationToken.None);

            Assert.True(watch.Disposed);
            Assert.Contains(observer.Records, record => record.Event == RootWatchEvent.Suspended && record.RootId == 1);
            Assert.DoesNotContain(observer.Records, record => record.Event == RootWatchEvent.ScheduleFailed);
            clock.Advance(TimeSpan.FromMinutes(1));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal((1L, 1L), Assert.Single(jobs.Requests));
            Assert.Single(watcher.Armed);
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileRejectionOrOwnedStorageDeadlineBacksOffBeforeSuspension(bool deadline)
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
            if (deadline)
            {
                watch.Emit(new RootWatchRecord(RootWatchAction.Changed, "synthetic.txt"));
                clock.Advance(TimeSpan.FromMilliseconds(500));
            }
            else
            {
                watch.Emit(RootWatchNotification.Loss);
            }

            int[] retryDelays = [1, 5, 30, 60, 60];
            for (int attempt = 0; attempt < retryDelays.Length; attempt++)
            {
                TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
                jobs.Enqueue = async (_, _, token) =>
                {
                    if (deadline)
                    {
                        entered.SetResult();
                        await Task.Delay(Wait, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        return await CancelledSqliteCommandAsync<ReconcileEnqueueOutcome>(token);
                    }

                    return ReconcileEnqueueOutcome.NotAdmitted;
                };
                Task refresh = coordinator.RefreshAsync(CancellationToken.None);
                if (deadline)
                {
                    await entered.Task.WaitAsync(Wait);
                    clock.Advance(TimeSpan.FromSeconds(5));
                }

                await refresh.WaitAsync(Wait);
                Assert.Equal(attempt + 1, jobs.Requests.Count);
                Assert.Equal(attempt >= 3, watch.Disposed);
                if (attempt < 3)
                {
                    Assert.DoesNotContain(observer.Records, record => record.Event == RootWatchEvent.Suspended);
                }

                clock.Advance(TimeSpan.FromSeconds(retryDelays[attempt]) - TimeSpan.FromMilliseconds(1));
                await coordinator.RefreshAsync(CancellationToken.None);
                Assert.Equal(attempt + 1, jobs.Requests.Count);
                clock.Advance(TimeSpan.FromMilliseconds(1));
            }

            RootWatchObservation failure = Assert.Single(observer.Records, record => record.Event == RootWatchEvent.ScheduleFailed);
            Assert.Equal(WatchStorageFailureReason.Contention, failure.StorageFailure?.Reason);
            Assert.True(watcher.Armed[1].Disposed);
            jobs.Enqueue = null;
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(6, jobs.Requests.Count);
            Assert.False(watcher.Armed[^1].Disposed);
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task ReconcileRechecksSharingThenDisconnectSuspendsAndIgnoresOldGenerations()
    {
        TestRoots roots = new(Root(1), Root(2));
        TestWatcher watcher = new();
        Scheduler jobs = new();
        TestClock clock = new(Start);
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            FakeWatch old = watcher.Armed[0], healthy = watcher.Armed[1];
            watcher.ProbeFailure = new(RootWatchFailureReason.SharingViolation, 32);
            old.Emit(RootWatchNotification.Loss);
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.False(old.Disposed);
            Assert.Empty(jobs.Requests);

            old.Emit(RootWatchNotification.Failed(new(RootWatchFailureReason.Unavailable)));
            watcher.ArmFailure = new(RootWatchFailureReason.Replaced);
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.True(old.Disposed);
            Assert.False(healthy.Disposed);
            old.Emit(RootWatchNotification.Loss);
            clock.Advance(TimeSpan.FromSeconds(5));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(2, watcher.Armed.Count);
            Assert.Empty(jobs.Requests);
            watcher.ArmFailure = watcher.ProbeFailure = null;
            clock.Advance(TimeSpan.FromSeconds(30));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(new long[] { 1, 2, 1 }, watcher.Armed.Select(static watch => watch.RootId));
            Assert.False(healthy.Disposed);
            Assert.Equal((1L, 1L), Assert.Single(jobs.Requests));

            old.Emit(RootWatchNotification.Loss);
            clock.Advance(TimeSpan.FromSeconds(5));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Single(jobs.Requests);
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task ProbeDeadlineSuspendsOnlyThatRootAndShutdownDisposalIsCooperative()
    {
        TestRoots roots = new(Root(1), Root(2));
        TestWatcher watcher = new();
        Scheduler jobs = new();
        TestClock clock = new(Start);
        Observer observer = new();
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock, observer);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.Probing = (root, token) =>
            {
                if (root.Id == 1)
                {
                    entered.TrySetResult();
                    token.WaitHandle.WaitOne(Wait);
                    token.ThrowIfCancellationRequested();
                }

                return null;
            };
            watcher.Armed[0].Emit(RootWatchNotification.Loss);
            Task refresh = coordinator.RefreshAsync(CancellationToken.None);
            await entered.Task.WaitAsync(Wait);
            clock.Advance(TimeSpan.FromSeconds(5));
            await refresh.WaitAsync(Wait);

            Assert.True(watcher.Armed[0].Disposed);
            Assert.False(watcher.Armed[1].Disposed);
            Assert.Empty(jobs.Requests);
            Assert.Equal(RootWatchFailureReason.Deadline, Assert.Single(observer.Records,
                static record => record.Event == RootWatchEvent.Suspended).Failure?.Reason);
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task SweepDeadlineDrainsALateArmAndResumesWithTheDeferredRoot()
    {
        TestRoots roots = new(Root(1), Root(2));
        Scheduler jobs = new();
        TestClock clock = new(Start);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim release = new();
        TestWatcher watcher = new()
        {
            BeforeArm = root =>
            {
                if (root.Id == 1)
                {
                    entered.TrySetResult();
                    release.Wait(Wait);
                }
            },
        };
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock);
        try
        {
            Task refresh = coordinator.RefreshAsync(CancellationToken.None);
            try
            {
                await entered.Task.WaitAsync(Wait);
                clock.Advance(TimeSpan.FromSeconds(30));
                Assert.False(refresh.IsCompleted);
            }
            finally
            {
                release.Set();
                await refresh.WaitAsync(Wait);
            }

            Assert.True(Assert.Single(watcher.Armed).Disposed);
            Assert.Empty(jobs.Requests);
            clock.Advance(TimeSpan.FromSeconds(5));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(new long[] { 1, 2, 1 }, watcher.Armed.Select(static watch => watch.RootId));
            Assert.Equal((1L, 1L), Assert.Single(jobs.Requests));
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task SweepDeadlineRetainsPreviouslyVerifiedWatchesAndDefersRemainingChecks()
    {
        TestRoots roots = new(Enumerable.Range(1, 9).Select(id => Root(id)).ToArray());
        TestWatcher watcher = new();
        Scheduler jobs = new();
        TestClock clock = new(Start);
        Observer observer = new();
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, clock, observer);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            List<long> checkedRoots = [];
            foreach (FakeWatch watch in watcher.Armed)
            {
                watch.Check = token =>
                {
                    checkedRoots.Add(watch.RootId);
                    clock.Advance(TimeSpan.FromSeconds(4));
                    token.ThrowIfCancellationRequested();
                };
            }

            coordinator.RequestRefresh();
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(Enumerable.Range(1, 8).Select(id => (long)id), checkedRoots);
            Assert.All(watcher.Armed, watch => Assert.False(watch.Disposed));
            Assert.Empty(observer.Records);
            Assert.Empty(jobs.Requests);

            checkedRoots.Clear();
            coordinator.RequestRefresh();
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(9L, checkedRoots[0]);
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotFailureDiagnosticsCarryRedactedStorageReasonWithWorkerCorrelation(bool contention)
    {
        const string privateText = @"C:\fixture\private.txt";
        const int extendedBusy = 261;
        TestRoots roots = new()
        {
            ListFailure = contention ? new SqliteException(privateText, 5, extendedBusy) : new InvalidDataException(privateText),
        };
        TestClock clock = new(Start);
        Observer observer = new();
        RootWatchCoordinator coordinator = Create(roots, new(), new(), clock, observer);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            foreach (int seconds in new[] { 1, 5, 30 })
            {
                clock.Advance(TimeSpan.FromSeconds(seconds));
                await coordinator.RefreshAsync(CancellationToken.None);
            }

            Assert.Single(observer.Records);
            clock.Advance(TimeSpan.FromMinutes(5));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(2, observer.Records.Count);

            Guid workerId = Guid.NewGuid();
            using JsonDocument document = JsonDocument.Parse(
                WorkerDiagnosticEvent.FromWatch(observer.Records[1]).Encode(workerId, clock.GetUtcNow()));
            JsonElement record = document.RootElement;
            Assert.Equal("WATCH_ROOT_SNAPSHOT_FAILED", record.GetProperty("code").GetString());
            Assert.Equal("warning", record.GetProperty("level").GetString());
            Assert.Equal(workerId, record.GetProperty("correlation_id").GetGuid());
            Assert.Equal(3, record.GetProperty("suppressed_count").GetInt32());
            Assert.Equal(contention ? "contention" : "unavailable", record.GetProperty("storage_reason").GetString());
            Assert.Equal(contention, record.TryGetProperty("sqlite_extended_error", out JsonElement sqliteError));
            if (contention)
            {
                Assert.Equal(extendedBusy, sqliteError.GetInt32());
            }

            Assert.False(record.TryGetProperty("root_id", out _));
            Assert.False(record.TryGetProperty("lost_records", out _));
            Assert.DoesNotContain("private.txt", record.GetRawText(), StringComparison.Ordinal);
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task ChangedWatchTransitionsAreReportedWithinTheRepeatSuppressionWindow()
    {
        TestRoots roots = new(Root(1));
        TestWatcher watcher = new();
        TestClock clock = new(Start);
        Observer observer = new();
        RootWatchCoordinator coordinator = Create(roots, new(), watcher, clock, observer);
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            RootWatchFailure failure = new(RootWatchFailureReason.Unavailable);
            watcher.Armed[0].Emit(RootWatchNotification.Failed(failure));
            watcher.ArmFailure = failure;
            await coordinator.RefreshAsync(CancellationToken.None);
            clock.Advance(TimeSpan.FromSeconds(1));
            await coordinator.RefreshAsync(CancellationToken.None);
            Assert.Equal(RootWatchEvent.Suspended, Assert.Single(observer.Records).Event);

            watcher.ArmFailure = null;
            clock.Advance(TimeSpan.FromSeconds(5));
            await coordinator.RefreshAsync(CancellationToken.None);
            roots.Registered[1] = Root(1, revision: 2, enabled: false);
            coordinator.RequestRefresh();
            await coordinator.RefreshAsync(CancellationToken.None);

            Assert.Equal(new[] { RootWatchEvent.Suspended, RootWatchEvent.Resumed, RootWatchEvent.Suspended },
                observer.Records.Select(record => record.Event));
            Assert.Equal(1, observer.Records[^1].SuppressedCount);
            Assert.True(watcher.Armed[^1].Disposed);
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    [Fact]
    public async Task NativeCancellationFailureIsReportedBeforeBlockedDrainCompletes()
    {
        TestRoots roots = new(Root(1));
        TestWatcher watcher = new();
        Observer observer = new();
        RootWatchCoordinator coordinator = Create(roots, new(), watcher, new(Start), observer);
        TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? stopping = null;
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            FakeWatch watch = Assert.Single(watcher.Armed);
            watch.DrainCompletion = drained.Task;
            RootWatchFailure failure = new(RootWatchFailureReason.CancellationFailed, 5);
            watch.DisposeFailure = failure;

            stopping = coordinator.StopAsync();
            Assert.False(stopping.IsCompleted);
            RootWatchObservation observation = Assert.Single(observer.Records);
            Assert.Equal(RootWatchEvent.Suspended, observation.Event);
            Assert.Equal(watch.RootId, observation.RootId);
            Assert.Equal(failure, observation.Failure);
        }
        finally
        {
            drained.TrySetResult();
            await (stopping ?? coordinator.StopAsync()).WaitAsync(Wait);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WatchSnapshotCancellationUsesTheWorkerTokenOnlyWhenRequested(bool requestStop)
    {
        using CancellationTokenSource stop = new();
        CancellationToken genericCancellation = new(canceled: true);
        TestRoots roots = new()
        {
            Listing = token =>
            {
                if (requestStop)
                {
                    stop.Cancel();
                }

                return CancelledSqliteCommandAsync<IReadOnlyList<IndexRoot>>(requestStop ? token : genericCancellation);
            },
        };
        Observer observer = new();
        RootWatchCoordinator coordinator = Create(roots, new(), new(), new(Start), observer);

        OperationCanceledException cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.RunAsync(stop.Token).WaitAsync(Wait));

        Assert.Equal(requestStop ? stop.Token : genericCancellation, cancelled.CancellationToken);
        Assert.Empty(observer.Records);
    }

    [Fact]
    public async Task DisposedRepositoryIsNotTreatedAsALossOrAdmissionRace()
    {
        TestRoots roots = new(Root(1));
        TestWatcher watcher = new();
        Scheduler jobs = new();
        RootWatchCoordinator coordinator = Create(roots, jobs, watcher, new(Start));
        try
        {
            await coordinator.RefreshAsync(CancellationToken.None);
            watcher.Armed[0].Emit(RootWatchNotification.Loss);
            jobs.Enqueue = (_, _, _) => throw new ObjectDisposedException("fixture");
            await Assert.ThrowsAsync<ObjectDisposedException>(() => coordinator.RefreshAsync(CancellationToken.None));
        }
        finally
        {
            await coordinator.StopAsync();
        }
    }

    private static async Task<T> CancelledSqliteCommandAsync<T>(CancellationToken token)
    {
        using SqliteCommand command = new();
        await command.ExecuteScalarAsync(token);
        throw new InvalidOperationException("The SQLite command should have been cancelled.");
    }

    private static IndexRoot Root(long id, long revision = 1, IndexRootStatus status = IndexRootStatus.Ready, bool enabled = true)
    {
        string path = $@"C:\fixture\root-{id}";
        return new(id, path, path.ToUpperInvariant(), "fixture", enabled, status, "volume", $"directory-{id}",
            revision, 1, Start, Start, Start, null);
    }

    private static RootWatchCoordinator Create(TestRoots roots, Scheduler jobs, TestWatcher watcher, TestClock clock,
        Observer? observer = null)
    {
        HashSet<long> initialIds = roots.Registered.Keys.ToHashSet();
        return new(roots, jobs, watcher, _ => false, error => WorkerCommand.ClassifyWatchStorageFailure(error, true),
            observer ?? new(), clock)
        { SkipInitialCatchUp = root => initialIds.Contains(root.Id) && root.PolicyRevision == 1 };
    }

    private sealed class TestRoots(params IndexRoot[] root) : IIndexRootRepository
    {
        internal Dictionary<long, IndexRoot> Registered { get; } = root.ToDictionary(static root => root.Id);
        internal Exception? ListFailure { get; set; }
        internal Func<CancellationToken, Task<IReadOnlyList<IndexRoot>>>? Listing { get; init; }
        internal Func<long, Exception?>? ReadFailure { get; set; }
        internal Func<long, CancellationToken, Task<IndexRoot?>>? Reading { get; set; }
        internal Func<long, long, CancellationToken, Task<RootExclusionSnapshot?>>? ReadingPolicy { get; set; }

        public Task<IReadOnlyList<IndexRoot>> ListAsync(CancellationToken cancellationToken) =>
            Listing is { } list ? list(cancellationToken)
                : ListFailure is { } failure ? Task.FromException<IReadOnlyList<IndexRoot>>(failure)
                : Task.FromResult<IReadOnlyList<IndexRoot>>(Registered.Values.ToArray());

        public Task<IndexRoot?> GetByIdAsync(long id, CancellationToken cancellationToken) =>
            Reading is { } read ? read(id, cancellationToken)
                : ReadFailure?.Invoke(id) is { } failure ? Task.FromException<IndexRoot?>(failure)
                : Task.FromResult(Registered.GetValueOrDefault(id));

        public Task<IndexRoot> AddAsync(IndexRootRegistration registration, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RootExclusionSnapshot?> GetExclusionsAsync(long id, long expectedPolicyRevision, CancellationToken cancellationToken) =>
            ReadingPolicy is { } read ? read(id, expectedPolicyRevision, cancellationToken)
                : Task.FromResult(Registered.GetValueOrDefault(id)?.PolicyRevision == expectedPolicyRevision
                    ? new RootExclusionSnapshot(id, expectedPolicyRevision, new([])) : null);
        public Task<IndexRoot> ReplaceExclusionsAsync(long id, long expectedPolicyRevision, IReadOnlyList<IndexPathExclusion> exclusions,
            DateTimeOffset updatedAt, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IndexRoot?> UpdateDetailsAsync(long id, string displayName, DateTimeOffset updatedAt, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IndexRoot?> UpdateStateAsync(long id, bool enabled, IndexRootStatus status, DateTimeOffset updatedAt,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> RemoveAsync(long id, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Scheduler : IRootReconciliationScheduler
    {
        internal List<(long Root, long Policy)> Requests { get; } = [];
        internal Func<long, long, CancellationToken, Task<ReconcileEnqueueOutcome>>? Enqueue { get; set; }

        public Task<ReconcileEnqueueOutcome> TryEnqueueAsync(long rootId, long expectedPolicyRevision, DateTimeOffset requestedAt,
            CancellationToken cancellationToken)
        {
            Requests.Add((rootId, expectedPolicyRevision));
            return Enqueue?.Invoke(rootId, expectedPolicyRevision, cancellationToken) ?? Task.FromResult(ReconcileEnqueueOutcome.Queued);
        }
    }

    private sealed class TestWatcher : IRootWatcherFactory
    {
        internal List<FakeWatch> Armed { get; } = [];
        internal RootWatchFailure? ProbeFailure { get; set; }
        internal RootWatchFailure? ArmFailure { get; set; }
        internal Func<IndexRoot, CancellationToken, RootWatchFailure?>? Probing { get; set; }
        internal Action<IndexRoot>? BeforeArm { get; init; }
        internal Action<FakeWatch>? AfterArm { get; init; }

        public RootWatchFailure? Probe(IndexRoot root, CancellationToken cancellationToken) =>
            Probing is { } probe ? probe(root, cancellationToken) : ProbeFailure;

        public RootWatchArmResult Arm(IndexRoot root, Action<RootWatchNotification> report,
            CancellationToken cancellationToken)
        {
            BeforeArm?.Invoke(root);
            if (ArmFailure is { } failure)
            {
                return new RootWatchArmResult.Rejected(failure);
            }

            FakeWatch watch = new(root.Id, report);
            Armed.Add(watch);
            AfterArm?.Invoke(watch);
            return new RootWatchArmResult.Armed(watch);
        }
    }

    private sealed class FakeWatch(long rootId, Action<RootWatchNotification> report) : IRootWatchSubscription
    {
        internal long RootId { get; } = rootId;
        internal bool Disposed { get; private set; }
        internal Action<CancellationToken>? Check { get; set; }
        internal RootWatchFailure? RecheckFailure { get; set; }
        internal Task? DrainCompletion { get; set; }
        internal RootWatchFailure? DisposeFailure { get; set; }
        public RootWatchFailure? CancellationFailure => Disposed ? DisposeFailure : null;
        public RootWatchFailure? Recheck(IndexRoot root, CancellationToken cancellationToken)
        {
            Check?.Invoke(cancellationToken);
            return RecheckFailure;
        }

        internal void Emit(RootWatchNotification notification) => report(notification);
        internal void Emit(params RootWatchRecord[] records) => Emit(RootWatchNotification.ForRecords(records));
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return DrainCompletion is { } task ? new(task) : ValueTask.CompletedTask;
        }
    }

    private sealed class Observer : IRootWatchObserver
    {
        internal List<RootWatchObservation> Records { get; } = [];
        public void Observe(RootWatchObservation observation) => Records.Add(observation);
    }
}
