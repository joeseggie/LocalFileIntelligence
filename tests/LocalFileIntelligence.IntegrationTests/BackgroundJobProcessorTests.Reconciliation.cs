using System.Threading.Channels;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using DatabaseFixture = LocalFileIntelligence.IntegrationTests.ScanAndJobRepositoryTests.DatabaseFixture;
using ScanRepositoryProbe = LocalFileIntelligence.IntegrationTests.ScanAndJobRepositoryTests.ScanRepositoryProbe;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class BackgroundJobProcessorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfiguredPeriodicCadenceUsesTheSameIntervalOnBothClocks(bool shorten)
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(Start);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        RootScanRunner runner = EmptyRunner(db, roots, scans, clock);
        await runner.RunAsync(1, ScanType.Initial, Wait);
        SettingsProbe settings = new() { Reading = new(LocalSettingsStatus.Current, new(120, Guid.NewGuid())) };
        RootReconciliationProcessor processor = new(roots, jobs, jobs, scans, runner, root => root.Id != 1,
            _ => null, clock, settings, [], _ => { }, () => { });
        Assert.False(await TurnAsync());
        if (!shorten)
        {
            clock.ShiftUtc(TimeSpan.FromMinutes(-10));
        }
        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.False(await TurnAsync());
        if (shorten)
        {
            settings.Reading = new(LocalSettingsStatus.Current, new(30, Guid.NewGuid()));
        }
        else
        {
            clock.Advance(TimeSpan.FromMinutes(89));
        }
        Assert.True(await TurnAsync());
        Assert.Equal(2, (await scans.GetLatestAsync(1))?.Generation);

        Task<bool> TurnAsync() => processor.TryRunTurnAsync(true, (_, _) => Task.FromResult<VerifiedRootProbe>(default),
            (_, _) => { }, default);
    }

    [Theory]
    [InlineData(-10)]
    [InlineData(10)]
    public async Task AnUnscannedRootKeepsBothCadenceAnchorsAcrossSettingsRecovery(int utcShiftMinutes)
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(Start);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        SettingsProbe settings = new() { Reading = new(LocalSettingsStatus.Current, new(90, Guid.NewGuid())) };
        RootReconciliationProcessor processor = new(roots, jobs, jobs, scans, EmptyRunner(db, roots, scans, clock),
            root => root.Id != 1, _ => null, clock, settings, [], _ => { }, () => { });
        Assert.False(await TurnAsync());
        clock.Advance(TimeSpan.FromMinutes(20));
        settings.Reading = new(LocalSettingsStatus.Unavailable);
        Assert.False(await TurnAsync());
        clock.ShiftUtc(TimeSpan.FromMinutes(utcShiftMinutes));
        clock.Advance(TimeSpan.FromMinutes(10));
        settings.Reading = new(LocalSettingsStatus.Current, new(60, Guid.NewGuid()));
        Assert.False(await TurnAsync());

        TimeSpan remaining = TimeSpan.FromMinutes(30 - Math.Max(0, utcShiftMinutes));
        clock.Advance(remaining - TimeSpan.FromSeconds(1));
        Assert.False(await TurnAsync());
        Assert.Null(await scans.GetLatestAsync(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await TurnAsync());
        Assert.Equal(ScanStatus.Completed, (await scans.GetLatestAsync(1))?.Status);

        Task<bool> TurnAsync() => processor.TryRunTurnAsync(true, (_, _) => Task.FromResult<VerifiedRootProbe>(default),
            (_, _) => { }, default);
    }

    [Fact]
    public async Task CompletedRootKeepsElapsedDeadlineAcrossClockRollbackAndIntervalEdit()
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(Start);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        RootScanRunner runner = EmptyRunner(db, roots, scans, clock);
        await runner.RunAsync(1, ScanType.Initial, Wait);

        SettingsProbe settings = new() { Reading = new(LocalSettingsStatus.Current, new(90, Guid.NewGuid())) };
        RootReconciliationProcessor processor = new(roots, jobs, jobs, scans, runner, root => root.Id != 1,
            _ => null, clock, settings, [], _ => { }, () => { });
        Assert.False(await TurnAsync());
        clock.Advance(TimeSpan.FromMinutes(20));
        clock.ShiftUtc(TimeSpan.FromMinutes(-10));
        settings.Reading = new(LocalSettingsStatus.Current, new(60, Guid.NewGuid()));
        Assert.False(await TurnAsync());

        clock.Advance(TimeSpan.FromMinutes(39) + TimeSpan.FromSeconds(59));
        Assert.False(await TurnAsync());
        Assert.Equal(1, (await scans.GetLatestAsync(1))?.Generation);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await TurnAsync());
        Assert.Equal(2, (await scans.GetLatestAsync(1))?.Generation);

        Task<bool> TurnAsync() => processor.TryRunTurnAsync(true,
            (_, _) => Task.FromResult<VerifiedRootProbe>(default), (_, _) => { }, default);
    }

    [Fact]
    public async Task OverdueCompletedCadenceKeepsProjectedDeadlineAcrossIntervalIncreaseAndRollback()
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(Start);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        RootScanRunner runner = EmptyRunner(db, roots, scans, clock);
        await runner.RunAsync(1, ScanType.Initial, Wait);

        clock.Advance(TimeSpan.FromMinutes(40));
        Assert.Equal(ReconcileEnqueueOutcome.Queued, await jobs.TryEnqueueAsync(1, 1, clock.GetUtcNow(), default));
        RootMarker queuedMarker = Assert.IsType<RootMarker>(Assert.Single(await jobs.ReadRootWorkAsync([1], default)).Marker);
        await db.ExecuteAsync("UPDATE index_jobs SET next_attempt_at = $due WHERE id = $id;",
            ("$due", UtcTimestamp.Format(clock.GetUtcNow().AddHours(3))), ("$id", queuedMarker.Id));

        SettingsProbe settings = new() { Reading = new(LocalSettingsStatus.Current, new(30, Guid.NewGuid())) };
        RootReconciliationProcessor processor = new(roots, jobs, jobs, scans, runner, root => root.Id != 1,
            _ => null, clock, settings, [], _ => { }, () => { });
        Assert.False(await TurnAsync());
        settings.Reading = new(LocalSettingsStatus.Current, new(120, Guid.NewGuid()));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(await TurnAsync());

        await jobs.CancelAsync(queuedMarker.Id, clock.GetUtcNow());
        clock.ShiftUtc(TimeSpan.FromMinutes(-30));
        Assert.False(await TurnAsync());
        clock.Advance(TimeSpan.FromMinutes(78) + TimeSpan.FromSeconds(59));
        Assert.False(await TurnAsync());
        Assert.Equal(1, (await scans.GetLatestAsync(1))?.Generation);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await TurnAsync());
        Assert.Equal(2, (await scans.GetLatestAsync(1))?.Generation);

        Task<bool> TurnAsync() => processor.TryRunTurnAsync(true,
            (_, _) => Task.FromResult<VerifiedRootProbe>(default), (_, _) => { }, default);
    }

    [Theory]
    [InlineData(LocalSettingsStatus.Busy)]
    [InlineData(LocalSettingsStatus.Unavailable)]
    public async Task MalformedSettingsDoNotReuseTheLastValidFrequency(LocalSettingsStatus transient)
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(Start);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        RootScanRunner runner = EmptyRunner(db, roots, scans, clock);
        await runner.RunAsync(1, ScanType.Initial, Wait);
        LocalIndexSettings healthy = new(60, Guid.NewGuid());
        SettingsProbe settings = new() { Reading = new(transient) };
        List<LocalSettingsStatus> notices = [];
        RootReconciliationProcessor processor = new(roots, jobs, jobs, scans, runner, root => root.Id != 1,
            _ => null, clock, settings, [], _ => { }, () => { }, observeSettingsFault: notices.Add);
        Assert.False(await TurnAsync());
        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.False(await TurnAsync());
        settings.Reading = new(LocalSettingsStatus.Current, healthy);
        Assert.False(await TurnAsync());
        settings.Reading = new(transient);
        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.True(await TurnAsync());

        settings.Reading = new(LocalSettingsStatus.Malformed);
        clock.Advance(TimeSpan.FromMinutes(60));
        Assert.False(await TurnAsync());
        Assert.False(await TurnAsync());
        Assert.Single(notices, static notice => notice == LocalSettingsStatus.Malformed);
        settings.Reading = new(transient);
        Assert.False(await TurnAsync());
        settings.Reading = new(LocalSettingsStatus.Current, healthy);
        Assert.True(await TurnAsync());

        Task<bool> TurnAsync() => processor.TryRunTurnAsync(true, (_, _) => Task.FromResult<VerifiedRootProbe>(default),
            (_, _) => { }, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedPolicyCatchesUpOnEligibilityWithoutWaitingForTheInterval(bool pausedEdit)
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(Start);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        RootScanRunner runner = EmptyRunner(db, roots, scans, clock);
        await runner.RunAsync(1, ScanType.Initial, Wait);
        var held = Assert.IsType<IndexRoot>(await roots.UpdateStateAsync(1, pausedEdit, IndexRootStatus.Paused, Start));
        if (pausedEdit)
        {
            await PipeAuthorizationFixture.SeedCredentialAsync(db.Factory, IpcEndpoint.Control);
            IpcCredential credential = Assert.IsType<IpcCredential>(await new SqliteIpcAuthorizationReader(db.Factory)
                .FindCredentialAsync(PipeAuthorizationFixture.ControlProfile, default));
            Assert.Equal(OwnerPolicyStatus.Deferred, (await roots.ReplaceOwnerPolicyAsync(held,
                new([new("Cache", true)]), false, credential, Start, _ => false, default)).Status);
        }
        var resumed = Assert.IsType<IndexRoot>(await roots.UpdateStateAsync(1, true, IndexRootStatus.Ready, Start));
        Assert.Null(Assert.Single(await jobs.ReadRootWorkAsync([1], default)).Marker);
        RootReconciliationProcessor processor = new(roots, jobs, jobs, scans, runner, root => root.Id != 1,
            _ => null, clock, new SqliteLocalSettingsRepository(db.Factory), [], _ => { }, () => { });
        Assert.True(await processor.TryRunTurnAsync(true, async (_, token) =>
        {
            RootMarker marker = Assert.IsType<RootMarker>(Assert.Single(await jobs.ReadRootWorkAsync([1], token)).Marker);
            Assert.Equal(resumed.PolicyRevision, marker.PolicyRevision);
            Assert.Equal(ReconcileEnqueueOutcome.Queued, await jobs.TryEnqueueAsync(1, resumed.PolicyRevision, Start, token));
            Assert.Equal(marker.Id, Assert.Single(await jobs.ReadRootWorkAsync([1], token)).Marker?.Id);
            return default;
        }, (_, _) => { }, default));
        Assert.Equal(2, (await scans.GetLatestAsync(1))?.Generation);
    }

    [Fact]
    public async Task DeferredExclusionEditCatchesUpLegacyScanWithoutPolicyEvenWhenIntervalChanges()
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(Start);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        RootScanRunner runner = EmptyRunner(db, roots, scans, clock);
        await runner.RunAsync(1, ScanType.Initial, Wait);

        SettingsProbe settings = new() { Reading = new(LocalSettingsStatus.Current, new(30, Guid.NewGuid())) };
        RootReconciliationProcessor processor = new(roots, jobs, jobs, scans, runner, root => root.Id != 1,
            _ => null, clock, settings, [], _ => { }, () => { });
        Assert.False(await TurnAsync());

        // Model a completed pre-0007 scan: it has a finish time, but no policy or verified-end proof.
        await db.ExecuteAsync(
            "UPDATE scan_runs SET expected_policy_revision = NULL, correlation_id = NULL, verified_end = 0 WHERE root_id = 1;");
        IndexRoot held = Assert.IsType<IndexRoot>(
            await roots.UpdateStateAsync(1, enabled: true, IndexRootStatus.Paused, Start));
        await PipeAuthorizationFixture.SeedCredentialAsync(db.Factory, IpcEndpoint.Control);
        IpcCredential credential = Assert.IsType<IpcCredential>(await new SqliteIpcAuthorizationReader(db.Factory)
            .FindCredentialAsync(PipeAuthorizationFixture.ControlProfile, default));
        var edit = await roots.ReplaceOwnerPolicyAsync(held,
            new([new("Cache", true)]), false, credential, Start, _ => false, default);
        Assert.Equal(OwnerPolicyStatus.Deferred, edit.Status);
        IndexRoot resumed = Assert.IsType<IndexRoot>(
            await roots.UpdateStateAsync(1, enabled: true, IndexRootStatus.Ready, Start));

        Assert.Equal(ReconcileEnqueueOutcome.Queued,
            await jobs.TryEnqueueAsync(1, resumed.PolicyRevision, clock.GetUtcNow(), default));
        RootMarker queuedMarker = Assert.IsType<RootMarker>(Assert.Single(await jobs.ReadRootWorkAsync([1], default)).Marker);
        await db.ExecuteAsync("UPDATE index_jobs SET next_attempt_at = $due WHERE id = $id;",
            ("$due", UtcTimestamp.Format(clock.GetUtcNow().AddHours(3))), ("$id", queuedMarker.Id));
        Assert.False(await TurnAsync());

        settings.Reading = new(LocalSettingsStatus.Current, new(120, Guid.NewGuid()));
        Assert.False(await TurnAsync());
        await jobs.CancelAsync(queuedMarker.Id, clock.GetUtcNow());
        Assert.True(await TurnAsync());
        ScanRunSnapshot caughtUp = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(2, caughtUp.Generation);
        Assert.Equal(resumed.PolicyRevision, caughtUp.ExpectedPolicyRevision);

        Task<bool> TurnAsync() => processor.TryRunTurnAsync(true,
            (_, _) => Task.FromResult<VerifiedRootProbe>(default), (_, _) => { }, default);
    }

    private sealed class SettingsProbe : ILocalSettingsReader
    {
        internal LocalSettingsRead Reading { get; set; }

        public Task<LocalSettingsRead> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Reading);
    }

    [Fact]
    public async Task RootTurnGivesPathsABoundedWindowEvenWhenAnotherRootIsDue()
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(Start);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        RootScanRunner runner = EmptyRunner(db, roots, scans, clock);
        ScanRun prior = await scans.StartAsync(2, ScanType.Initial, Start.AddMinutes(-31));
        await scans.FinishAsync(prior, ScanTerminalReason.Interrupted, Start.AddMinutes(-30));
        await jobs.TryEnqueueAsync(1, 1, Start, default);
        string[] keys = Enumerable.Range(0, 32).Select(i => $"FILE-{i:D2}.TXT").ToArray();
        Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(1, 1, keys, Start, default));
        Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(2, 1, ["FIRST.TXT", "LAST.TXT"], Start, default));
        Channel<string> order = Channel.CreateUnbounded<string>();
        RootReconciliationProcessor rootJobs = new(roots, jobs, jobs, scans, runner, _ => false, _ => null,
            clock, new SqliteLocalSettingsRepository(db.Factory), [],
            observation =>
            {
                if (observation.Event == RootReconciliationEvent.Result)
                {
                    order.Writer.TryWrite($"root-{observation.RootId}");
                }
            }, () => { }, async (run, token) =>
            {
                if (run.RootId == 1)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        Assert.Equal(ReconcileEnqueueOutcome.Queued, await jobs.TryEnqueueAsync(1, 1, clock.GetUtcNow(), token));
                    }
                }
            });
        TestReader reader = new()
        {
            Lookup = (root, key, _) => new VerifiedPathLookup.Opened(new TestFile(File(root, key))),
        };
        BackgroundJobProcessor process = new(jobs, roots, reader, _ => false, new HashSet<long>(), _ => null,
            _ => order.Writer.TryWrite("path"), clock, rootJobs);
        using CancellationTokenSource stop = new(TimeSpan.FromMinutes(2));
        Task running = process.RunAsync(stop.Token);
        try
        {
            Assert.Equal("root-1", await NextAsync());
            for (int i = 0; i < 32; i++)
            {
                Assert.Equal("path", await NextAsync());
            }

            Assert.Equal("root-2", await NextAsync());
            Assert.Equal("path", await NextAsync());
            RootReconciliationState current = Assert.Single(await jobs.ReadRootWorkAsync([1], default));
            Assert.NotNull(current.Marker);
            Assert.Equal(Start.AddSeconds(30), current.Pacing.Until);
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await running;
            }
            catch (OperationCanceledException error) when (error.CancellationToken == stop.Token)
            {
            }
        }

        async Task<string> NextAsync() => await order.Reader.ReadAsync(stop.Token).AsTask().WaitAsync(Wait + Wait, stop.Token);
    }

    [Fact]
    public async Task PeriodicDeadlineIsBasedOnFinishAndDoesNotMoveBackWithUtc()
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(Start);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        RootScanRunner runner = EmptyRunner(db, roots, scans, clock);
        ScanRun prior = await scans.StartAsync(1, ScanType.Initial, Start.AddMinutes(-35));
        await scans.FinishAsync(prior, ScanTerminalReason.Interrupted, Start.AddMinutes(-1));
        List<RootReconciliationObservation> observations = [];
        RootReconciliationProcessor processor = new(roots, jobs, jobs, scans, runner, root => root.Id == 2,
            _ => null, clock, new SqliteLocalSettingsRepository(db.Factory), [], observations.Add, () => { });
        Assert.False(await TurnAsync());
        Assert.Null(Assert.Single(await jobs.ReadRootWorkAsync([1], default)).Marker);
        clock.ShiftUtc(TimeSpan.FromHours(-1));
        clock.Advance(TimeSpan.FromMinutes(28));
        Assert.False(await TurnAsync());
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await TurnAsync());
        RootReconciliationObservation completed = Assert.Single(observations, item => item.Event == RootReconciliationEvent.Result);
        Assert.Equal(ScanStatus.Completed, completed.Status);
        Assert.Equal(prior.Generation + 1, (await scans.GetLatestAsync(1))?.Generation);
        Assert.False(await TurnAsync());

        Task<bool> TurnAsync() => processor.TryRunTurnAsync(false, (_, _) => Task.FromResult<VerifiedRootProbe>(default),
            (_, _) => { }, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANewDenialAfterUtcRollbackStillPacesPeriodicAndWatcherDemand(bool preflight)
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(Start);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        bool denied = false;
        RootTreeEnumeratorTests.TestReader tree = new(i => denied && i == 0
            ? new RootEnumerationRecord.Fatal(RootEnumerationFailure.RootAccessDenied) : null);
        RootScanRunner runner = new(scans, new(new(roots, tree, clock), new SqliteFileEntryRepository(db.Factory), clock), clock);
        Assert.Equal(ScanStatus.Completed, (await EmptyRunner(db, roots, scans, clock).RunAsync(1, ScanType.Initial, Wait)).Finish.Status);
        List<RootReconciliationObservation> observations = [];
        RootReconciliationProcessor processor = new(roots, jobs, jobs, scans, runner, root => root.Id == 2,
            _ => null, clock, new SqliteLocalSettingsRepository(db.Factory), [], observations.Add, () => { });
        int probes = 0;
        Assert.False(await TurnAsync());

        clock.ShiftUtc(TimeSpan.FromHours(-1));
        clock.Advance(TimeSpan.FromMinutes(30));
        denied = true;
        Assert.True(await TurnAsync());
        RootReconciliationObservation failure = Assert.Single(observations, item => item.Outcome is not null);
        Assert.Equal(preflight
            ? new RootMarkerOutcome(RootMarkerDisposition.Failed, ProbeFailure: RootProbeFailure.AccessDenied)
            : new RootMarkerOutcome(RootMarkerDisposition.Failed, ScanTerminalReason.RootAccessDenied), failure.Outcome);
        Assert.Equal(Start, (await roots.GetByIdAsync(1))?.LastScanAt);
        DateTimeOffset until = clock.GetUtcNow().AddMinutes(30);
        Assert.Equal(until, Assert.Single(await jobs.ReadRootWorkAsync([1], default)).Pacing.Until);

        // A preflight denial leaves the periodic scan overdue; it may queue, not probe again.
        Assert.False(await TurnAsync());
        Assert.Equal(ReconcileEnqueueOutcome.Queued, await jobs.TryEnqueueAsync(1, 1, clock.GetUtcNow(), default));
        RootMarker waiting = Assert.IsType<RootMarker>(Assert.Single(await jobs.ReadRootWorkAsync([1], default)).Marker);
        Assert.Null(await jobs.TryStartRootScanAsync(waiting, expedite: true, default));
        clock.Advance(until - clock.GetUtcNow() - TimeSpan.FromMilliseconds(1));
        Assert.False(await TurnAsync(signalled: true));
        Assert.Equal(waiting, Assert.Single(await jobs.ReadRootWorkAsync([1], default)).Marker);
        Assert.Equal(1, probes);

        denied = false;
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(await TurnAsync());
        Assert.Equal(2, probes);
        ScanRunSnapshot final = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(preflight ? 2 : 3, final.Generation);
        Assert.True(final.VerifiedEnd);

        Task<bool> TurnAsync(bool signalled = false) => processor.TryRunTurnAsync(signalled, (_, _) =>
        {
            probes++;
            return Task.FromResult(new VerifiedRootProbe(preflight && denied ? PathJobOutcome.RootAccessDenied : null));
        }, (_, _) => { }, default);
    }

    [Theory]
    [InlineData("clock", RootReconciliationIssue.ClockRegression)]
    [InlineData("timeout", RootReconciliationIssue.FinishDeadline)]
    [InlineData("write", RootReconciliationIssue.WriteFailed)]
    public async Task UncommittedRuntimeFinishHoldsOnlyItsRoot(string failure, RootReconciliationIssue issue)
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(Start);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        TaskCompletionSource finishing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool blockRecovery = true;
        bool failWalk = failure != "clock";
        ScanRepositoryProbe probe = new(scans)
        {
            Finish = async (_, _, _, _, token, _) =>
            {
                if (failure == "timeout")
                {
                    finishing.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }

                throw new ScanRunWriteException(new Microsoft.Data.Sqlite.SqliteException("synthetic constraint", 19));
            },
            TryRecover = (id, now, token) => blockRecovery && failure != "clock" && id == 1
                ? throw new ScanRunWriteException(new Microsoft.Data.Sqlite.SqliteException("synthetic constraint", 19))
                : scans.TryRecoverInterruptedAsync(id, now, token),
        };
        RootTreeEnumeratorTests.TestReader reader = new(i => failWalk && i == 0
            ? new RootEnumerationRecord.Fatal(RootEnumerationFailure.RootAccessDenied) : null);
        RootScanRunner runner = new(probe,
            new(new(roots, reader, clock), new SqliteFileEntryRepository(db.Factory), clock), clock);
        List<RootReconciliationObservation> observations = [];
        RootReconciliationProcessor processor = new(roots, jobs, jobs, probe, runner, _ => false, _ => null,
            clock, new SqliteLocalSettingsRepository(db.Factory), [], observations.Add, () => { }, (run, _) =>
            {
                if (failure == "clock" && run.RootId == 1 && run.Generation == 1)
                {
                    clock.ShiftUtc(TimeSpan.FromMinutes(-1));
                }

                return Task.CompletedTask;
            });
        await jobs.TryEnqueueAsync(1, 1, Start, default);
        Task<bool> first = TurnAsync();
        if (failure == "timeout")
        {
            await finishing.Task.WaitAsync(Wait);
            clock.Advance(TimeSpan.FromSeconds(5));
        }

        Assert.True(await first.WaitAsync(Wait));
        Assert.True(processor.IsRecoveryHeld(1));
        ScanRunSnapshot interrupted = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(ScanStatus.Running, interrupted.Status);
        Assert.Contains(observations, item => item.Event == RootReconciliationEvent.Uncommitted
            && item.Issue == issue && item.CorrelationId == interrupted.CorrelationId);

        failWalk = false;
        await jobs.TryEnqueueAsync(2, 1, clock.GetUtcNow(), default);
        Assert.True(await TurnAsync());
        Assert.True(processor.IsRecoveryHeld(1));
        Assert.Equal(ScanStatus.Completed, (await scans.GetLatestAsync(2))?.Status);
        await roots.UpdateStateAsync(2, enabled: false, IndexRootStatus.Paused, clock.GetUtcNow());
        blockRecovery = false;
        if (failure == "clock")
        {
            clock.ShiftUtc(TimeSpan.FromMinutes(1));
        }

        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.False(await TurnAsync());
        Assert.False(processor.IsRecoveryHeld(1));
        ScanRunSnapshot recovered = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(interrupted.Id, recovered.Id);
        Assert.Equal(ScanTerminalReason.Interrupted, recovered.Reason);
        Assert.False(recovered.VerifiedEnd);
        RootReconciliationState waiting = Assert.Single(await jobs.ReadRootWorkAsync([1], default));
        RootMarker catchUp = Assert.IsType<RootMarker>(waiting.Marker);
        Assert.Equal(0, catchUp.Attempts);
        DateTimeOffset until = Assert.IsType<DateTimeOffset>(waiting.Pacing.Until);
        Assert.Equal(recovered.CompletedAt?.AddMinutes(30), until);
        clock.Advance(until - clock.GetUtcNow() - TimeSpan.FromMilliseconds(1));
        Assert.False(await TurnAsync());
        Assert.Equal(recovered.Id, (await scans.GetLatestAsync(1))?.Id);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(await TurnAsync());
        ScanRunSnapshot completed = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(interrupted.Generation + 1, completed.Generation);
        Assert.True(completed.VerifiedEnd);

        Task<bool> TurnAsync() => processor.TryRunTurnAsync(true, (_, _) => Task.FromResult<VerifiedRootProbe>(default),
            (_, _) => { }, default);
    }

    [Fact]
    public async Task PolicySupersessionCanRunImmediatelyButAnOverlappingRootIsNeverProbed()
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(Start);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        RootScanRunner runner = EmptyRunner(db, roots, scans, clock);
        List<RootReconciliationObservation> results = [];
        RootReconciliationProcessor processor = new(roots, jobs, jobs, scans, runner, root => root.Id == 2,
            _ => null, clock, new SqliteLocalSettingsRepository(db.Factory), [], observation =>
            {
                if (observation.Event == RootReconciliationEvent.Result)
                {
                    results.Add(observation);
                }
            }, () => { }, async (run, token) =>
            {
                if (run.ExpectedPolicyRevision == 1)
                {
                    var current = await roots.ReplaceExclusionsAsync(run.RootId, 1, [new("skip", true)], Start, token);
                    Assert.Equal(ReconcileEnqueueOutcome.Queued, await jobs.TryEnqueueAsync(run.RootId, current.PolicyRevision, Start, token));
                }
            });
        // The overlapping root would otherwise win by due time.
        await jobs.TryEnqueueAsync(2, 1, Start.AddSeconds(-1), default);
        await jobs.TryEnqueueAsync(1, 1, Start, default);

        Assert.True(await TurnAsync());
        Assert.Equal(RootMarkerDisposition.Superseded, Assert.Single(results).Outcome?.Disposition);
        Assert.True(await TurnAsync());
        Assert.Equal(RootMarkerDisposition.Completed, results[^1].Outcome?.Disposition);
        Assert.Equal(2, (await scans.GetLatestAsync(1))?.ExpectedPolicyRevision);
        Assert.Null(await scans.GetLatestAsync(2));
        Assert.Equal(0, Assert.Single(await jobs.ReadRootWorkAsync([2], default)).Marker?.Attempts);

        Task<bool> TurnAsync() => processor.TryRunTurnAsync(true, (root, _) =>
        {
            Assert.Equal(1, root.Id);
            return Task.FromResult<VerifiedRootProbe>(default);
        }, (_, _) => { }, default);
    }

    [Theory]
    [InlineData(5, RootMarkerDisposition.RetryScheduled)]
    [InlineData(19, RootMarkerDisposition.Failed)]
    public async Task OnlyConfirmedScanContextContentionSchedulesARetry(int errorCode, RootMarkerDisposition disposition)
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(Start);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        TestScanRepository entries = new(
            (_, _) => throw new ScanContextReadException(new SqliteException("synthetic context error", errorCode)),
            (_, _, _) => throw new InvalidOperationException("The walk must stop at the context check."));
        RootScanRunner runner = new(scans, new(new(roots, new RootTreeEnumeratorTests.TestReader(_ => null), clock), entries, clock), clock);
        List<RootReconciliationObservation> observed = [];
        RootReconciliationProcessor processor = new(roots, jobs, jobs, scans, runner, _ => false,
            error => error is SqliteException { SqliteErrorCode: 5 } ? PathJobOutcome.StorageBusy : null,
            clock, new SqliteLocalSettingsRepository(db.Factory), [], observed.Add, () => { });
        await jobs.TryEnqueueAsync(1, 1, Start, default);
        Assert.True(await processor.TryRunTurnAsync(false, (_, _) => Task.FromResult<VerifiedRootProbe>(default), (_, _) => { }, default));
        Assert.Equal(disposition, Assert.Single(observed, item => item.Event == RootReconciliationEvent.Result).Outcome?.Disposition);
        Assert.Equal(ScanTerminalReason.ScanContextReadFailed, (await scans.GetLatestAsync(1))?.Reason);
        RootReconciliationState state = Assert.Single(await jobs.ReadRootWorkAsync([1], default));
        if (disposition == RootMarkerDisposition.RetryScheduled)
        {
            RootMarker retry = Assert.IsType<RootMarker>(state.Marker);
            Assert.Equal(1, retry.Attempts);
            Assert.Equal(Start.AddSeconds(30), retry.DueAt);
        }
        else
        {
            Assert.Null(state.Marker);
            Assert.Equal(Start.AddMinutes(30), state.Pacing.Until);
        }
    }

    private static RootScanRunner EmptyRunner(DatabaseFixture db, SqliteIndexRootRepository roots, SqliteScanRunRepository scans,
        TimeProvider clock) => new(scans,
        new(new(roots, new RootTreeEnumeratorTests.TestReader(_ => null), clock), new SqliteFileEntryRepository(db.Factory), clock), clock);
}
