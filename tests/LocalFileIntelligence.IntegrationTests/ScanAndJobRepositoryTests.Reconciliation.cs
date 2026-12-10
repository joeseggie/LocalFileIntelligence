using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class ScanAndJobRepositoryTests
{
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
