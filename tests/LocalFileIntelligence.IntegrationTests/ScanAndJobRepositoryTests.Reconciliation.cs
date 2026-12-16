using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class ScanAndJobRepositoryTests
{
    [Theory]
    [InlineData(false, "paused", true, IndexRootStatus.Paused, true, false)]
    [InlineData(false, "error", true, IndexRootStatus.Pending, true, true)]
    [InlineData(true, "paused", false, IndexRootStatus.Paused, true, false)]
    [InlineData(true, "scanning", false, IndexRootStatus.Pending, true, false)]
    [InlineData(true, "offline", false, IndexRootStatus.Pending, true, false)]
    [InlineData(true, "ready", true, IndexRootStatus.Ready, false, false)]
    [InlineData(false, "paused", false, IndexRootStatus.Paused, false, false)]
    public async Task OwnerEnablementUsesCurrentStateAndQueuesOnlyOnTransitionToEnabledPending(
        bool wasEnabled, string before, bool enabled, IndexRootStatus expected, bool changed, bool queued)
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        await db.ExecuteAsync("UPDATE index_roots SET enabled = $enabled, status = $status WHERE id = 1;",
            ("$enabled", wasEnabled), ("$status", before));
        SqliteIndexRootRepository roots = new(db.Factory);
        IndexRoot initial = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1));
        IpcCredential credential = await SeedOwnerAsync(db);
        TestClock clock = new(StartTime);
        SqliteRootManagement controls = new(db.Factory, clock, TimeProvider.System);
        int commits = 0;
        RootMutationResult result = await controls.ApplyAsync(credential, new RootMutation.SetEnabled(1, enabled,
            enabled && !wasEnabled ? initial : null), () => TimeSpan.FromSeconds(2), static value => value,
            () => commits++, static _ => { }, default);
        Assert.Null(result.Rejection);
        IndexRoot root = Assert.IsType<IndexRoot>(result.Root);
        Assert.Equal(expected, root.Status);
        Assert.Equal(enabled, root.Enabled);
        Assert.Equal(changed, result.Changed);
        Assert.Equal(changed ? 1 : 0, commits);
        Assert.Equal(initial.PolicyRevision + commits, root.PolicyRevision);
        Assert.Equal(initial.IndexRevision + commits, root.IndexRevision);
        Assert.Equal(root, await roots.GetByIdAsync(1));
        Assert.Equal(queued ? 1 : 0, await db.ScalarAsync(
            "SELECT count(*) FROM index_jobs WHERE status = 'queued' AND expected_policy_revision = $id;", root.PolicyRevision));
    }

    [Theory]
    [InlineData(RootMarkerDisposition.CoverageOnly)]
    [InlineData(RootMarkerDisposition.Failed)]
    public async Task OwnerReindexQueuesAndCoalescesWithoutExpeditingTheCurrentPolicyRetryFloor(RootMarkerDisposition disposition)
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        IpcCredential credential = await SeedOwnerAsync(db);
        TestClock clock = new(StartTime);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteScanRunRepository scans = new(db.Factory);
        await jobs.TryEnqueueAsync(1, 1, StartTime, default);
        RootMarker first = await PendingRootAsync(jobs);
        ScanRun? active = null;
        if (disposition == RootMarkerDisposition.CoverageOnly)
        {
            active = Assert.IsType<ScanRun>(await jobs.TryStartRootScanAsync(first, false, default));
            await scans.FinishAsync(active, ScanTerminalReason.CoverageGaps, StartTime);
        }

        Assert.True(await jobs.RecordRootOutcomeAsync(first, active, false, disposition == RootMarkerDisposition.CoverageOnly
            ? new(disposition, ScanTerminalReason.CoverageGaps) : new(disposition, ProbeFailure: RootProbeFailure.Unverified), default));
        IndexRoot root = Assert.IsType<IndexRoot>(await new SqliteIndexRootRepository(db.Factory).GetByIdAsync(1));
        SqliteRootManagement controls = new(db.Factory, clock, TimeProvider.System);
        Assert.True((await ReindexAsync()).Changed);
        RootMutationResult duplicate = await ReindexAsync();
        Assert.Null(duplicate.Rejection);
        Assert.False(duplicate.Changed);
        Assert.Equal(root, duplicate.Root);
        RootMarker queued = await PendingRootAsync(jobs);
        Assert.NotEqual(first.Id, queued.Id);
        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Null(await jobs.TryStartRootScanAsync(queued, false, default));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.NotNull(await jobs.TryStartRootScanAsync(queued, false, default));

        Task<RootMutationResult> ReindexAsync() => controls.ApplyAsync(credential, new RootMutation.Reindex(1, root),
            () => TimeSpan.FromSeconds(2), static value => value, static () => { }, static _ => { }, default);
    }

    private static async Task<IpcCredential> SeedOwnerAsync(DatabaseFixture db)
    {
        await PipeAuthorizationFixture.SeedCredentialAsync(db.Factory, IpcEndpoint.Control);
        return Assert.IsType<IpcCredential>(await new SqliteIpcAuthorizationReader(db.Factory)
            .FindCredentialAsync(PipeAuthorizationFixture.ControlProfile, default));
    }

    [Theory]
    [InlineData(RootBindingLossKind.Missing, false)]
    [InlineData(RootBindingLossKind.Replaced, false)]
    [InlineData(RootBindingLossKind.Missing, true)]
    public async Task BindingLossFinishRetryRequiresTheFence(RootBindingLossKind kind, bool keepRejectingFence)
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(db.Factory);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteFileEntryRepository files = new(db.Factory);
        await db.ExecuteAsync(
            """
            CREATE TRIGGER lfi_test_fail_cache_fence BEFORE UPDATE OF cache_state ON index_roots
            WHEN NEW.cache_state = 'pending'
            BEGIN
                SELECT RAISE(ABORT, 'synthetic fence write failure');
            END;
            """);

        int attempts = 0;
        ScanRepositoryProbe probe = new(scans)
        {
            Finish = async (run, reason, time, gaps, token, evidence) =>
            {
                attempts++;
                try
                {
                    return await scans.FinishAsync(run, reason, time, gaps, token, evidence);
                }
                catch (ScanRunWriteException) when (attempts == 1 && !keepRejectingFence)
                {
                    await db.ExecuteAsync("DROP TRIGGER lfi_test_fail_cache_fence;");
                    throw;
                }
            },
        };
        bool missing = kind == RootBindingLossKind.Missing;
        TestReader reader = new(_ => new RootEnumerationRecord.Fatal(
            missing ? RootEnumerationFailure.RootMissing : RootEnumerationFailure.RootReplaced));
        TestClock clock = new(StartTime);
        RootTreeEnumerator tree = new(roots, reader, clock, (root, _) =>
            new(missing ? PathJobOutcome.RootUnavailable : PathJobOutcome.RootUnverified, new(root, kind)));
        RootScanRunner runner = new(probe, new(tree, files, clock), clock);

        if (keepRejectingFence)
        {
            await Assert.ThrowsAsync<ScanRunWriteException>(RunAsync);
            Assert.Equal(ScanStatus.Running, (await scans.GetLatestAsync(1))?.Status);
            Assert.Equal(IndexRootStatus.Scanning, (await roots.GetByIdAsync(1))?.Status);
        }
        else
        {
            RootScanResult result = await RunAsync();
            Assert.NotNull(result.WriteFailure);
            Assert.Equal(new ScanFinishResult(ScanStatus.Failed,
                missing ? ScanTerminalReason.RootMissing : ScanTerminalReason.RootReplaced), result.Finish);
            Assert.Equal(RootCacheState.Pending, (await roots.GetByIdAsync(1))?.CacheState);
            Assert.Empty(await files.ListChildrenAsync(1, "", null, 10));
        }

        Assert.Equal(2, attempts);

        Task<RootScanResult> RunAsync() => runner.RunAsync(1, ScanType.Reconciliation, TestTimeout);
    }

    [Fact]
    public async Task RejectedCacheFenceFailsAndRollsBackScanFinish()
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(db.Factory);
        SqliteIndexRootRepository roots = new(db.Factory);
        ScanRun run = await scans.StartAsync(1, ScanType.Reconciliation, StartTime);
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1));
        await db.ExecuteAsync(
            """
            CREATE TRIGGER lfi_test_reject_cache_fence BEFORE UPDATE OF cache_state ON index_roots
            WHEN NEW.cache_state = 'pending'
            BEGIN
                SELECT RAISE(IGNORE);
            END;
            """);

        await Assert.ThrowsAsync<InvalidOperationException>(() => scans.FinishAsync(
            run, ScanTerminalReason.RootMissing, StartTime.AddSeconds(1),
            evidence: new ScanFinishEvidence.BindingLoss(new(root, RootBindingLossKind.Missing))));
        Assert.Equal(ScanStatus.Running, (await scans.GetLatestAsync(1))?.Status);
        Assert.Equal(root, await roots.GetByIdAsync(1));
    }

    [Fact]
    public async Task BindingLossFencesBeforeBoundedDrainAndKeepsMarkerAttemptsAcrossRestart()
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(StartTime);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, clock);
        SqliteFileEntryRepository files = new(db.Factory);
        const string seen = "observed.txt", unseen = "retained.txt";
        FileEntry observed = await files.UpsertAsync(1, Observation(seen, 0));
        FileEntry retained = await files.UpsertAsync(1, Observation(unseen, 0));
        FileEntry other = await files.UpsertAsync(2, Observation(unseen, 0));
        await db.SeedContentAsync(observed.Id, "stalerootterm");
        await db.SeedContentAsync(retained.Id, "stalerootterm");
        await db.SeedContentAsync(other.Id, "isolatedrootterm");
        await db.ExecuteAsync(
            """
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i < 128)
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension,
                entry_type, created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status, sha256)
            SELECT 1, 'cached' || i, 'CACHED' || i, '', 'cached' || i, '', 'file', $time, $time, $time,
                'pending', 'pending', lower(hex(zeroblob(32))) FROM n;
            """, ("$time", UtcTimestamp.Format(StartTime)));
        await jobs.TryEnqueueAsync(1, 1, clock.GetUtcNow(), default);
        RootMarker marker = await PendingRootAsync(jobs);
        await jobs.TryEnqueuePathsAsync(1, 1, ["OBSERVED.TXT"], clock.GetUtcNow(), default);
        PathRecheckLease lease = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        PathRecheckContext context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(lease, default));
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1));
        RootMarkerOutcome result = new(RootMarkerDisposition.RetryScheduled, ProbeFailure: RootProbeFailure.Unavailable,
            BindingLoss: new(root, RootBindingLossKind.Missing));
        using CancellationTokenSource stop = new();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => jobs.RecordRootOutcomeAsync(marker, null, false, result, stop.Token));
        Assert.False(await jobs.RecordRootOutcomeAsync(marker, null, false,
            result with { BindingLoss = new(root with { ScanGeneration = root.ScanGeneration + 1 }, RootBindingLossKind.Missing) }, default));
        Assert.Equal(marker, await PendingRootAsync(jobs));
        Assert.Equal(2, await db.FtsMatchesAsync("stalerootterm"));

        await jobs.EnqueueAsync(FileJobRequest(observed.Revision) with { FileId = observed.Id });
        Assert.True(await jobs.RecordRootOutcomeAsync(marker, null, false, result, default));
        Assert.Equal(RootCacheState.Pending, (await roots.GetByIdAsync(1))?.CacheState);
        Assert.Equal("cancelled", await db.ScalarTextAsync(JobStatus, lease.Id));
        Assert.Null(await jobs.ClaimNextAsync("synthetic-worker", clock.GetUtcNow(), TimeSpan.FromMinutes(1)));
        Assert.Equal(new(PathJobOutcome.LeaseLost, PathJobDisposition.NotSettled),
            await jobs.SettlePathAsync(lease, context, new(PathJobOutcome.HashVerified, Sample(), PathDigest), default));
        Assert.Equal(PathBatchOutcome.RootQueued, await jobs.TryEnqueuePathsAsync(1, 1, ["RETAINED.TXT"], clock.GetUtcNow(), default));
        Assert.Empty(await files.ListChildrenAsync(1, "", null, 10));
        Assert.Equal(new RootInventory.NotCounted(InventoryOmission.CacheFenced),
            (await new SqliteIndexStatusReader(db.Factory).ReadAsync(clock.GetUtcNow(), default))[0].Inventory);
        Assert.Equal(2, await db.FtsMatchesAsync("stalerootterm"));
        Assert.Empty(await jobs.ReadRootWorkAsync([1], default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SqliteScanRunRepository(db.Factory).StartAsync(1, ScanType.Reconciliation, clock.GetUtcNow()));
        object[][] plan = await db.ReadRowsAsync("EXPLAIN QUERY PLAN " + SqliteRootCache.Candidates, ("$root", 1));
        Assert.Contains(plan, row => row[3] is string detail && detail.Contains("entries_with_cached_data", StringComparison.Ordinal));
        Assert.Equal(new RootCacheDrainResult(1, false), await files.DrainRootCacheAsync(0, default));
        Assert.Equal(2, await db.ScalarAsync("SELECT count(*) FROM file_entries WHERE root_id = 1 AND sha256 IS NOT NULL;"));
        Assert.Equal(0, await db.FtsMatchesAsync("stalerootterm"));

        await db.ReopenAsync();
        roots = new(db.Factory);
        jobs = new(db.Factory, clock);
        files = new(db.Factory);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Empty(await jobs.ReadRootWorkAsync([1], default));
        Assert.Equal(1, await db.ScalarAsync("SELECT attempts FROM index_jobs WHERE id = $id;", marker.Id));
        Assert.Equal(new RootCacheDrainResult(1, true), await files.DrainRootCacheAsync(0, default));
        Assert.Null(await files.DrainRootCacheAsync(1, default));
        Assert.Equal(RootCacheState.Invalidated, (await roots.GetByIdAsync(1))?.CacheState);
        Assert.Equal(1, await db.FtsMatchesAsync("isolatedrootterm"));

        RootMarker retry = await PendingRootAsync(jobs);
        Assert.Equal(marker.Id, retry.Id);
        Assert.Equal(1, retry.Attempts);
        SqliteScanRunRepository scans = new(db.Factory);
        ScanRun run = Assert.IsType<ScanRun>(await jobs.TryStartRootScanAsync(retry, false, default));
        TestReader limited = new(i => i switch
        {
            0 => Verified(root, seen),
            1 => new RootEnumerationRecord.Gap(RootEnumerationGap.DepthLimit),
            _ => null,
        });
        Assert.Equal(new ScanFinishResult(ScanStatus.Incomplete, ScanTerminalReason.CoverageGaps),
            (await CreateRunner(db.Factory, limited, clock: clock).RunStartedAsync(run, TestTimeout, null, default)).Finish);
        Assert.Equal(1, limited.Rechecks);
        Assert.False((await scans.GetLatestAsync(1))?.VerifiedEnd);
        Assert.Equal(RootCacheState.Current, (await roots.GetByIdAsync(1))?.CacheState);
        Assert.Equal(run.Generation, await db.ScalarAsync("SELECT visible_generation_floor FROM index_roots WHERE id = 1;"));
        Assert.Equal(observed.Id, Assert.Single(await files.ListChildrenAsync(1, "", null, 10)).Id);
        Assert.Equal(new RootInventory.Counted(new(1, 0, 0, 0), default),
            (await new SqliteIndexStatusReader(db.Factory).ReadAsync(clock.GetUtcNow(), default))[0].Inventory);
        FileEntry hidden = Assert.IsType<FileEntry>(await files.GetByIdAsync(1, retained.Id));
        Assert.False(hidden.IsDeleted);
        Assert.Null(hidden.Sha256);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            jobs.EnqueueAsync(FileJobRequest(hidden.Revision) with { FileId = hidden.Id }));

        await jobs.TryEnqueuePathsAsync(1, 1, ["RETAINED.TXT"], clock.GetUtcNow(), default);
        lease = Assert.IsType<PathRecheckLease>(await Claim(jobs));
        context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(lease, default));
        VerifiedPathObservation positive = Sample() with { File = Sample().File with { RelativePath = unseen } };
        Assert.Equal(new(PathJobOutcome.HashVerified, PathJobDisposition.Completed),
            await jobs.SettlePathAsync(lease, context, new(PathJobOutcome.HashVerified, positive, PathDigest), default));
        Assert.Contains(await files.ListChildrenAsync(1, "", null, 10), entry => entry.Id == retained.Id);
        await FtsAssertions.AssertFtsIntegrityAsync(db.Factory);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AdminChangesDoNotReopenCacheAndRemovalDoesNotWaitForDrain(bool toggle)
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteFileEntryRepository files = new(db.Factory);
        SqliteIndexJobRepository jobs = new(db.Factory, new TestClock(StartTime));
        FileEntry target = await files.UpsertAsync(1, Observation("target.txt", 0));
        FileEntry control = await files.UpsertAsync(2, Observation("control.txt", 0));
        await db.SeedContentAsync(target.Id, "targetterm");
        await db.SeedContentAsync(control.Id, "controlterm");
        await jobs.TryEnqueueAsync(1, 1, StartTime, default);
        RootMarker marker = await PendingRootAsync(jobs);
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1));
        Assert.True(await jobs.RecordRootOutcomeAsync(marker, null, false,
            new(RootMarkerDisposition.Failed, ProbeFailure: RootProbeFailure.Unverified,
                BindingLoss: new(root, RootBindingLossKind.Replaced)), default));

        if (toggle)
        {
            Assert.Equal(RootCacheState.Pending, (await roots.UpdateStateAsync(1, true, IndexRootStatus.Paused, StartTime))?.CacheState);
            Assert.Equal(RootCacheState.Pending, (await roots.UpdateStateAsync(1, false, IndexRootStatus.Paused, StartTime))?.CacheState);
            Assert.Equal(RootCacheState.Pending, (await roots.UpdateStateAsync(1, true, IndexRootStatus.Ready, StartTime))?.CacheState);
            Assert.Empty(await files.ListChildrenAsync(1, "", null, 10));
        }
        else
        {
            Assert.Equal(1, await db.FtsMatchesAsync("targetterm"));
        }

        Assert.True(await roots.RemoveAsync(1));
        Assert.Null(await files.GetByIdAsync(1, target.Id));
        Assert.Null(await files.DrainRootCacheAsync(0, default));
        Assert.Equal(0, await db.FtsMatchesAsync("targetterm"));
        Assert.Equal(1, await db.FtsMatchesAsync("controlterm"));
        await FtsAssertions.AssertFtsIntegrityAsync(db.Factory);
    }

    [Theory]
    [InlineData(RootEnumerationGap.ChildDenied, null, false, ScanTerminalReason.CoverageGaps)]
    [InlineData(RootEnumerationGap.DepthLimit, RootEnumerationFailure.RootReplaced, false, ScanTerminalReason.RootReplaced)]
    [InlineData(RootEnumerationGap.DepthLimit, null, true, ScanTerminalReason.Cancelled)]
    public async Task UnprovedRecoveryEndDoesNotExposePreFenceEntries(RootEnumerationGap gap, RootEnumerationFailure? endFailure,
        bool cancel, ScanTerminalReason reason)
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        TestClock clock = new(StartTime);
        SqliteIndexRootRepository roots = new(db.Factory);
        SqliteFileEntryRepository files = new(db.Factory);
        FileEntry old = await files.UpsertAsync(1, Observation("retained.txt", 0));
        await db.ExecuteAsync("UPDATE index_roots SET cache_state = 'invalidated', cache_fence_generation = 0 WHERE id = 1;");
        using CancellationTokenSource stop = new();
        TestReader cursor = new(i => i == 0 ? new RootEnumerationRecord.Gap(gap) : null)
        {
            EndRecheck = () =>
            {
                if (cancel)
                {
                    stop.Cancel();
                }

                return endFailure;
            },
        };
        RootScanResult failed = await CreateRunner(db.Factory, cursor, clock: clock)
            .RunAsync(1, ScanType.Reconciliation, TestTimeout, cancellationToken: stop.Token);
        Assert.Equal(reason, failed.Finish.Reason);
        Assert.Equal(RootCacheState.Invalidated, (await roots.GetByIdAsync(1))?.CacheState);
        Assert.Empty(await files.ListChildrenAsync(1, "", null, 10));
        Assert.Equal(old, await files.GetByIdAsync(1, old.Id));
    }

    [Fact]
    public async Task RootMarkerAndScanStartCommitTogetherAndLeaveRoomForADurableSuccessor()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        TestClock clock = new(StartTime);
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        SqliteScanRunRepository scans = new(fixture.Factory);
        await jobs.TryEnqueueAsync(1, 1, StartTime, default);
        RootMarker marker = await PendingRootAsync(jobs);
        Assert.Null(await jobs.ClaimNextAsync(Worker, StartTime, JobLease));
        await fixture.ExecuteAsync(
            """
            CREATE TRIGGER fail_scan_start BEFORE INSERT ON scan_runs
            BEGIN SELECT RAISE(ABORT, 'synthetic'); END;
            """);
        await Assert.ThrowsAsync<SqliteException>(() => jobs.TryStartRootScanAsync(marker, false, default));
        Assert.Equal(marker, await PendingRootAsync(jobs));
        Assert.Null(await scans.GetLatestAsync(1));
        await fixture.ExecuteAsync("DROP TRIGGER fail_scan_start;");

        ScanRun run = Assert.IsType<ScanRun>(Assert.Single((await Task.WhenAll(
            jobs.TryStartRootScanAsync(marker, false, default), jobs.TryStartRootScanAsync(marker, false, default)))
            .OfType<ScanRun>()));
        Assert.Equal("completed", await fixture.ScalarTextAsync(JobStatus, marker.Id));
        Assert.Equal(ScanType.Initial, (await scans.GetLatestAsync(1))?.Type);
        Assert.Equal(ReconcileEnqueueOutcome.Queued, await jobs.TryEnqueueAsync(1, 1, StartTime, default));
        Assert.True(Assert.Single(await jobs.ReadRootWorkAsync([1], default)).Blocked);

        IndexRoot root = await new SqliteIndexRootRepository(fixture.Factory).ReplaceExclusionsAsync(
            1, 1, [new("skip", true)], StartTime);
        await jobs.TryEnqueueAsync(1, root.PolicyRevision, StartTime, default);
        Assert.Equal(new ScanFinishResult(ScanStatus.Incomplete, ScanTerminalReason.ScanContextStale),
            (await CreateRunner(fixture.Factory, new TestReader(_ => null)).RunStartedAsync(
                run, TestTimeout, null, default)).Finish);
        RootMarker successor = await PendingRootAsync(jobs);
        Assert.NotEqual(marker.Id, successor.Id);
        Assert.Equal(root.PolicyRevision, successor.PolicyRevision);
        Assert.False(await jobs.RecordRootOutcomeAsync(marker, run, false,
            new(RootMarkerDisposition.RetryScheduled, ScanTerminalReason.VolumeUnavailable), default));
        Assert.Equal(successor, await PendingRootAsync(jobs));
        Assert.NotNull(await jobs.TryStartRootScanAsync(successor, false, default));
    }

    [Fact]
    public async Task ReconciliationRetriesCarryAttemptsAndTerminalFloorSurvivesReopen()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        TestClock clock = new(StartTime);
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        SqliteScanRunRepository scans = new(fixture.Factory);
        await jobs.TryEnqueueAsync(1, 1, clock.GetUtcNow(), default);
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            RootMarker marker = await PendingRootAsync(jobs);
            Assert.Equal(attempt - 1, marker.Attempts);
            ScanRun run = Assert.IsType<ScanRun>(await jobs.TryStartRootScanAsync(marker, false, default));
            await jobs.TryEnqueueAsync(1, 1, clock.GetUtcNow(), default);
            await scans.FinishAsync(run, ScanTerminalReason.VolumeUnavailable, clock.GetUtcNow());
            Assert.True(await jobs.RecordRootOutcomeAsync(marker, run, false, new(
                attempt < 3 ? RootMarkerDisposition.RetryScheduled : RootMarkerDisposition.Failed,
                ScanTerminalReason.VolumeUnavailable), default));
            if (attempt < 3)
            {
                RootMarker retry = await PendingRootAsync(jobs);
                Assert.Equal(clock.GetUtcNow().AddSeconds(30 * attempt), retry.DueAt);
                Assert.Null(await jobs.TryStartRootScanAsync(retry, true, default));
                clock.Advance(TimeSpan.FromSeconds(30 * attempt));
            }
        }

        await fixture.ReopenAsync();
        jobs = new(fixture.Factory, clock);
        scans = new(fixture.Factory);
        RootReconciliationState state = Assert.Single(await jobs.ReadRootWorkAsync([1], default));
        Assert.Equal(clock.GetUtcNow().AddMinutes(30), state.Pacing.UnavailableUntil);
        RootMarker waiting = Assert.IsType<RootMarker>(state.Marker);
        Assert.Equal(0, waiting.Attempts);
        Assert.Null(await jobs.TryStartRootScanAsync(waiting, false, default));
        ScanRun verified = Assert.IsType<ScanRun>(await jobs.TryStartRootScanAsync(waiting, true, default));
        Assert.Equal(ScanStatus.Completed, (await CreateRunner(fixture.Factory, new TestReader(_ => null), clock: clock)
            .RunStartedAsync(verified, TestTimeout, null, default)).Finish.Status);
        Assert.True(await jobs.RecordRootOutcomeAsync(waiting, verified, true, new(RootMarkerDisposition.Completed), default));
        await jobs.TryEnqueueAsync(1, 1, clock.GetUtcNow(), default);
        state = Assert.Single(await jobs.ReadRootWorkAsync([1], default));
        Assert.Null(state.Pacing.UnavailableUntil);
        Assert.Equal(clock.GetUtcNow().AddSeconds(30), state.Pacing.Until);
    }

    [Fact]
    public async Task VerifiedStartupRetiresExpiredPacingBeforeItCanReappearAfterUtcRollback()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        TestClock clock = new(StartTime);
        SqliteIndexJobRepository jobs = new(fixture.Factory, clock);
        await jobs.TryEnqueueAsync(1, 1, StartTime, default);
        RootMarker failed = await PendingRootAsync(jobs);
        Assert.True(await jobs.RecordRootOutcomeAsync(failed, null, false,
            new(RootMarkerDisposition.Failed, ProbeFailure: RootProbeFailure.AccessDenied), default));
        clock.Advance(TimeSpan.FromMinutes(31));

        var result = await CreateRunner(fixture.Factory, new TestReader(_ => null), clock: clock)
            .RunAsync(1, ScanType.Initial, TestTimeout);
        Assert.Equal(ScanStatus.Completed, result.Finish.Status);
        await jobs.ResetRootPacingAsync(result.Run, default);
        clock.ShiftUtc(TimeSpan.FromMinutes(-2));
        await jobs.TryEnqueueAsync(1, 1, clock.GetUtcNow(), default);

        RootMarker demand = await PendingRootAsync(jobs);
        Assert.NotNull(await jobs.TryStartRootScanAsync(demand, false, default));
    }

    [Fact]
    public async Task SchedulingAndPacingRetirementSeekWorkWithoutScanningJobHistory()
    {
        await using DatabaseFixture db = await DatabaseFixture.CreateAsync();
        await using SqliteConnectionLease reader = await db.Factory.OpenReaderAsync();
        string[] work = await ExplainAsync(SqliteIndexJobRepository.RootWorkQuery);
        Assert.Contains(work, line => line.Contains("SEARCH", StringComparison.Ordinal)
            && line.Contains("jobs_active_dedupe", StringComparison.Ordinal)
            && line.Contains("dedupe_key=?", StringComparison.Ordinal));
        Assert.Contains(work, line => line.Contains("SEARCH scan_runs", StringComparison.Ordinal)
            && line.Contains("root_id=?", StringComparison.Ordinal));
        Assert.DoesNotContain(work, line => line.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase));
        string[] pacing = await ExplainAsync(SqliteIndexJobRepository.RootPacingQuery,
            ("$policy", 1), ("$now", UtcTimestamp.Format(StartTime)));
        Assert.Contains(pacing, line => line.Contains("SEARCH", StringComparison.Ordinal)
            && line.Contains("jobs_root_pacing (root_id=? AND expected_policy_revision=? AND next_attempt_at>?)",
                StringComparison.Ordinal));
        string[] reset = await ExplainAsync(SqliteIndexJobRepository.ResetRootPacingQuery,
            ("$policy", 1), ("$scan", 1), ("$generation", 1));
        Assert.Contains(reset, line => line.Contains("SEARCH", StringComparison.Ordinal)
            && line.Contains("jobs_root_pacing (root_id=? AND expected_policy_revision=?)", StringComparison.Ordinal));

        async Task<string[]> ExplainAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using SqliteCommand command = reader.Connection.CreateCommand();
            command.CommandText = "EXPLAIN QUERY PLAN " + sql;
            command.Parameters.AddWithValue("$root", 1);
            foreach ((string name, object value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            List<string> steps = [];
            await using SqliteDataReader rows = await command.ExecuteReaderAsync();
            while (await rows.ReadAsync())
            {
                steps.Add(rows.GetString(3));
            }

            return steps.ToArray();
        }
    }

    private static async Task<RootMarker> PendingRootAsync(SqliteIndexJobRepository jobs) =>
        Assert.IsType<RootMarker>(Assert.Single(await jobs.ReadRootWorkAsync([1], default)).Marker);

    private static async Task<long> SeedLegacyRootLeaseAsync(DatabaseFixture fixture, DateTimeOffset now)
    {
        await fixture.ExecuteAsync(
            """
            UPDATE index_jobs SET status = 'running', attempts = 1, started_at = $now,
                lease_owner = $owner, lease_until = $until
            WHERE root_id = 1 AND dedupe_key = 'root-reconcile' AND status = 'queued';
            """, ("$now", UtcTimestamp.Format(now)), ("$owner", Worker), ("$until", UtcTimestamp.Format(now + JobLease)));
        return await fixture.ScalarAsync("SELECT id FROM index_jobs WHERE root_id = 1 AND dedupe_key = 'root-reconcile';");
    }
}
