using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Infrastructure.Watching;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using static LocalFileIntelligence.IntegrationTests.WorkerDiagnosticsTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsFact]
    public async Task NativeWatchReceivesOnlySelectedTreeHintsAndDetachesOnDisableAndRemove()
    {
        string selected = CreateDirectory("selected");
        string nested = Directory.CreateDirectory(Path.Combine(selected, "nested")).FullName;
        string sentinel = Path.Combine(nested, "sentinel.txt");
        await File.WriteAllTextAsync(sentinel, "synthetic");
        string outside = CreateDirectory("outside");
        string removableFolder = CreateDirectory("removable");
        const string retained = "synthetic-retained.txt";
        string retainedPath = Path.Combine(removableFolder, retained);
        await File.WriteAllTextAsync(retainedPath, "synthetic to keep");
        WindowsEnrolledTreeReaderTests.PrimeHashFixture(retainedPath);
        WindowsEnrolledTreeReaderTests.StableFileChangeTimes snapshots = new(retainedPath);
        IndexRoot root, removable;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            SqliteIndexRootRepository roots = new(seed);
            await EnrollAsync(roots, CreateDirectory("disabled"), enabled: false);
            await EnrollAsync(roots, Data);
            root = await EnrollAsync(roots, selected);
            root = await roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, [new("junction", true)], DateTimeOffset.UtcNow);
            removable = await EnrollAsync(roots, removableFolder);
            await PipeAuthorizationFixture.SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        TaskCompletionSource<SqliteConnectionFactory> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<ReconcileEnqueueOutcome> admissions = Channel.CreateUnbounded<ReconcileEnqueueOutcome>();
        TaskCompletionSource rejected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WatchingProbe probe = new();
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        const string relativeJunction = @"selected\junction";
        const string sentinelKey = @"nested\sentinel.txt";
        const string rejectedName = @"..\synthetic-rejected-marker.txt";
        WindowsEnrolledTreeReaderTests.CreateFixtureJunction(Fixture, relativeJunction, "outside");
        Guid instance = Guid.NewGuid();
        using Process self = Process.GetCurrentProcess();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        RootManagementClient client = new(() => new(owner, IpcEndpoint.Control, instance, self.SafeHandle, ReadFixtureCapability));
        Task<int> run = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { opened.SetResult(factory); return Task.CompletedTask; },
            DecorateReader: _ => new WindowsEnrolledTreeReader(WindowsDirectoryCursor.QueryPage, readBasicInfo: snapshots.Read),
            Reconciliation: new(Disabled: true),
            Ipc: new(NameSuffix: instance),
            Watching: new(DecorateFactory: probe.Decorate, RootMarkersOnly: true,
                DecorateScheduler: inner => new WatchScheduler(async (id, policy, utc, token) =>
                {
                    ReconcileEnqueueOutcome outcome = await inner.TryEnqueueAsync(id, policy, utc, token);
                    if (id == root.Id)
                    {
                        admissions.Writer.TryWrite(outcome);
                    }

                    return outcome;
                }),
                Observe: observation =>
                {
                    if (observation.Event == RootWatchEvent.HintRejected)
                    {
                        rejected.TrySetResult();
                    }
                })));
        try
        {
            ObservedWatch watch = await probe.GetWatchAsync(root.Id);
            ObservedWatch second = await probe.GetWatchAsync(removable.Id);
            Assert.Equal(new[] { root.Id, removable.Id }, probe.Attempts.ToArray());
            SqliteConnectionFactory factory = await opened.Task.WaitAsync(TestTimeout);
            SqliteIndexRootRepository current = new(factory);
            SqliteScanRunRepository scans = new(factory);
            SqliteFileEntryRepository entries = new(factory);
            ScanRunSnapshot startup = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
            Assert.Equal(ScanStatus.Completed, startup.Status);
            Assert.Equal(root.PolicyRevision, startup.ExpectedPolicyRevision);
            FileEntry before = Assert.IsType<FileEntry>(await entries.GetByPathAsync(root.Id, sentinelKey));
            long scanCount = await ScalarAsync<long>(factory, "SELECT COUNT(*) FROM scan_runs;");
            long fileCount = await ScalarAsync<long>(factory, "SELECT COUNT(*) FROM file_entries;");
            IndexRoot beforeChange = Assert.IsType<IndexRoot>(await current.GetByIdAsync(root.Id));
            Assert.Equal(ReconcileEnqueueOutcome.Queued, await admissions.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout));

            watch.Inject(RootWatchNotification.ForRecords(new RootWatchRecord[] { new(RootWatchAction.Created, rejectedName) }));
            await rejected.Task.WaitAsync(TestTimeout);
            Assert.False(admissions.Reader.TryRead(out _));

            await File.WriteAllTextAsync(Path.Combine(outside, "unobserved.txt"), "not selected");
            await File.AppendAllTextAsync(sentinel, " changed");
            await watch.WaitForRecordAsync(RootWatchAction.Changed, sentinelKey);

            string original = Path.Combine(nested, "created.txt");
            string renamed = Path.Combine(nested, "renamed.txt");
            await File.WriteAllTextAsync(original, "created");
            await watch.WaitForRecordAsync(RootWatchAction.Created, @"nested\created.txt");
            File.Move(original, renamed);
            await watch.WaitForRecordAsync(RootWatchAction.RenameOld, @"nested\created.txt");
            await watch.WaitForRecordAsync(RootWatchAction.RenameNew, @"nested\renamed.txt");
            File.Delete(renamed);
            await watch.WaitForRecordAsync(RootWatchAction.Deleted, @"nested\renamed.txt");

            Assert.Equal(ReconcileEnqueueOutcome.Queued, await admissions.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout));
            await AssertSingleQueuedReconciliationAsync(factory, root.Id, total: 2);
            Assert.Equal(scanCount, await ScalarAsync<long>(factory, "SELECT COUNT(*) FROM scan_runs;"));
            Assert.Equal(fileCount, await ScalarAsync<long>(factory, "SELECT COUNT(*) FROM file_entries;"));
            Assert.Equal(before, await entries.GetByPathAsync(root.Id, sentinelKey));
            Assert.Equal(beforeChange, await current.GetByIdAsync(root.Id));

            Assert.False(Success(await client.SetEnabledAsync(new() { RootId = root.Id, Enabled = false }, stop.Token)).Enabled);
            await SeedUnseenContentAsync(factory, removable.Id, retained, DateTimeOffset.UtcNow);
            Assert.Equal(1, await SyntheticFtsCountAsync(factory));
            Assert.Equal(removable.Id, Success(await client.RemoveAsync(new() { RootId = removable.Id }, stop.Token)).RootId);
            Assert.Equal(0, await SyntheticFtsCountAsync(factory));
            Assert.Equal("synthetic to keep", await File.ReadAllTextAsync(retainedPath));
            await Task.WhenAll(watch.Drained.Task, second.Drained.Task).WaitAsync(TestTimeout);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TestTimeout);
            Directory.Delete(Path.Combine(Fixture, relativeJunction));
        }

        Assert.Equal(0, await run);
        Assert.Empty(error.ToString());
        JsonElement[] diagnostics = ReadDiagnostics(Data).ToArray();
        JsonElement rejection = Assert.Single(diagnostics, record => Code(record) == "ROOT_WATCH_HINT_REJECTED");
        Assert.Equal("warning", rejection.GetProperty("level").GetString());
        Assert.Equal(root.Id, rejection.GetProperty("root_id").GetInt64());
        Assert.Equal(rejection.GetProperty("worker_id").GetGuid(), rejection.GetProperty("correlation_id").GetGuid());
        Assert.DoesNotContain("synthetic-rejected-marker.txt", output.ToString() + error, StringComparison.OrdinalIgnoreCase);
        Assert.All(diagnostics, record =>
            Assert.DoesNotContain("synthetic-rejected-marker.txt", record.GetRawText(), StringComparison.OrdinalIgnoreCase));
    }

    [WindowsFact]
    public async Task FirstArmAfterIncompleteStartupCoverageQueuesReconciliation()
    {
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), CreateDirectory("selected"));
        }

        TaskCompletionSource<ReconcileEnqueueOutcome> scheduled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> run = RunForegroundAsync(Data, output, error, stop.Token, new(
            DecorateReader: _ => new TestReader(i => i == 0 ? new RootEnumerationRecord.Gap(RootEnumerationGap.ChildDenied) : null),
            Watching: new(DecorateScheduler: inner => ObserveScheduling(inner, scheduled)),
            Reconciliation: new(Disabled: true)));
        try
        {
            Assert.Equal(ReconcileEnqueueOutcome.Queued, await scheduled.Task.WaitAsync(TestTimeout));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await run);
        Assert.Empty(error.ToString());
        using SqliteConnectionFactory reopened = await SqliteConnectionFactory.CreateAsync(Data);
        ScanRunSnapshot scan = Assert.IsType<ScanRunSnapshot>(await new SqliteScanRunRepository(reopened).GetLatestAsync(root.Id));
        Assert.Equal(ScanStatus.Incomplete, scan.Status);
        Assert.Equal(ScanTerminalReason.CoverageGaps, scan.Reason);
        await AssertSingleQueuedReconciliationAsync(reopened, root.Id);
    }

    [WindowsFact]
    public async Task OverflowQueuesDurableReconciliationWithoutChangingScanOrInventory()
    {
        string selected = CreateDirectory("selected");
        string file = Path.Combine(selected, "synthetic-original.txt");
        await File.WriteAllTextAsync(file, "synthetic contents");
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
        }

        WatchingProbe probe = new();
        TaskCompletionSource<ReconcileEnqueueOutcome> scheduled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        TaskCompletionSource overflowObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> run = RunForegroundAsync(Data, output, error, stop.Token, new(Watching: new(
            DecorateFactory: probe.Decorate, DecorateScheduler: inner => ObserveScheduling(inner, scheduled),
            Observe: observation =>
            {
                if (observation.Event == RootWatchEvent.Overflow)
                {
                    overflowObserved.TrySetResult();
                }
            }), Reconciliation: new(Disabled: true)));
        try
        {
            ObservedWatch watch = await probe.GetWatchAsync(root.Id);
            for (int i = 0; i < 2048; i++)
            {
                watch.Inject(RootWatchNotification.Loss);
            }

            Assert.Equal(ReconcileEnqueueOutcome.Queued, await scheduled.Task.WaitAsync(TestTimeout));
            await overflowObserved.Task.WaitAsync(TestTimeout);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await run);
        Assert.Empty(error.ToString());
        using SqliteConnectionFactory reopened = await SqliteConnectionFactory.CreateAsync(Data);
        await AssertSingleQueuedReconciliationAsync(reopened, root.Id);
        ScanRunSnapshot scan = Assert.IsType<ScanRunSnapshot>(await new SqliteScanRunRepository(reopened).GetLatestAsync(root.Id));
        Assert.Equal(ScanStatus.Completed, scan.Status);
        Assert.Equal(root.PolicyRevision, scan.ExpectedPolicyRevision);
        Assert.Equal(1L, await ScalarAsync<long>(reopened, "SELECT COUNT(*) FROM scan_runs;"));
        Assert.Equal(1L, await ScalarAsync<long>(reopened, "SELECT COUNT(*) FROM file_entries WHERE is_deleted = 0;"));
        JsonElement overflow = Assert.Single(ReadDiagnostics(Data), record => Code(record) == "ROOT_WATCH_OVERFLOW");
        Assert.Equal(root.Id, overflow.GetProperty("root_id").GetInt64());
        AssertRedacted(overflow.GetRawText(), Path.GetFileName(file), "synthetic contents");
    }

    private static WatchScheduler ObserveScheduling(
        IRootReconciliationScheduler inner, TaskCompletionSource<ReconcileEnqueueOutcome> scheduled) =>
        new(async (id, policy, now, token) =>
        {
            ReconcileEnqueueOutcome result = await inner.TryEnqueueAsync(id, policy, now, token);
            scheduled.TrySetResult(result);
            return result;
        });

    private static async Task AssertSingleQueuedReconciliationAsync(SqliteConnectionFactory reopened, long rootId, long total = 1)
    {
        Assert.Equal(1L, await ScalarAsync<long>(reopened,
            """
            SELECT COUNT(*) FROM index_jobs
            WHERE root_id = $id AND job_type = 'reconcile' AND dedupe_key = 'root-reconcile'
              AND status = 'queued' AND file_id IS NULL AND expected_file_revision IS NULL
              AND expected_policy_revision = (SELECT policy_revision FROM index_roots WHERE id = $id);
            """, rootId));
        Assert.Equal(total, await ScalarAsync<long>(reopened, "SELECT COUNT(*) FROM index_jobs;"));
    }

    [WindowsTheory]
    [InlineData("move")]
    [InlineData("delete")]
    [InlineData("parent")]
    [InlineData("acl")]
    public async Task NativeWatchSuspendsWithoutAnotherEnqueueWhenRootBindingIsLost(string change)
    {
        string parent = CreateDirectory("parent");
        string selected = Directory.CreateDirectory(Path.Combine(parent, "selected")).FullName;
        string destination = CreateDirectory("unregistered");
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
        }

        WatchingProbe probe = new();
        TaskCompletionSource<Action> refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ReconcileEnqueueOutcome> firstAdmission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int admissions = 0;
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> run = RunForegroundAsync(Data, output, error, stop.Token, new(
            Reconciliation: new(Disabled: true),
            Watching: new(DecorateFactory: probe.Decorate, CaptureRefresh: refresh.SetResult,
                DecorateScheduler: inner => new WatchScheduler(async (id, policy, utc, token) =>
                {
                    Interlocked.Increment(ref admissions);
                    ReconcileEnqueueOutcome outcome = await inner.TryEnqueueAsync(id, policy, utc, token);
                    firstAdmission.TrySetResult(outcome);
                    return outcome;
                }))));
        bool parentBlocked = false;
        Action? restoreAccess = null;
        try
        {
            ObservedWatch watch = await probe.GetWatchAsync(root.Id);
            Assert.Equal(ReconcileEnqueueOutcome.Queued, await firstAdmission.Task.WaitAsync(TestTimeout));
            switch (change)
            {
                case "move":
                    Directory.Move(selected, Path.Combine(destination, "moved"));
                    Directory.CreateDirectory(selected);
                    break;
                case "delete":
                    Directory.Delete(selected);
                    break;
                case "acl":
                    restoreAccess = WindowsEnrolledTreeReaderTests.DenyList(selected);
                    break;
                case "parent":
                    try
                    {
                        Directory.Move(parent, Path.Combine(destination, "moved"));
                    }
                    catch (IOException failure) when ((failure.HResult & 0xFFFF) is 5 or 32)
                    {
                        parentBlocked = true;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        parentBlocked = true;
                    }

                    break;
            }

            if (!parentBlocked)
            {
                watch.Inject(RootWatchNotification.Loss);
                (await refresh.Task.WaitAsync(TestTimeout))();
                await watch.Drained.Task.WaitAsync(TestTimeout);
            }
        }
        finally
        {
            try
            {
                stop.Cancel();
                await run.WaitAsync(TestTimeout);
            }
            finally
            {
                restoreAccess?.Invoke();
            }
        }

        if (parentBlocked)
        {
            Directory.Move(parent, Path.Combine(destination, "moved"));
        }

        Assert.Equal(0, await run);
        Assert.Empty(error.ToString());
        if (change == "acl")
        {
            JsonElement suspension = Assert.Single(ReadDiagnostics(Data), record => Code(record) == "ROOT_WATCH_SUSPENDED");
            Assert.Equal("access_denied", suspension.GetProperty("watch_reason").GetString());
        }

        using SqliteConnectionFactory storage = await SqliteConnectionFactory.CreateAsync(Data);
        Assert.Equal(1, admissions);
        await AssertSingleQueuedReconciliationAsync(storage, root.Id);
    }

    [WindowsTheory]
    [InlineData("backoff")]
    [InlineData("probe")]
    [InlineData("enqueue")]
    [InlineData("drain")]
    [InlineData("timeout")]
    public async Task InstalledWatchStopRespectsCooperativeCancellationAndDrainOwnership(string phase)
    {
        using InstalledStorageFixture fixture = new();
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(fixture.Data))
        {
            root = await EnrollAsync(new(seed), fixture.CreateFolder("selected"));
        }

        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim release = new();
        WatchingProbe probe = new()
        {
            Probe = phase == "probe" ? (_, token) =>
            {
                entered.TrySetResult();
                token.WaitHandle.WaitOne(TestTimeout);
                token.ThrowIfCancellationRequested();
                return null;
            }
            : null,
        };
        bool holdDrain = phase is "drain" or "timeout";
        IRootWatcherFactory? native = holdDrain ? new WindowsRootWatcherFactory(new(BeforeCompletion: () =>
        {
            entered.TrySetResult();
            release.Wait(TestTimeout);
        })) : null;
        ConcurrentQueue<int> statuses = new();
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        bool timeout = phase == "timeout";
        WorkerWatchHooks watchHooks = new(DecorateFactory: inner => probe.Decorate(native ?? inner),
            DecorateScheduler: _ => new WatchScheduler(async (_, _, _, token) =>
            {
                if (phase == "backoff")
                {
                    throw new Microsoft.Data.Sqlite.SqliteException("synthetic busy", 5);
                }

                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("The scheduler should have been cancelled.");
            }), Observe: observation =>
            {
                if (phase == "backoff" && observation.Event == RootWatchEvent.ScheduleFailed)
                {
                    entered.TrySetResult();
                }
            });
        Task<int> run = WorkerCommand.RunServiceAsync(ServiceArguments(fixture.Data, ServiceTokenFactsFixture.OwnerSid),
            output, error, stop.Token, new(Installed: SimulatedOwner(fixture) with
            {
                IsServiceContext = () => true,
                SetServiceExitCode = statuses.Enqueue,
            }, Watching: watchHooks, ShutdownTimeout: timeout ? TimeSpan.FromMilliseconds(150) : null,
               DrainTimeout: timeout ? TimeSpan.FromMilliseconds(150) : null));
        ObservedWatch? watch = null;
        try
        {
            watch = await probe.GetWatchAsync(root.Id);
            if (!holdDrain)
            {
                watch.Inject(RootWatchNotification.Loss);
            }
            else
            {
                stop.Cancel();
            }

            await entered.Task.WaitAsync(TestTimeout);
            WorkerStorageOpenException busy = await Assert.ThrowsAsync<WorkerStorageOpenException>(fixture.OpenWorkerAsync);
            Assert.Equal(WorkerStorageFailure.LeaseBusy, busy.Failure);
            stop.Cancel();
            if (timeout)
            {
                Assert.Equal(9, await run.WaitAsync(TestTimeout));
                Assert.False(watch.Drained.Task.IsCompleted);
                Assert.Equal(WorkerStorageFailure.LeaseBusy,
                    (await Assert.ThrowsAsync<WorkerStorageOpenException>(fixture.OpenWorkerAsync)).Failure);
            }
        }
        finally
        {
            release.Set();
            stop.Cancel();
            await run.WaitAsync(TestTimeout);
            if (watch is not null)
            {
                await watch.Drained.Task.WaitAsync(TestTimeout);
            }
        }

        if (timeout)
        {
            Assert.Contains("HOST_STOP_TIMEOUT", error.ToString());
            using WorkerStorageOwner next = await WaitForReleasedLeaseAsync(fixture);
        }
        else
        {
            Assert.Equal(0, await run);
            Assert.Empty(error.ToString());
            using WorkerStorageOwner next = await fixture.OpenWorkerAsync();
        }

        Assert.DoesNotContain("HOST_WORKER_FAILED", error.ToString());
        Assert.DoesNotContain(statuses, code => code != 0);
    }

    private static async Task<WorkerStorageOwner> WaitForReleasedLeaseAsync(InstalledStorageFixture fixture)
    {
        using CancellationTokenSource deadline = new(TestTimeout);
        while (true)
        {
            try
            {
                return await fixture.OpenWorkerAsync();
            }
            catch (WorkerStorageOpenException failure) when (failure.Failure == WorkerStorageFailure.LeaseBusy)
            {
                await Task.Delay(20, deadline.Token);
            }
        }
    }

    private sealed class WatchScheduler(
        Func<long, long, DateTimeOffset, CancellationToken, Task<ReconcileEnqueueOutcome>> enqueue) : IRootReconciliationScheduler
    {
        public Task<ReconcileEnqueueOutcome> TryEnqueueAsync(
            long rootId, long expectedPolicyRevision, DateTimeOffset requestedAt, CancellationToken cancellationToken) =>
            enqueue(rootId, expectedPolicyRevision, requestedAt, cancellationToken);
    }

    private sealed class WatchingProbe
    {
        private readonly ConcurrentDictionary<long, TaskCompletionSource<ObservedWatch>> _ready = new();
        internal ConcurrentQueue<long> Attempts { get; } = new();
        internal Func<IndexRoot, CancellationToken, RootWatchFailure?>? Probe { get; init; }
        internal Func<IndexRoot, RootWatchFailure?>? Recheck { get; init; }
        internal bool SuppressNativeNotifications { get; init; }
        internal Action<ObservedWatch>? OnArm { get; init; }
        internal bool RejectArm { get; init; }

        internal IRootWatcherFactory Decorate(IRootWatcherFactory inner) => new RecordingFactory(this, inner);
        internal Task<ObservedWatch> GetWatchAsync(long rootId) => Notice(rootId).Task.WaitAsync(TestTimeout);
        private TaskCompletionSource<ObservedWatch> Notice(long rootId) =>
            _ready.GetOrAdd(rootId, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        private sealed class RecordingFactory(WatchingProbe owner, IRootWatcherFactory inner) : IRootWatcherFactory
        {
            public RootWatchFailure? Probe(IndexRoot root, CancellationToken cancellationToken) =>
                owner.Probe is { } probe ? probe(root, cancellationToken) : inner.Probe(root, cancellationToken);

            public RootWatchArmResult Arm(IndexRoot root, Action<RootWatchNotification> report,
                CancellationToken cancellationToken)
            {
                owner.Attempts.Enqueue(root.Id);
                if (owner.RejectArm)
                {
                    return new RootWatchArmResult.Rejected(new(RootWatchFailureReason.Unavailable));
                }

                Channel<RootWatchRecord> records = Channel.CreateUnbounded<RootWatchRecord>();
                RootWatchArmResult result = inner.Arm(root, notification =>
                {
                    if (!owner.SuppressNativeNotifications)
                    {
                        report(notification);
                    }
                    foreach (RootWatchRecord record in notification.Records.Span)
                    {
                        records.Writer.TryWrite(record);
                    }
                }, cancellationToken);
                if (result is RootWatchArmResult.Armed armed)
                {
                    ObservedWatch observed = new(armed.Subscription, records.Reader, report, owner.Recheck);
                    owner.Notice(root.Id).TrySetResult(observed);
                    owner.OnArm?.Invoke(observed);
                    return new RootWatchArmResult.Armed(observed);
                }

                return result;
            }
        }
    }

    private sealed class ObservedWatch(
        IRootWatchSubscription inner, ChannelReader<RootWatchRecord> records, Action<RootWatchNotification> report,
        Func<IndexRoot, RootWatchFailure?>? recheck)
        : IRootWatchSubscription
    {
        internal TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public RootWatchFailure? CancellationFailure => inner.CancellationFailure;
        public RootWatchFailure? Recheck(IndexRoot root, CancellationToken cancellationToken) =>
            recheck?.Invoke(root) ?? inner.Recheck(root, cancellationToken);
        internal void Inject(RootWatchNotification notification) => report(notification);

        internal async Task WaitForRecordAsync(RootWatchAction action, string relativeName)
        {
            using CancellationTokenSource deadline = new(TestTimeout);
            while (true)
            {
                RootWatchRecord next = await records.ReadAsync(deadline.Token);
                if (next.Action == action && next.RelativeName.Equals(relativeName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            Drained.TrySetResult();
        }
    }
}
