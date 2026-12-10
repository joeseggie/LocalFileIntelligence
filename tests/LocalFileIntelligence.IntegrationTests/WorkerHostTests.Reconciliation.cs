using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using static LocalFileIntelligence.IntegrationTests.WorkerDiagnosticsTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    public static TheoryData<string, string> ReconciliationChanges
    {
        get
        {
            TheoryData<string, string> cases = new();
            foreach (string trigger in new[] { "periodic", "overflow", "downtime" })
            {
                foreach (string operation in new[] { "create", "change", "rename", "delete", "rename-tree", "delete-tree" })
                {
                    cases.Add(trigger, operation);
                }
            }

            return cases;
        }
    }

    [WindowsTheory]
    [MemberData(nameof(ReconciliationChanges))]
    public async Task RuntimeReconciliationMatchesFreshScan(string trigger, string operation)
    {
        string selected = CreateDirectory("selected");
        string file = Path.Combine(selected, "fixture.txt");
        string directory = Path.Combine(selected, "subtree");
        string leaf = Path.Combine(directory, "nested", "leaf.txt");
        string movedLeaf = Path.Combine(selected, "moved-tree", "nested", "leaf.txt");
        string renamed = Path.Combine(selected, "renamed.txt");
        WindowsEnrolledTreeReaderTests.StableFileChangeTimes snapshots = new();
        if (operation != "create")
        {
            File.WriteAllText(file, "synthetic original");
            CaptureHash(file);
        }

        if (operation.EndsWith("-tree", StringComparison.Ordinal))
        {
            Directory.CreateDirectory(Path.Combine(directory, "nested"));
            File.WriteAllText(leaf, "synthetic hierarchy");
            CaptureHash(leaf);
        }

        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
        }

        TestClock clock = new(DateTimeOffset.UtcNow);
        TestClock watchClock = new(clock.GetUtcNow().AddDays(1));
        string? unseen = operation switch
        {
            "rename" or "delete" => "fixture.txt",
            "rename-tree" or "delete-tree" => @"subtree\nested\leaf.txt",
            _ => null,
        };

        if (trigger == "downtime")
        {
            Assert.Equal(0, (await RunSinglePassAsync(Data, new(IndexingClock: clock, DecorateReader: FixtureReader))).Exit);
            using (SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(Data))
            {
                await SeedUnseenContentAsync(factory, root.Id, unseen, clock.GetUtcNow());
            }

            EditTree();
            clock.Advance(TimeSpan.FromHours(2));
            Assert.Equal(0, (await RunSinglePassAsync(Data, new(IndexingClock: clock, DecorateReader: FixtureReader))).Exit);
        }
        else
        {
            WatchingProbe probe = new() { RejectArm = trigger == "periodic", SuppressNativeNotifications = true };
            await using RuntimeHost host = new(Data, clock, new(DecorateFactory: probe.Decorate, Clock: watchClock),
                decorateReader: FixtureReader);
            await host.Started.WaitAsync(TestTimeout);
            SqliteConnectionFactory factory = await host.Storage.WaitAsync(TestTimeout);
            if (trigger == "overflow")
            {
                RootReconciliationObservation first = await host.NextAsync(RootReconciliationEvent.Result);
                Assert.Equal(RootMarkerDisposition.Completed, first.Outcome?.Disposition);
            }

            ScanRunSnapshot prior = Assert.IsType<ScanRunSnapshot>(await new SqliteScanRunRepository(factory).GetLatestAsync(root.Id));
            await SeedUnseenContentAsync(factory, root.Id, unseen, clock.GetUtcNow());
            EditTree();
            RootReconciliationObservation reconciled;
            if (trigger == "overflow")
            {
                (await probe.GetWatchAsync(root.Id)).Inject(RootWatchNotification.Loss);
                watchClock.Advance(TimeSpan.FromSeconds(5));
                reconciled = await host.AdvanceAndReadAsync(TimeSpan.FromSeconds(30), RootReconciliationEvent.Result);
            }
            else
            {
                reconciled = await host.AdvanceAndReadAsync(TimeSpan.FromMinutes(30), RootReconciliationEvent.Result);
            }

            ScanRunSnapshot latest = Assert.IsType<ScanRunSnapshot>(await new SqliteScanRunRepository(factory).GetLatestAsync(root.Id));
            Assert.Equal(prior.Generation + 1, latest.Generation);
            Assert.Equal(reconciled.CorrelationId, latest.CorrelationId);
            Assert.InRange(latest.StartedAt, prior.StartedAt, clock.GetUtcNow());
            Assert.True(reconciled.HashCoverageComplete);
        }

        using SqliteConnectionFactory actual = await SqliteConnectionFactory.CreateAsync(Data);
        ScanRunSnapshot completed = Assert.IsType<ScanRunSnapshot>(await new SqliteScanRunRepository(actual).GetLatestAsync(root.Id));
        Assert.Equal(ScanType.Reconciliation, completed.Type);
        Assert.True(completed.VerifiedEnd);
        if (unseen is not null)
        {
            Assert.True((await new SqliteFileEntryRepository(actual).GetByPathAsync(root.Id, unseen))?.IsDeleted);
            Assert.Equal(0, await SyntheticFtsCountAsync(actual));
        }

        string cleanStore = Path.Combine(Fixture, "fresh-data");
        IndexRoot comparison;
        using (SqliteConnectionFactory clean = await CreateMigratedAsync(cleanStore))
        {
            comparison = await EnrollAsync(new(clean), selected);
        }

        Assert.Equal(0, (await RunSinglePassAsync(cleanStore, new(IndexingClock: clock, DecorateReader: FixtureReader))).Exit);
        using SqliteConnectionFactory reference = await SqliteConnectionFactory.CreateAsync(cleanStore);
        Assert.Equal(await ReadLiveInventoryAsync(reference, comparison.Id), await ReadLiveInventoryAsync(actual, root.Id));

        void EditTree()
        {
            switch (operation)
            {
                case "create": File.WriteAllText(file, "synthetic new"); CaptureHash(file); break;
                case "change": File.AppendAllText(file, " with new content"); CaptureHash(file); break;
                case "rename": File.Move(file, renamed); CaptureHash(renamed); break;
                case "delete": File.Delete(file); break;
                case "rename-tree": Directory.Move(directory, Path.Combine(selected, "moved-tree")); CaptureHash(movedLeaf); break;
                case "delete-tree": Directory.Delete(directory, recursive: true); break;
                default: throw new InvalidOperationException("Unexpected fixture operation.");
            }
        }

        void CaptureHash(string path)
        {
            WindowsEnrolledTreeReaderTests.PrimeHashFixture(path);
            snapshots.Capture(path);
        }

        IEnrolledTreeReader FixtureReader(IEnrolledTreeReader _) =>
            new WindowsEnrolledTreeReader(WindowsDirectoryCursor.QueryPage, readBasicInfo: snapshots.Read);
    }

    [WindowsTheory]
    [InlineData("volume", ScanTerminalReason.VolumeUnavailable, RootMarkerDisposition.RetryScheduled)]
    [InlineData("denied", ScanTerminalReason.RootAccessDenied, RootMarkerDisposition.Failed)]
    [InlineData("replaced", ScanTerminalReason.RootReplaced, RootMarkerDisposition.Failed)]
    [InlineData("partial", ScanTerminalReason.CoverageGaps, RootMarkerDisposition.Failed)]
    [InlineData("expected", ScanTerminalReason.CoverageGaps, RootMarkerDisposition.CoverageOnly)]
    [InlineData("cancelled", ScanTerminalReason.Cancelled, RootMarkerDisposition.Stopped)]
    public async Task IncompleteRuntimeScanDoesNotSweep(string failure, ScanTerminalReason reason, RootMarkerDisposition disposition)
    {
        const string unseen = "synthetic-absent.txt";
        string selected = CreateDirectory("protected-root");
        string original = Path.Combine(selected, unseen);
        File.WriteAllText(original, "synthetic contents");
        WindowsEnrolledTreeReaderTests.PrimeHashFixture(original);
        WindowsEnrolledTreeReaderTests.StableFileChangeTimes snapshots = new(original);
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
        }

        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestClock clock = new(DateTimeOffset.UtcNow);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int gated = 0;
        RootEnumerationRecord? synthetic = null;
        WatchingProbe watch = new() { RejectArm = true };
        await using RuntimeHost host = new(Data, clock, new(DecorateFactory: watch.Decorate),
            decorateReader: _ => new SelectTreeReader(
                new WindowsEnrolledTreeReader(WindowsDirectoryCursor.QueryPage, readBasicInfo: snapshots.Read),
                () => Volatile.Read(ref synthetic)),
            beforeWalk: async (_, token) =>
            {
                if (Interlocked.Increment(ref gated) == 1)
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                }
            });
        await host.Started.WaitAsync(TestTimeout);
        SqliteConnectionFactory factory = await host.Storage.WaitAsync(TestTimeout);
        SqliteScanRunRepository scans = new(factory);
        SqliteIndexRootRepository roots = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        DateTimeOffset? committed = (await roots.GetByIdAsync(root.Id))?.LastScanAt;
        Assert.NotNull(committed);
        await SeedUnseenContentAsync(factory, root.Id, unseen, clock.GetUtcNow());
        RootReconciliationObservation started = await host.AdvanceAndReadAsync(TimeSpan.FromMinutes(30), RootReconciliationEvent.Started);
        await entered.Task.WaitAsync(TestTimeout);
        RootIndexHealth active = Assert.Single((await ReadHealthAsync(await host.Health)).Roots);
        Assert.Equal(RunningScanState.Active, active.RunningScan);
        Assert.Equal(ScanCoverage.InProgress, active.MetadataCoverage);
        Assert.Equal(RootStartupState.ScanFinished, active.StartupState);
        File.Delete(original);
        if (failure == "replaced")
        {
            Directory.Move(selected, selected + "-original");
            Directory.CreateDirectory(selected);
            File.WriteAllText(Path.Combine(selected, "outside-enrollment.txt"), "synthetic replacement");
        }

        if (failure == "cancelled")
        {
            await host.StopAsync();
            using SqliteConnectionFactory afterStop = await SqliteConnectionFactory.CreateAsync(Data);
            await AssertPreservedAsync(afterStop);
            Assert.Equal(0, (await RunSinglePassAsync(Data, new(IndexingClock: clock))).Exit);
            Assert.True((await new SqliteFileEntryRepository(afterStop).GetByPathAsync(root.Id, unseen))?.IsDeleted);
            Assert.Equal(0, await SyntheticFtsCountAsync(afterStop));
            return;
        }

        Volatile.Write(ref synthetic, failure switch
        {
            "volume" => new RootEnumerationRecord.Fatal(RootEnumerationFailure.VolumeUnavailable),
            "denied" => new RootEnumerationRecord.Fatal(RootEnumerationFailure.RootAccessDenied),
            "partial" => new RootEnumerationRecord.Gap(RootEnumerationGap.ChildDenied),
            "expected" => new RootEnumerationRecord.Gap(RootEnumerationGap.ReparseNotFollowed),
            _ => null,
        });
        release.SetResult();
        RootReconciliationObservation result = await host.NextAsync(RootReconciliationEvent.Result);
        Assert.Equal(disposition, result.Outcome?.Disposition);
        await AssertPreservedAsync(factory);
        if (failure == "expected")
        {
            Assert.Equal(IndexHealth.Healthy, (await ReadHealthAsync(await host.Health)).Health);
        }

        if (failure == "replaced")
        {
            Assert.Null(await entries.GetByPathAsync(root.Id, "outside-enrollment.txt"));
            File.Delete(Path.Combine(selected, "outside-enrollment.txt"));
            Directory.Delete(selected);
            Directory.Move(selected + "-original", selected);
        }

        Volatile.Write(ref synthetic, null);
        Assert.Equal(RootMarkerDisposition.Completed, (await host.AdvanceAndReadAsync(TimeSpan.FromMinutes(30),
            RootReconciliationEvent.Result)).Outcome?.Disposition);
        RootIndexHealth healthy = Assert.Single((await ReadHealthAsync(await host.Health)).Roots);
        Assert.Equal(ScanCoverage.Verified, healthy.MetadataCoverage);
        Assert.True(healthy.HashCoverageComplete);
        Assert.Equal(RootStartupState.ScanFinished, healthy.StartupState);
        Assert.True((await entries.GetByPathAsync(root.Id, unseen))?.IsDeleted);
        Assert.Equal(0, await SyntheticFtsCountAsync(factory));
        await host.StopAsync();
        JsonElement notice = Assert.Single(ReadDiagnostics(Data), record => Code(record) == "ROOT_RECONCILE_RESULT"
            && record.GetProperty("correlation_id").GetGuid() == started.CorrelationId);
        Assert.False(notice.TryGetProperty("pass_id", out _));
        AssertRedacted(notice.GetRawText(), unseen);
        if (failure == "expected")
        {
            Assert.Equal("info", notice.GetProperty("level").GetString());
        }

        async Task AssertPreservedAsync(SqliteConnectionFactory storage)
        {
            IndexRoot current = Assert.IsType<IndexRoot>(await new SqliteIndexRootRepository(storage).GetByIdAsync(root.Id));
            ScanRunSnapshot attempt = Assert.IsType<ScanRunSnapshot>(await new SqliteScanRunRepository(storage).GetLatestAsync(root.Id));
            Assert.Equal(started.CorrelationId, attempt.CorrelationId);
            Assert.Equal(reason, attempt.Reason);
            Assert.False(attempt.VerifiedEnd);
            Assert.Equal(committed, current.LastScanAt);
            Assert.Equal(root.DirectoryIdentity, current.DirectoryIdentity);
            Assert.False((await new SqliteFileEntryRepository(storage).GetByPathAsync(root.Id, unseen))?.IsDeleted);
            if (failure == "replaced")
            {
                Assert.NotEqual(RootCacheState.Current, current.CacheState);
                Assert.Empty(await entries.ListChildrenAsync(root.Id, "", null, 10));
                Assert.Equal(new RootInventory.NotCounted(InventoryOmission.CacheFenced),
                    Assert.Single((await ReadHealthAsync(await host.Health)).Roots).Index.Inventory);
            }
            else
            {
                Assert.Equal(RootCacheState.Current, current.CacheState);
                Assert.Equal(1, await SyntheticFtsCountAsync(storage));
            }
        }
    }

    [WindowsFact]
    public async Task FirstArmLossDuringWalkLeavesOnePacedSuccessorAndStableResultsAreQuiet()
    {
        IndexRoot root = await EnrollEmptyRuntimeRootAsync();
        TestClock clock = new(DateTimeOffset.UtcNow);
        const string preArmGap = "synthetic-between-startup-and-arm";
        WatchingProbe watch = new()
        {
            SuppressNativeNotifications = true,
            OnArm = _ => Directory.CreateDirectory(Path.Combine(root.Path, preArmGap)),
        };
        Channel<ReconcileEnqueueOutcome> admissions = Channel.CreateUnbounded<ReconcileEnqueueOutcome>();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using RuntimeHost host = new(Data, clock, new(DecorateFactory: watch.Decorate, Clock: clock,
            DecorateScheduler: scheduler => RecordAdmissions(scheduler, admissions.Writer)),
            beforeWalk: (run, token) => run.Generation == 2 ? release.Task.WaitAsync(token) : Task.CompletedTask);
        RootReconciliationObservation first = await host.NextAsync(RootReconciliationEvent.Started);
        Assert.Equal(ReconcileEnqueueOutcome.Queued, await admissions.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout));
        ObservedWatch armed = await watch.GetWatchAsync(root.Id);
        armed.Inject(RootWatchNotification.Loss);
        armed.Inject(RootWatchNotification.Loss);
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(ReconcileEnqueueOutcome.Queued, await admissions.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout));

        SqliteConnectionFactory factory = await host.Storage;
        SqliteScanRunRepository scans = new(factory);
        SqliteIndexJobRepository jobs = new(factory, clock);
        SqliteFileEntryRepository entries = new(factory);
        Assert.Equal(first.CorrelationId, (await scans.GetLatestAsync(root.Id))?.CorrelationId);
        Assert.Null(await entries.GetByPathAsync(root.Id, preArmGap));
        await AssertSingleQueuedReconciliationAsync(factory, root.Id, total: 2);
        clock.Advance(TimeSpan.FromMinutes(30));
        release.SetResult();
        Assert.Equal(first.CorrelationId, (await host.NextAsync(RootReconciliationEvent.Result)).CorrelationId);
        ScanRunSnapshot firstFinish = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
        Assert.Equal(firstFinish.Generation, (await entries.GetByPathAsync(root.Id, preArmGap))?.LastSeenGeneration);
        RootReconciliationState waiting = Assert.Single(await jobs.ReadRootWorkAsync([root.Id], default));
        Assert.NotNull(waiting.Marker);
        Assert.Equal(firstFinish.CompletedAt?.AddSeconds(30), waiting.Pacing.Until);
        Assert.Equal(RootMarkerDisposition.Completed, (await host.AdvanceAndReadAsync(TimeSpan.FromSeconds(30),
            RootReconciliationEvent.Result)).Outcome?.Disposition);
        ScanRunSnapshot successor = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
        Assert.Equal(3, successor.Generation);
        Assert.True(successor.StartedAt >= waiting.Pacing.Until);
        Assert.Equal(RootMarkerDisposition.Completed, (await host.AdvanceAndReadAsync(TimeSpan.FromMinutes(30),
            RootReconciliationEvent.Result)).Outcome?.Disposition);
        Assert.Equal(4, (await scans.GetLatestAsync(root.Id))?.Generation);
        await host.StopAsync();
        JsonElement result = Assert.Single(ReadDiagnostics(Data), record => Code(record) == "ROOT_RECONCILE_RESULT");
        Assert.Equal(first.CorrelationId, result.GetProperty("correlation_id").GetGuid());
    }

    [WindowsFact]
    public async Task VerifiedRearmExpeditesOnlyOnceAcrossAContinuousUnavailableFloor()
    {
        IndexRoot root = await EnrollEmptyRuntimeRootAsync();
        TestClock clock = new(DateTimeOffset.UtcNow);
        bool runtime = false;
        bool failWalk = true;
        bool failWatch = false;
        TaskCompletionSource<Action> refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<ObservedWatch> arms = Channel.CreateUnbounded<ObservedWatch>();
        Channel<ReconcileEnqueueOutcome> admissions = Channel.CreateUnbounded<ReconcileEnqueueOutcome>();
        WatchingProbe watch = new()
        {
            Recheck = _ => Volatile.Read(ref failWatch) ? new(RootWatchFailureReason.Unavailable) : null,
            OnArm = armed => arms.Writer.TryWrite(armed),
        };
        await using RuntimeHost host = new(Data, clock, new(DecorateFactory: watch.Decorate, Clock: clock,
            CaptureRefresh: refresh.SetResult, DecorateScheduler: scheduler => RecordAdmissions(scheduler, admissions.Writer)),
            decorateReader: inner => new SelectTreeReader(inner, () => Volatile.Read(ref runtime) && Volatile.Read(ref failWalk)
                ? new RootEnumerationRecord.Fatal(RootEnumerationFailure.VolumeUnavailable) : null),
            beforeWalk: (_, _) =>
            {
                Volatile.Write(ref runtime, true);
                return Task.CompletedTask;
            });
        ObservedWatch current = await arms.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
        Assert.Equal(ReconcileEnqueueOutcome.Queued, await admissions.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout));
        Assert.Equal(RootMarkerDisposition.RetryScheduled, (await host.NextAsync(RootReconciliationEvent.Result)).Outcome?.Disposition);
        Assert.Equal(RootMarkerDisposition.RetryScheduled, (await host.AdvanceAndReadAsync(TimeSpan.FromSeconds(30),
            RootReconciliationEvent.Result)).Outcome?.Disposition);
        Assert.Equal(RootMarkerDisposition.Failed, (await host.AdvanceAndReadAsync(TimeSpan.FromSeconds(60),
            RootReconciliationEvent.Result)).Outcome?.Disposition);

        SqliteConnectionFactory factory = await host.Storage;
        SqliteScanRunRepository scans = new(factory);
        SqliteIndexJobRepository jobs = new(factory, clock);
        RootReconciliationState failed = Assert.Single(await jobs.ReadRootWorkAsync([root.Id], default));
        DateTimeOffset firstFloor = Assert.IsType<DateTimeOffset>(failed.Pacing.UnavailableUntil);
        current = await FlapAsync(current);
        Assert.Equal(RootMarkerDisposition.Failed, (await host.NextAsync(RootReconciliationEvent.Result)).Outcome?.Disposition);
        ScanRunSnapshot expedited = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
        Assert.True(expedited.StartedAt < firstFloor);

        await FlapAsync(current);
        RootReconciliationState waiting = Assert.Single(await jobs.ReadRootWorkAsync([root.Id], default));
        DateTimeOffset paced = Assert.IsType<DateTimeOffset>(waiting.Pacing.UnavailableUntil);
        Assert.True(paced > firstFloor);
        Assert.Equal(0, waiting.Marker?.Attempts);
        Volatile.Write(ref failWalk, false);
        Assert.Equal(RootMarkerDisposition.Completed, (await host.AdvanceAndReadAsync(paced - clock.GetUtcNow(),
            RootReconciliationEvent.Result)).Outcome?.Disposition);
        ScanRunSnapshot resumed = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
        Assert.Equal(expedited.Generation + 1, resumed.Generation);
        Assert.True(resumed.StartedAt >= paced);

        async Task<ObservedWatch> FlapAsync(ObservedWatch prior)
        {
            Action wake = await refresh.Task.WaitAsync(TestTimeout);
            Volatile.Write(ref failWatch, true);
            wake();
            await prior.Drained.Task.WaitAsync(TestTimeout);
            Volatile.Write(ref failWatch, false);
            clock.Advance(TimeSpan.FromSeconds(31));
            wake();
            ObservedWatch rearmed = await arms.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
            Assert.Equal(ReconcileEnqueueOutcome.Queued, await admissions.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout));
            return rearmed;
        }
    }

    [WindowsFact]
    public async Task MissingEnrolledFolderRetriesBeforeReconcilingTheRestoredBinding()
    {
        IndexRoot root = await EnrollEmptyRuntimeRootAsync();
        const string prior = "previous.txt", replacement = "current.txt";
        string file = Path.Combine(root.Path, prior);
        File.WriteAllText(file, "synthetic before rename");
        WindowsEnrolledTreeReaderTests.PrimeHashFixture(file);
        WindowsEnrolledTreeReaderTests.StableFileChangeTimes snapshots = new(file);
        TestClock clock = new(DateTimeOffset.UtcNow);
        WatchingProbe watch = new() { RejectArm = true };
        await using RuntimeHost host = new(Data, clock, new(DecorateFactory: watch.Decorate),
            decorateReader: _ => new WindowsEnrolledTreeReader(WindowsDirectoryCursor.QueryPage, readBasicInfo: snapshots.Read));
        await host.Started.WaitAsync(TestTimeout);
        SqliteConnectionFactory factory = await host.Storage;
        SqliteScanRunRepository scans = new(factory);
        SqliteFileEntryRepository files = new(factory);
        ScanRunSnapshot initial = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
        await SeedUnseenContentAsync(factory, root.Id, prior, clock.GetUtcNow());
        Assert.Equal(1, await SyntheticFtsCountAsync(factory));
        string moved = root.Path + "-away";
        Directory.Move(root.Path, moved);
        File.Move(Path.Combine(moved, prior), Path.Combine(moved, replacement));

        TimeSpan advance = TimeSpan.FromMinutes(30);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            RootReconciliationObservation failure = await host.AdvanceAndReadAsync(advance, RootReconciliationEvent.ProbeFailed);
            Assert.Equal(RootMarkerDisposition.RetryScheduled, failure.Outcome?.Disposition);
            Assert.Equal(RootProbeFailure.Unavailable, failure.Outcome?.ProbeFailure);
            Assert.Equal(RootBindingLossKind.Missing, failure.Outcome?.BindingLoss?.Kind);
            Assert.Null(failure.CorrelationId);
            Assert.Equal(initial.Id, (await scans.GetLatestAsync(root.Id))?.Id);
            Assert.False((await files.GetByPathAsync(root.Id, prior))?.IsDeleted);
            Assert.Null(await files.GetByPathAsync(root.Id, replacement));
            Assert.Empty(await files.ListChildrenAsync(root.Id, "", null, 10));
            RootIndexHealth health = Assert.Single((await ReadHealthAsync(await host.Health)).Roots);
            Assert.Equal(IndexHealth.Degraded, health.Health);
            Assert.Equal(new RootInventory.NotCounted(InventoryOmission.CacheFenced), health.Index.Inventory);
            const string retry = "FROM index_jobs WHERE dedupe_key = 'root-reconcile' AND status = 'queued';";
            Assert.Equal(attempt, await ScalarAsync<long>(factory, "SELECT attempts " + retry));
            DateTimeOffset due = UtcTimestamp.Parse(await ScalarAsync<string>(factory, "SELECT next_attempt_at " + retry));
            Assert.Equal(UtcTimestamp.Parse(UtcTimestamp.Format(clock.GetUtcNow().AddSeconds(30 * attempt))), due);
            advance = due - clock.GetUtcNow();
        }

        Assert.Equal(0, await SyntheticFtsCountAsync(factory));
        Assert.Null((await files.GetByPathAsync(root.Id, prior))?.Sha256);
        Directory.Move(moved, root.Path);
        RootReconciliationObservation restored = await host.AdvanceAndReadAsync(advance, RootReconciliationEvent.Result);
        Assert.Equal(RootMarkerDisposition.Completed, restored.Outcome?.Disposition);
        ScanRunSnapshot verified = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
        Assert.Equal(initial.Generation + 1, verified.Generation);
        Assert.True(verified.VerifiedEnd);
        Assert.True((await files.GetByPathAsync(root.Id, prior))?.IsDeleted);
        Assert.Equal(verified.Generation, (await files.GetByPathAsync(root.Id, replacement))?.LastSeenGeneration);
    }

    [WindowsFact]
    public async Task StartupReprobesLegacyErrorAndDrainsBeforeReopeningExpectedCoverage()
    {
        IndexRoot root = await EnrollEmptyRuntimeRootAsync();
        const string nested = @"deep\retained.txt";
        const string top = "observed.txt";
        Directory.CreateDirectory(Path.Combine(root.Path, "deep"));
        string retainedPath = Path.Combine(root.Path, nested);
        string observedPath = Path.Combine(root.Path, top);
        File.WriteAllText(retainedPath, "synthetic to retain");
        File.WriteAllText(Path.Combine(root.Path, "deep", "sibling.txt"), "synthetic sibling");
        File.WriteAllText(observedPath, "synthetic to observe");
        WindowsEnrolledTreeReaderTests.PrimeHashFixture(retainedPath);
        WindowsEnrolledTreeReaderTests.PrimeHashFixture(observedPath);
        WindowsEnrolledTreeReaderTests.StableFileChangeTimes snapshots = new(retainedPath, observedPath);
        TestClock clock = new(DateTimeOffset.UtcNow);
        Assert.Equal(0, (await RunSinglePassAsync(Data, new(IndexingClock: clock, DecorateReader: NativeReader))).Exit);

        using SqliteConnectionFactory store = await SqliteConnectionFactory.CreateAsync(Data);
        SqliteIndexRootRepository roots = new(store);
        SqliteScanRunRepository scans = new(store);
        SqliteFileEntryRepository files = new(store);
        ScanRunSnapshot initial = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
        FileEntry prior = Assert.IsType<FileEntry>(await files.GetByPathAsync(root.Id, nested));
        FileEntry observed = Assert.IsType<FileEntry>(await files.GetByPathAsync(root.Id, top));
        await SeedUnseenContentAsync(store, root.Id, nested, clock.GetUtcNow());

        File.Delete(retainedPath);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, (await RunSinglePassAsync(Data, new(IndexingClock: clock, DecorateReader: LimitedReader))).Exit);
        Assert.Equal(ScanTerminalReason.CoverageGaps, (await scans.GetLatestAsync(root.Id))?.Reason);
        Assert.Contains(await files.ListChildrenAsync(root.Id, "deep", null, 10), entry => entry.Id == prior.Id);
        Assert.Equal(1, await SyntheticFtsCountAsync(store));

        await ExecuteAsync(store,
            "UPDATE index_roots SET status = 'error', last_error = 'root_missing' WHERE id = $id;", ("$id", root.Id));
        Assert.Equal(RootCacheState.Current, (await roots.GetByIdAsync(root.Id))?.CacheState);
        string moved = root.Path + "-away";
        Directory.Move(root.Path, moved);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, (await RunSinglePassAsync(Data, new(IndexingClock: clock))).Exit);
        Assert.Equal(ScanTerminalReason.RootMissing, (await scans.GetLatestAsync(root.Id))?.Reason);
        Assert.Equal(RootCacheState.Pending, (await roots.GetByIdAsync(root.Id))?.CacheState);
        Assert.Equal(initial.CompletedAt, (await roots.GetByIdAsync(root.Id))?.LastScanAt);
        Assert.Empty(await files.ListChildrenAsync(root.Id, "", null, 10));
        Assert.Equal(1, await SyntheticFtsCountAsync(store));

        Directory.Move(moved, root.Path);
        await new SqliteIndexJobRepository(store, clock).TryEnqueueAsync(root.Id, root.PolicyRevision, clock.GetUtcNow(), default);
        WatchingProbe watch = new() { RejectArm = true };
        await using RuntimeHost host = new(Data, clock, new(DecorateFactory: watch.Decorate),
            decorateReader: LimitedReader);
        Assert.Equal(RootMarkerDisposition.CoverageOnly, (await host.NextAsync(RootReconciliationEvent.Result)).Outcome?.Disposition);
        SqliteConnectionFactory active = await host.Storage;
        scans = new(active);
        files = new(active);
        ScanRunSnapshot reopened = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
        Assert.Equal(initial.Generation + 3, reopened.Generation);
        Assert.False(reopened.VerifiedEnd);
        Assert.Equal(1, reopened.GapCounts?[RootEnumerationGap.DepthLimit]);
        Assert.Equal(RootCacheState.Current, (await new SqliteIndexRootRepository(active).GetByIdAsync(root.Id))?.CacheState);
        Assert.Contains(await files.ListChildrenAsync(root.Id, "", null, 10), entry => entry.Id == observed.Id);
        Assert.Empty(await files.ListChildrenAsync(root.Id, "deep", null, 10));
        FileEntry hidden = Assert.IsType<FileEntry>(await files.GetByPathAsync(root.Id, nested));
        Assert.Equal(prior.Id, hidden.Id);
        Assert.False(hidden.IsDeleted);
        Assert.Null(hidden.Sha256);
        Assert.Equal(0, await SyntheticFtsCountAsync(active));
        Assert.Equal("synthetic to observe", File.ReadAllText(observedPath));

        IEnrolledTreeReader NativeReader(IEnrolledTreeReader _) =>
            new WindowsEnrolledTreeReader(WindowsDirectoryCursor.QueryPage, readBasicInfo: snapshots.Read);

        IEnrolledTreeReader LimitedReader(IEnrolledTreeReader reader) => new DepthLimitedTreeReader(NativeReader(reader));
    }

    [WindowsFact]
    public async Task TerminalPreflightDegradesReadyRootWithoutStartingAScanOrTakingPaths()
    {
        IndexRoot root = await EnrollEmptyRuntimeRootAsync();
        bool deny = true;
        TestClock clock = new(DateTimeOffset.UtcNow);
        WatchingProbe watch = new() { RejectArm = true };
        await using RuntimeHost host = new(Data, clock, new(DecorateFactory: watch.Decorate),
            pathJobs: new(DecorateReader: inner => new ObservingPathReader(inner, _ => { }, _ =>
                Volatile.Read(ref deny) ? PathJobOutcome.RootAccessDenied : null)));
        await host.Started.WaitAsync(TestTimeout);
        SqliteConnectionFactory factory = await host.Storage;
        SqliteScanRunRepository scans = new(factory);
        ScanRunSnapshot initial = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
        RootReconciliationObservation probe = await host.AdvanceAndReadAsync(TimeSpan.FromMinutes(30), RootReconciliationEvent.ProbeFailed);
        Assert.Equal(RootProbeFailure.AccessDenied, probe.Outcome?.ProbeFailure);
        Assert.Null(probe.CorrelationId);
        SqliteIndexJobRepository jobs = new(factory, clock);
        Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(root.Id, root.PolicyRevision,
            ["SYNTHETIC-MISSING.TXT"], clock.GetUtcNow(), default));
        RootIndexHealth denied = Assert.Single((await ReadHealthAsync(await host.Health)).Roots);
        Assert.Equal(RootProbeFailure.AccessDenied, denied.TerminalProbeFailure);
        Assert.Equal(IndexHealth.Degraded, denied.Health);
        Assert.Equal(IndexRootStatus.Ready, denied.Index.Status);
        Assert.Equal(1, denied.Index.Jobs.Queued);
        Assert.Equal(initial.CorrelationId, denied.Index.LatestScan?.CorrelationId);
        Assert.Equal(ScanCoverage.Verified, denied.MetadataCoverage);
        Volatile.Write(ref deny, false);
        await host.AdvanceAndReadAsync(TimeSpan.FromSeconds(30), RootReconciliationEvent.AccessVerified);
        Assert.Null(Assert.Single((await ReadHealthAsync(await host.Health)).Roots).TerminalProbeFailure);
        await host.StopAsync();
        JsonElement failed = Assert.Single(ReadDiagnostics(Data), record => Code(record) == "ROOT_RECONCILE_PROBE_FAILED");
        Assert.Equal(failed.GetProperty("worker_id").GetGuid(), failed.GetProperty("correlation_id").GetGuid());
        Assert.False(failed.TryGetProperty("pass_id", out _));
        AssertRedacted(failed.GetRawText(), "synthetic-missing.txt");
    }

    [WindowsFact]
    public async Task BootClockHoldReleasesTheWatchAndResumesRuntimeCatchUpWithoutRestart()
    {
        IndexRoot root = await EnrollEmptyRuntimeRootAsync();
        TestClock clock = new(DateTimeOffset.UtcNow);
        ScanRun held;
        using (SqliteConnectionFactory seed = await SqliteConnectionFactory.CreateAsync(Data))
        {
            held = await new SqliteScanRunRepository(seed).StartAsync(root.Id, ScanType.Initial, clock.GetUtcNow().AddMinutes(1));
        }

        WatchingProbe watch = new();
        TaskCompletionSource<Action> refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using RuntimeHost host = new(Data, clock, new(DecorateFactory: watch.Decorate, Clock: clock, CaptureRefresh: refresh.SetResult));
        await refresh.Task.WaitAsync(TestTimeout);
        RootIndexHealth blocked = Assert.Single((await ReadHealthAsync(await host.Health)).Roots);
        Assert.Equal(RunningScanState.ClockSkew, blocked.RunningScan);
        Assert.Empty(watch.Attempts);
        RootReconciliationObservation resumed = await host.AdvanceAndReadAsync(TimeSpan.FromSeconds(90), RootReconciliationEvent.Recovered);
        Assert.Equal(root.Id, resumed.RootId);
        Assert.Equal(root.PolicyRevision, resumed.PolicyRevision);
        await watch.GetWatchAsync(root.Id);
        Assert.Equal(RootMarkerDisposition.Completed, (await host.NextAsync(RootReconciliationEvent.Result)).Outcome?.Disposition);
        RootIndexHealth recovered = Assert.Single((await ReadHealthAsync(await host.Health)).Roots);
        Assert.Null(recovered.RunningScan);
        Assert.Equal(ScanCoverage.Verified, recovered.MetadataCoverage);
        Assert.Equal(("interrupted", 0L, false), await ReadRecoveredScanAsync(await host.Storage, held.Id));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnexpectedRuntimeFaultDrainsItsWatchAndKeepsTheUncommittedScan(bool wrongToken)
    {
        IndexRoot root = await EnrollEmptyRuntimeRootAsync();
        WatchingProbe watch = new();
        using CancellationTokenSource stop = new(TestTimeout);
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> run = RunForegroundAsync(Data, output, error, stop.Token, new(Watching: new(DecorateFactory: watch.Decorate),
            Reconciliation: new(BeforeWalk: (_, _) => throw (wrongToken
                ? new OperationCanceledException("synthetic runtime fault", new CancellationToken(canceled: true))
                : new InvalidOperationException("synthetic runtime fault")))));
        try
        {
            ObservedWatch armed = await watch.GetWatchAsync(root.Id);
            Assert.Equal(8, await run.WaitAsync(TestTimeout));
            await armed.Drained.Task.WaitAsync(TestTimeout);
            Assert.Contains("HOST_WORKER_FAILED", error.ToString());
            AssertRedacted(error.ToString(), "synthetic runtime fault");
        }
        finally
        {
            await stop.CancelAsync();
            await run.WaitAsync(TestTimeout);
        }

        using WorkerStorageOwner reopened = await SqliteConnectionFactory.CreateForWorkerAsync(Data);
        ScanRunSnapshot latest = Assert.IsType<ScanRunSnapshot>(await new SqliteScanRunRepository(reopened.Factory).GetLatestAsync(root.Id));
        Assert.Equal(ScanType.Reconciliation, latest.Type);
        Assert.Equal(ScanStatus.Running, latest.Status);
        Assert.False(latest.VerifiedEnd);
    }

    private async Task<IndexRoot> EnrollEmptyRuntimeRootAsync()
    {
        using SqliteConnectionFactory seed = await CreateMigratedAsync(Data);
        return await EnrollAsync(new(seed), CreateDirectory("runtime-root"));
    }

    private static IRootReconciliationScheduler RecordAdmissions(
        IRootReconciliationScheduler inner, ChannelWriter<ReconcileEnqueueOutcome> admissions) =>
        new WatchScheduler(async (id, policy, utc, token) =>
        {
            ReconcileEnqueueOutcome result = await inner.TryEnqueueAsync(id, policy, utc, token);
            admissions.TryWrite(result);
            return result;
        });

    private static async Task SeedUnseenContentAsync(SqliteConnectionFactory factory, long rootId, string? path, DateTimeOffset now)
    {
        if (path is null)
        {
            return;
        }

        FileEntry entry = Assert.IsType<FileEntry>(await new SqliteFileEntryRepository(factory).GetByPathAsync(rootId, path));
        Assert.NotNull(entry.Sha256);
        await ExecuteAsync(factory,
            """
            UPDATE file_entries SET last_indexed_at = $now, extraction_status = 'extracted', indexing_status = 'indexed' WHERE id = $id;
            INSERT INTO file_contents (file_id, file_revision, extracted_text, extractor, extractor_version, extracted_at, content_length)
            SELECT id, revision, 'syntheticunseenterm', 'fixture', '1', $now, 19 FROM file_entries WHERE id = $id;
            """, ("$now", UtcTimestamp.Format(now)), ("$id", entry.Id));
    }

    private static Task<long> SyntheticFtsCountAsync(SqliteConnectionFactory factory) => ScalarAsync<long>(factory,
        "SELECT COUNT(*) FROM file_contents_fts WHERE file_contents_fts MATCH 'syntheticunseenterm';");

    private static async Task<string[]> ReadLiveInventoryAsync(SqliteConnectionFactory factory, long rootId)
    {
        await using SqliteConnectionLease lease = await factory.OpenReaderAsync();
        await using var command = lease.Connection.CreateCommand();
        command.CommandText =
            """
            SELECT json_array(relative_path, entry_type, size_bytes, created_at_fs, modified_at_fs,
                volume_file_identity, ntfs_change_time_ticks, sha256)
            FROM file_entries WHERE root_id = $id AND is_deleted = 0 ORDER BY path_key;
            """;
        command.Parameters.AddWithValue("$id", rootId);
        List<string> rows = [];
        await using var rowsReader = await command.ExecuteReaderAsync();
        while (await rowsReader.ReadAsync())
        {
            rows.Add(rowsReader.GetString(0));
        }

        return rows.ToArray();
    }

    private sealed class SelectTreeReader(IEnrolledTreeReader inner, Func<RootEnumerationRecord?> inject) : IEnrolledTreeReader
    {
        public IEnrolledTreeCursor Open(IndexRoot root, RootExclusionSnapshot exclusions, int maximumDepth, RootEnumerationMode mode) =>
            inject() is { } record ? new TestReader(i => i == 0 ? record : null).Open(root, exclusions, maximumDepth, mode)
                : inner.Open(root, exclusions, maximumDepth, mode);
    }

    private sealed class DepthLimitedTreeReader(IEnrolledTreeReader inner) : IEnrolledTreeReader
    {
        public IEnrolledTreeCursor Open(IndexRoot root, RootExclusionSnapshot exclusions, int maximumDepth, RootEnumerationMode mode) =>
            inner.Open(root, exclusions, Math.Min(1, maximumDepth), mode);
    }

    private sealed class RuntimeHost : IAsyncDisposable
    {
        private readonly TaskCompletionSource<SqliteConnectionFactory> _storage = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<IServiceHealthQueries> _health = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Action> _wakeDispatcher = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<RootReconciliationObservation> _events = Channel.CreateUnbounded<RootReconciliationObservation>();
        private readonly CancellationTokenSource _stop = new();
        private readonly StartupOutput _output;
        private readonly StringWriter _error = new(CultureInfo.InvariantCulture);
        private readonly Task<int> _run;
        private readonly TestClock _clock;

        internal RuntimeHost(string data, TestClock clock, WorkerWatchHooks? watching = null,
            Func<IEnrolledTreeReader, IEnrolledTreeReader>? decorateReader = null,
            Func<ScanRun, CancellationToken, Task>? beforeWalk = null, WorkerPathJobHooks? pathJobs = null,
            Action<RootReconciliationObservation>? observe = null)
        {
            _clock = clock;
            _output = new(() => _started.TrySetResult());
            _run = RunForegroundAsync(data, _output, _error, _stop.Token, new(IndexingClock: clock,
                BeforeMigration: (factory, _) => { _storage.SetResult(factory); return Task.CompletedTask; },
                CaptureHealthQueries: _health.SetResult, Watching: watching, DecorateReader: decorateReader, PathJobs: pathJobs,
                Reconciliation: new(BeforeWalk: beforeWalk, Observe: observation =>
                {
                    observe?.Invoke(observation);
                    _events.Writer.TryWrite(observation);
                },
                    CaptureWake: _wakeDispatcher.SetResult)));
        }

        internal Task Started => _started.Task;
        internal Task<SqliteConnectionFactory> Storage => _storage.Task;
        internal Task<IServiceHealthQueries> Health => _health.Task;

        internal async Task<RootReconciliationObservation> NextAsync(RootReconciliationEvent kind, long? rootId = null)
        {
            using CancellationTokenSource deadline = new(TestTimeout);
            while (true)
            {
                Task<RootReconciliationObservation> next = _events.Reader.ReadAsync(deadline.Token).AsTask();
                if (await Task.WhenAny(_run, next).WaitAsync(deadline.Token) == _run && !next.IsCompleted)
                {
                    throw new InvalidOperationException($"The fixture stopped before {kind}: {await _run}: {_error}");
                }

                RootReconciliationObservation observation = await next;
                if (observation.Event == kind && (!rootId.HasValue || observation.RootId == rootId))
                {
                    return observation;
                }
            }
        }

        internal async Task<RootReconciliationObservation> AdvanceAndReadAsync(
            TimeSpan amount, RootReconciliationEvent kind, long? rootId = null)
        {
            Action wake = await _wakeDispatcher.Task.WaitAsync(TestTimeout);
            _clock.Advance(amount);
            wake();
            return await NextAsync(kind, rootId);
        }

        internal async Task StopAsync()
        {
            await _stop.CancelAsync();
            Assert.Equal(0, await _run.WaitAsync(TestTimeout));
            Assert.Empty(_error.ToString());
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await StopAsync();
            }
            finally
            {
                _stop.Dispose();
                _output.Dispose();
                _error.Dispose();
            }
        }
    }
}
