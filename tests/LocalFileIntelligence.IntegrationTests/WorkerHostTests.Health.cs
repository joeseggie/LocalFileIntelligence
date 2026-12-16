using System.Globalization;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsFact]
    public async Task RuntimeFinishWriteFailureStaysStrandedUntilRecovered()
    {
        IndexRoot root = await EnrollEmptyRuntimeRootAsync();
        TaskCompletionSource waitingToRecover = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool uncommitted = false;
        TestClock clock = new(DateTimeOffset.UtcNow)
        {
            TimerCreated = delay =>
            {
                if (delay == TimeSpan.FromSeconds(5) && Volatile.Read(ref uncommitted))
                {
                    waitingToRecover.TrySetResult();
                }
            },
        };
        WatchingProbe watch = new() { RejectArm = true };
        await using RuntimeHost host = new(Data, clock, new(DecorateFactory: watch.Decorate), observe: observation =>
        {
            if (observation.Event == RootReconciliationEvent.Uncommitted)
            {
                Volatile.Write(ref uncommitted, true);
            }
        });
        await host.Started.WaitAsync(TestTimeout);
        IServiceHealthQueries health = await host.Health;
        RootIndexHealth ready = Assert.Single((await ReadHealthAsync(health)).Roots);
        Assert.Equal(ScanCoverage.Verified, ready.MetadataCoverage);
        Assert.Null(ready.RunningScan);
        SqliteConnectionFactory factory = await host.Storage;
        await ExecuteAsync(factory,
            """
            CREATE TRIGGER block_synthetic_finish BEFORE UPDATE OF status ON scan_runs
            WHEN OLD.scan_type = 'reconciliation' AND OLD.status = 'running' AND NEW.status <> 'running'
            BEGIN
                SELECT RAISE(ABORT, 'synthetic-finish-constraint');
            END;
            """);

        RootReconciliationObservation failure = await host.AdvanceAndReadAsync(TimeSpan.FromMinutes(30), RootReconciliationEvent.Uncommitted);
        await waitingToRecover.Task.WaitAsync(TestTimeout);
        Assert.Equal(RootReconciliationIssue.WriteFailed, failure.Issue);
        RootIndexHealth stranded = Assert.Single((await ReadHealthAsync(health)).Roots);
        Assert.Equal(RunningScanState.Stranded, stranded.RunningScan);
        Assert.Equal(RootReconciliationIssue.WriteFailed, stranded.UncommittedIssue);
        Assert.Equal(IndexHealth.Degraded, stranded.Health);
        Assert.Equal(ScanCoverage.Incomplete, stranded.MetadataCoverage);
        Assert.Equal(failure.CorrelationId, stranded.Index.LatestScan?.CorrelationId);

        await ExecuteAsync(factory, "DROP TRIGGER block_synthetic_finish;");
        RootReconciliationObservation recovered = await host.AdvanceAndReadAsync(TimeSpan.FromSeconds(30), RootReconciliationEvent.Recovered);
        Assert.Equal(failure.CorrelationId, recovered.CorrelationId);
        RootIndexHealth settled = Assert.Single((await ReadHealthAsync(health)).Roots);
        Assert.Null(settled.RunningScan);
        Assert.Null(settled.UncommittedIssue);
        Assert.Equal(ScanTerminalReason.Interrupted, settled.Index.LatestScan?.Reason);
        await host.StopAsync();

        AssertUncommittedDiagnostic(failure, "scan_finish", "write_failed", "warning", "synthetic-finish-constraint");
    }

    [WindowsFact]
    public async Task HealthDistinguishesReadinessAndDegradedIdleWithoutChangingExit()
    {
        string replacedDirectory = CreateDirectory("sentinel-replaced");
        IndexRoot good;
        IndexRoot replaced;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            SqliteIndexRootRepository roots = new(seed);
            good = await EnrollAsync(roots, CreateDirectory("sentinel-good"));
            replaced = await EnrollAsync(roots, replacedDirectory);
        }

        Directory.Move(replacedDirectory, replacedDirectory + "-old");
        Directory.CreateDirectory(replacedDirectory);
        TaskCompletionSource opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource migrating = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource recovering = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource running = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource allowOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource allowMigration = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim allowRecovery = new();
        using ManualResetEventSlim allowScan = new();
        IServiceHealthQueries? query = null;
        WorkerRunHooks hooks = new(
            OpenStorage: async (directory, token) =>
            {
                opening.SetResult();
                await allowOpen.Task.WaitAsync(token);
                return await SqliteConnectionFactory.CreateForWorkerAsync(directory, token);
            },
            BeforeMigration: (_, token) =>
            {
                migrating.SetResult();
                return allowMigration.Task.WaitAsync(token);
            },
            DecorateReader: inner =>
            {
                recovering.SetResult();
                Assert.True(allowRecovery.Wait(TestTimeout));
                return new ObservedReader(inner, (id, token) =>
                {
                    if (id == good.Id)
                    {
                        running.TrySetResult();
                        Assert.True(allowScan.Wait(TestTimeout, token));
                    }
                });
            },
            CaptureHealthQueries: value => query = value);
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(() => idle.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, hooks);
        IServiceHealthQueries health = Assert.IsAssignableFrom<IServiceHealthQueries>(query);
        try
        {
            await opening.Task.WaitAsync(TestTimeout);
            await AssertUnavailableAsync(health, ServicePhase.Starting);
            allowOpen.SetResult();
            await migrating.Task.WaitAsync(TestTimeout);
            await AssertUnavailableAsync(health, ServicePhase.Migrating);
            allowMigration.SetResult();
            await recovering.Task.WaitAsync(TestTimeout);
            await AssertUnavailableAsync(health, ServicePhase.Recovering);
            allowRecovery.Set();
            await running.Task.WaitAsync(TestTimeout);

            IndexStatusResult.Success live = await ReadHealthAsync(health);
            Assert.Equal(new ServiceLifecycle(ServicePhase.Indexing), live.Lifecycle);
            Assert.True(live.Lifecycle.IsReady);
            Assert.Equal(IndexHealth.Unknown, live.Health);
            RootIndexHealth active = Assert.Single(live.Roots, row => row.Index.RootId == good.Id);
            Assert.Equal(ScanCoverage.InProgress, active.MetadataCoverage);
            Assert.Equal(RunningScanState.Active, active.RunningScan);
            Assert.NotNull(active.Index.LatestScan?.CorrelationId);
            RootIndexHealth notReached = Assert.Single(live.Roots, row => row.Index.RootId == replaced.Id);
            Assert.Equal(RootStartupState.NotObserved, notReached.StartupState);
            Assert.Equal(IndexHealth.Unknown, notReached.Health);

            allowScan.Set();
            await idle.Task.WaitAsync(TestTimeout);
            IndexStatusResult.Success complete = await ReadHealthAsync(health);
            Assert.Equal(new ServiceLifecycle(ServicePhase.Idle), complete.Lifecycle);
            Assert.True(complete.Lifecycle.IsReady);
            Assert.Equal(IndexHealth.Degraded, complete.Health);
            Assert.Equal(ScanCoverage.Verified, complete.Roots[0].MetadataCoverage);
            Assert.True(complete.Roots[0].HashCoverageComplete);
            Assert.Equal("root_replaced", complete.Roots[1].Index.LatestScan?.ReasonCode);
            Assert.Equal(new RootInventory.NotCounted(InventoryOmission.CacheFenced), complete.Roots[1].Index.Inventory);
            Assert.DoesNotContain("sentinel", complete.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            allowRecovery.Set();
            allowScan.Set();
            stop.Cancel();
            await host.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await host);
        Assert.Empty(error.ToString());
        AssertRedacted(output.ToString(), "sentinel");
        await AssertUnavailableAsync(health, ServicePhase.Stopped);
        Assert.Null(health.GetLifecycle().FatalCode);
    }

    [WindowsTheory]
    [InlineData(RootEnumerationGap.PlaceholderSkipped, IndexHealth.Healthy)]
    [InlineData(RootEnumerationGap.ChildDenied, IndexHealth.Degraded)]
    public async Task GapReasonSeparatesIncompleteCoverageFromDegradation(RootEnumerationGap gap, IndexHealth expected)
    {
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            await EnrollAsync(new(seed), CreateDirectory("selected"));
        }

        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IServiceHealthQueries? query = null;
        WorkerRunHooks hooks = new(
            DecorateReader: _ => new TestReader(i => i == 0 ? new RootEnumerationRecord.Gap(gap) : null),
            CaptureHealthQueries: value => query = value);
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(() => idle.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, hooks);
        try
        {
            await idle.Task.WaitAsync(TestTimeout);
            IndexStatusResult.Success status = await ReadHealthAsync(Assert.IsAssignableFrom<IServiceHealthQueries>(query));
            Assert.Equal(expected, status.Health);
            RootIndexHealth root = Assert.Single(status.Roots);
            Assert.Equal(ScanCoverage.Incomplete, root.MetadataCoverage);
            Assert.False(root.HashCoverageComplete);
            Assert.Equal("coverage_gaps", root.Index.LatestScan?.ReasonCode);
            Assert.Equal(1, root.Index.LatestScan?.GapCounts?[gap]);
        }
        finally
        {
            stop.Cancel();
            await host.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await host);
        Assert.Empty(error.ToString());
    }

    [WindowsFact]
    public async Task DashboardCoalescesAndBothHealthReadsDrainBeforeStorageRelease()
    {
        using ManualResetEventSlim releaseDashboard = new();
        using ManualResetEventSlim releaseFull = new();
        TaskCompletionSource enteredDashboard = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource enteredFull = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        IServiceHealthQueries? query = null;
        WorkerRunHooks hooks = new(CaptureHealthQueries: value => query = value,
            HealthClock: new TestClock(DateTimeOffset.UtcNow), HealthReadCheckpoint: _ =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    enteredDashboard.TrySetResult();
                    Assert.True(releaseDashboard.Wait(TestTimeout));
                }
                else
                {
                    enteredFull.TrySetResult();
                    Assert.True(releaseFull.Wait(TestTimeout));
                }

                return ValueTask.CompletedTask;
            });
        using CancellationTokenSource stop = new(TestTimeout);
        using CancellationTokenSource caller = new();
        using StartupOutput output = new(() => idle.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, hooks);
        try
        {
            await idle.Task.WaitAsync(TestTimeout);
            IServiceHealthQueries health = Assert.IsAssignableFrom<IServiceHealthQueries>(query);
            TaskCompletionSource returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<DashboardStatusResult> first = Task.Run(() =>
            {
                Task<DashboardStatusResult> awaiting = health.GetDashboardStatusAsync(caller.Token);
                returned.SetResult();
                return awaiting;
            });
            await enteredDashboard.Task.WaitAsync(TestTimeout);
            await returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ServicePhase.Idle, health.GetLifecycle().Phase);
            Task<DashboardStatusResult> second = health.GetDashboardStatusAsync();
            caller.Cancel();
            OperationCanceledException cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => first.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(caller.Token, cancelled.CancellationToken);
            Assert.False(second.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref reads));

            Task<IndexStatusResult> full = health.GetIndexStatusAsync();
            await enteredFull.Task.WaitAsync(TestTimeout);
            stop.Cancel();
            await AssertUnavailableAsync(health, ServicePhase.Stopping);
            Assert.False(host.IsCompleted);
            string ownershipFile = Path.Combine(Data, "index.db.worker.lock");
            Assert.Throws<IOException>(() =>
            {
                using FileStream exclusive = new(ownershipFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });
            releaseDashboard.Set();
            var stopping = Assert.IsType<DashboardStatusResult.Unavailable>(await second.WaitAsync(TestTimeout));
            Assert.Equal(DashboardStatusIssue.Stopping, stopping.Issue);
            Assert.Equal(ServicePhase.Stopping, stopping.Lifecycle.Phase);
            Assert.False(host.IsCompleted);
            releaseFull.Set();
            IndexStatusResult.Failure stopped = Assert.IsType<IndexStatusResult.Failure>(await full.WaitAsync(TestTimeout));
            Assert.Equal(IndexStatusErrors.Unavailable, stopped.Code);
            Assert.False(stopped.Lifecycle.IsReady);
            Assert.Equal(2, Volatile.Read(ref reads));
        }
        finally
        {
            releaseDashboard.Set();
            releaseFull.Set();
            stop.Cancel();
            await host.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await host);
        Assert.Empty(error.ToString());
        await AssertUnavailableAsync(Assert.IsAssignableFrom<IServiceHealthQueries>(query), ServicePhase.Stopped);
        using WorkerStorageOwner next = await SqliteConnectionFactory.CreateForWorkerAsync(Data);
    }

    private static async Task AssertHostFailureAsync(IServiceHealthQueries? query, ServicePhase failurePhase, string code)
    {
        IServiceHealthQueries health = Assert.IsAssignableFrom<IServiceHealthQueries>(query);
        await AssertUnavailableAsync(health, ServicePhase.Stopped);
        Assert.Equal(new ServiceLifecycle(ServicePhase.Stopped, code, failurePhase), health.GetLifecycle());
    }

    private static async Task AssertUnavailableAsync(IServiceHealthQueries health, ServicePhase phase)
    {
        IndexStatusResult.Failure failure = Assert.IsType<IndexStatusResult.Failure>(
            await health.GetIndexStatusAsync().WaitAsync(TestTimeout));
        Assert.Equal(phase, failure.Lifecycle.Phase);
        Assert.False(failure.Lifecycle.IsReady);
        Assert.Equal(IndexStatusErrors.Unavailable, failure.Code);
        Assert.NotEqual(Guid.Empty, failure.CorrelationId);

        var dashboard = Assert.IsType<DashboardStatusResult.Unavailable>(
            await health.GetDashboardStatusAsync().WaitAsync(TestTimeout));
        Assert.Equal(phase, dashboard.Lifecycle.Phase);
        Assert.Equal(phase switch
        {
            ServicePhase.Starting or ServicePhase.Migrating or ServicePhase.Recovering => DashboardStatusIssue.NotReady,
            ServicePhase.Stopping when dashboard.Lifecycle.FatalCode is null => DashboardStatusIssue.Stopping,
            _ => DashboardStatusIssue.ServiceUnavailable,
        }, dashboard.Issue);
    }

    private static async Task<IndexStatusResult.Success> ReadHealthAsync(IServiceHealthQueries health) =>
        Assert.IsType<IndexStatusResult.Success>(await health.GetIndexStatusAsync().WaitAsync(TestTimeout));
}
