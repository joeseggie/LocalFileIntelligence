using System.Diagnostics;
using System.Text.Json;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class SqliteIndexStatusReaderTests(ITestOutputHelper output) : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 2, 1, 0, 0, 0, 123, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private readonly string _directory = Directory.CreateDirectory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"lfi-status-{Guid.NewGuid():N}")).FullName;

    [Fact]
    public async Task InventoryAndJobsAreExactRedactedAndDerivedFromRootRows()
    {
        using SqliteConnectionFactory factory = await OpenAsync(6);
        await ExecuteAsync(factory,
            """
            UPDATE index_roots SET enabled = 0, status = 'paused' WHERE id = 3;
            UPDATE index_roots SET status = CASE id WHEN 2 THEN 'paused' WHEN 4 THEN 'offline'
                WHEN 5 THEN 'access_denied' WHEN 6 THEN 'error' ELSE status END;
            WITH sample(root, path, kind, state, deleted) AS (VALUES
                (1, 'sentinel-file.txt', 'file', 'pending', 0),
                (1, 'indexed.txt', 'file', 'indexed', 0),
                (1, 'failed.txt', 'file', 'failed', 0),
                (1, 'inaccessible.txt', 'file', 'inaccessible', 0),
                (1, 'pending-dir', 'directory', 'pending', 0),
                (1, 'indexed-dir', 'directory', 'indexed', 0),
                (1, 'failed-dir', 'directory', 'failed', 0),
                (1, 'unavailable-dir', 'directory', 'inaccessible', 0),
                (1, 'gone.txt', 'file', 'pending', 1),
                (1, 'marked.txt', 'file', 'excluded', 0),
                (1, 'filtered', 'directory', 'pending', 0),
                (1, 'filtered\child.txt', 'file', 'pending', 0),
                (2, 'retained.txt', 'file', 'pending', 0),
                (3, 'disabled.txt', 'file', 'pending', 0),
                (4, 'offline.txt', 'file', 'pending', 0),
                (5, 'denied.txt', 'file', 'pending', 0),
                (6, 'error.txt', 'file', 'pending', 0))
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension, entry_type,
                created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status, is_deleted, deleted_at, last_error)
            SELECT root, path, upper(path), '', path, '', kind, $stamp, $stamp, $stamp, 'pending', state, deleted,
                   CASE WHEN deleted = 1 THEN $stamp END, 'sentinel-entry-error' FROM sample;
            INSERT INTO excluded_paths (root_id, relative_path, path_key, recursive, created_at)
            VALUES (1, 'filtered', 'FILTERED', 1, $stamp);
            WITH sample(root, dedupe, state, until, detail) AS (VALUES
                (1, 'sentinel-dedupe-1', 'queued', NULL, NULL),
                (1, 'sentinel-dedupe-2', 'running', $stamp, NULL),
                (1, 'sentinel-dedupe-3', 'running', $future, NULL),
                (1, 'sentinel-dedupe-4', 'failed', NULL, 'lease_expired'),
                (1, 'sentinel-dedupe-5', 'failed', NULL, 'sentinel-job-error'),
                (2, 'sentinel-dedupe-6', 'completed', NULL, 'lease_expired'),
                (2, 'sentinel-dedupe-7', 'cancelled', NULL, NULL))
            INSERT INTO index_jobs (root_id, job_type, dedupe_key, status, created_at, next_attempt_at,
                started_at, lease_owner, lease_until, error_message, expected_policy_revision)
            SELECT root, 'reconcile', dedupe, state, $stamp, $future, CASE WHEN until IS NOT NULL THEN $stamp END,
                CASE WHEN until IS NOT NULL THEN 'sentinel-lease-owner' END, until, detail, 1 FROM sample;
            INSERT INTO scan_runs (root_id, generation, scan_type, status, started_at, completed_at, error_message, last_relative_path)
            VALUES (2, 1, 'manual', 'completed', $stamp, $stamp, 'sentinel-scan-error', 'sentinel-scan-path');
            """,
            ("$stamp", UtcTimestamp.Format(Now)), ("$future", UtcTimestamp.Format(Now.AddMilliseconds(1))));

        WorkerHealthQueries health = Ready(factory, new TestClock(Now.AddTicks(9_999)));
        IndexStatusResult.Success status = await SuccessAsync(health);
        Assert.Equal(6, status.Totals.RegisteredRoots);
        Assert.Equal(5, status.Totals.EnabledRoots);
        Assert.Equal(1, status.Totals.DisabledRoots);
        Assert.Equal(1, status.Totals.PausedRoots);
        Assert.Equal(2, status.Totals.CountedRoots);
        Assert.Equal(4, status.Totals.NotCountedRoots);
        Assert.Equal(new(new(2, 1, 1, 1), new(1, 1, 1, 1)), status.Totals.CountedInventory);
        Assert.Equal(new RootInventory.Counted(new(1, 1, 1, 1), new(1, 1, 1, 1)), status.Roots[0].Index.Inventory);
        Assert.Equal(new RootInventory.Counted(new(1, 0, 0, 0), default), status.Roots[1].Index.Inventory);
        Assert.Equal([InventoryOmission.Disabled, InventoryOmission.Offline, InventoryOmission.AccessDenied, InventoryOmission.Error],
            status.Roots.Skip(2).Select(row => Assert.IsType<RootInventory.NotCounted>(row.Index.Inventory).Reason));
        Assert.Equal(new long[] { 10, 20, 30, 40, 50, 60 }, status.Roots.Select(row => row.Index.IndexRevision));
        Assert.Equal(new(1, 2, 0, 2, 0, 1, 1), status.Roots[0].Index.Jobs);
        Assert.Equal(new(0, 0, 1, 0, 1, 0, 0), status.Roots[1].Index.Jobs);
        Assert.Equal(new(1, 2, 1, 2, 1, 1, 1), status.Totals.Jobs);
        Assert.Equal(1, status.Totals.Jobs.FailedOther);
        Assert.Equal(IndexHealth.Degraded, status.Health);
        Assert.Equal(ScanCoverage.Unknown, status.Roots[1].MetadataCoverage);
        Assert.Equal("legacy", status.Roots[1].Index.LatestScan?.ReasonCode);
        string rendered = JsonSerializer.Serialize(status) + status + string.Concat(status.Roots);
        Assert.DoesNotContain("sentinel", rendered, StringComparison.OrdinalIgnoreCase);

        DashboardStatusResult.Available dashboard = await DashboardAsync(health);
        Assert.Equal(status.EvaluatedAt, dashboard.EvaluatedAt);
        Assert.Equal(new DashboardStatusTotals(6, 5, 2, status.Totals.CountedInventory, new(1, 2, 1)), dashboard.Totals);
        Assert.Equal(5, dashboard.Totals.CountedInventory.Files.Total);
        Assert.Equal(4, dashboard.Totals.CountedInventory.Directories.Total);
        Assert.Equal(status.Roots.Select(row => row.Index.Inventory), dashboard.Roots.Select(row => row.Inventory));
        Assert.Equal(new DashboardActiveJobs(1, 2, 1), dashboard.Roots[0].Jobs);
        Assert.Equal(default, dashboard.Roots[1].Jobs);
        Assert.Equal(ScanCoverage.Unknown, dashboard.Roots[1].LatestScan?.Coverage);
        Assert.DoesNotContain("sentinel", JsonSerializer.Serialize(dashboard), StringComparison.OrdinalIgnoreCase);

        await using SqliteConnectionLease lease = await factory.OpenReaderAsync();
        await using SqliteCommand command = lease.Connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM index_jobs WHERE status = 'running' AND lease_owner = 'sentinel-lease-owner';";
        Assert.Equal(2L, await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task EmptyStoreHasZeroCountsButOverLimitStoreHasNoPayload()
    {
        using SqliteConnectionFactory factory = await OpenAsync();
        WorkerHealthQueries health = Ready(factory);
        IndexStatusResult.Success empty = await SuccessAsync(health);
        Assert.Equal(IndexHealth.Healthy, empty.Health);
        Assert.Empty(empty.Roots);
        Assert.Equal(new IndexStatusTotals(0, 0, 0, 0, 0, 0, new(default, default), default), empty.Totals);
        DashboardStatusResult.Available dashboard = await DashboardAsync(health);
        Assert.Empty(dashboard.Roots);
        Assert.Equal(new DashboardStatusTotals(0, 0, 0, new(default, default), default), dashboard.Totals);

        await AddRootsAsync(factory, 33);
        await AssertFailureAsync(health, IndexStatusErrors.ReadFailed);
        await AssertDashboardIssueAsync(health, DashboardStatusIssue.Unreadable);
    }

    [Theory]
    [InlineData(PathJobOutcome.HashBusy, 3)]
    [InlineData(PathJobOutcome.HashReadFailed, 1)]
    public async Task CommittedHashFailuresStayVisibleWithMetadataAndANonclaimableReservation(PathJobOutcome outcome, int finalAttempt)
    {
        const string leaf = "sentinel-unhashed.txt";
        TestClock clock = new(Now);
        TimeSpan leaseDuration = TimeSpan.FromMinutes(1);
        using (SqliteConnectionFactory seed = await OpenAsync(1))
        {
            SqliteIndexJobRepository jobs = new(seed, clock);
            await jobs.TryEnqueuePathsAsync(1, 1, [leaf.ToUpperInvariant()], Now, default);
            VerifiedPathObservation file = new(new(1, 1, leaf, IndexEntryType.File, 3, Now, Now, "synthetic-file", Now.ToFileTime()), []);
            for (int attempt = 1; attempt <= finalAttempt; attempt++)
            {
                PathRecheckLease lease = Assert.IsType<PathRecheckLease>(await jobs.ClaimPathAsync("test", leaseDuration, [], default));
                PathRecheckContext context = Assert.IsType<PathRecheckContext>(await jobs.ReadPathContextAsync(lease, default));
                PathJobSettlement result = await jobs.SettlePathAsync(lease, context, new(outcome, file), default);
                Assert.Equal(attempt == finalAttempt ? PathJobDisposition.Failed : PathJobDisposition.RetryScheduled, result.Disposition);
                if (attempt != finalAttempt)
                {
                    clock.Advance(TimeSpan.FromSeconds(60));
                }
            }
        }

        using SqliteConnectionFactory reopened = await OpenAsync();
        SqliteIndexJobRepository pathJobs = new(reopened, clock);
        WorkerHealthQueries health = Ready(reopened, clock);
        FileEntry entry = Assert.IsType<FileEntry>(await new SqliteFileEntryRepository(reopened).GetByPathAsync(1, leaf));
        Assert.Null(entry.Sha256);
        IndexStatusResult.Success status = await SuccessAsync(health);
        Assert.True(status.Lifecycle.IsReady);
        Assert.Equal(new(1, 0, 0, 1, 0, 0, 0), status.Totals.Jobs);
        Assert.Equal(1, status.Totals.Jobs.FailedOther);
        Assert.DoesNotContain("sentinel", JsonSerializer.Serialize(status), StringComparison.OrdinalIgnoreCase);
        Assert.Null(await pathJobs.ClaimPathAsync("test", leaseDuration, [], default));

        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Null(await pathJobs.ClaimPathAsync("test", leaseDuration, [], default));
        Assert.Equal(new(0, 0, 0, 1, 0, 0, 0), (await SuccessAsync(health)).Totals.Jobs);
    }

    [Theory]
    [InlineData("UPDATE index_roots SET status = 'READY' WHERE id = 1;")]
    [InlineData("UPDATE scan_runs SET status = '3' WHERE root_id = 1;")]
    [InlineData("UPDATE scan_runs SET scan_type = 'INITIAL' WHERE root_id = 1;")]
    [InlineData("UPDATE scan_runs SET status = 'completed', reason_code = NULL, verified_end = 2 WHERE root_id = 1;")]
    [InlineData("UPDATE scan_run_gaps SET reason_code = 'sentinel-gap';")]
    [InlineData("UPDATE file_entries SET entry_type = 'FILE' WHERE root_id = 1;")]
    [InlineData("UPDATE file_entries SET indexing_status = 'sentinel-entry' WHERE root_id = 1;")]
    [InlineData("UPDATE index_jobs SET status = 'RUNNING' WHERE root_id = 1;")]
    [InlineData("INSERT INTO excluded_paths (root_id, relative_path, path_key, recursive, created_at) VALUES (1, 'sentinel-filter', 'bad-key', 0, $stamp);")]
    public async Task CorruptProjectionFailsTheWholeSnapshot(string corrupt)
    {
        using SqliteConnectionFactory factory = await OpenAsync(2);
        await AddFilesAsync(factory, 1);
        SqliteScanRunRepository scans = new(factory);
        ScanRun run = await scans.StartAsync(1, ScanType.Initial, Now);
        await scans.FinishAsync(run, ScanTerminalReason.CoverageGaps, Now,
            new Dictionary<RootEnumerationGap, long> { [RootEnumerationGap.ReparseNotFollowed] = 1 });
        await new SqliteIndexJobRepository(factory).EnqueueAsync(new(1, null, IndexJobType.Reconcile, "synthetic", 0, Now, Now, null, 1));

        await ExecuteAsync(factory, "PRAGMA ignore_check_constraints=ON; " + corrupt, ("$stamp", UtcTimestamp.Format(Now)));
        InvalidDataException failure = await Assert.ThrowsAsync<InvalidDataException>(
            () => new SqliteIndexStatusReader(factory).ReadAsync(Now, CancellationToken.None));
        Assert.DoesNotContain("sentinel", failure.ToString(), StringComparison.OrdinalIgnoreCase);
        IndexStatusResult.Failure result = await AssertFailureAsync(Ready(factory), IndexStatusErrors.ReadFailed);
        Assert.DoesNotContain("sentinel", result.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("running")]
    public async Task NonLatestRunningRowsAreInvalidNotStranded(string latestStatus)
    {
        using SqliteConnectionFactory factory = await OpenAsync(1);
        await new SqliteScanRunRepository(factory).StartAsync(1, ScanType.Initial, Now);
        await ExecuteAsync(factory,
            """
            INSERT INTO scan_runs (root_id, generation, scan_type, status, started_at, completed_at)
            VALUES (1, 2, 'manual', $status, $stamp, CASE WHEN $status = 'completed' THEN $stamp END);
            """, ("$stamp", UtcTimestamp.Format(Now)), ("$status", latestStatus));
        await AssertFailureAsync(Ready(factory), IndexStatusErrors.ReadFailed);
        await AssertDashboardIssueAsync(Ready(factory), DashboardStatusIssue.Unreadable);
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("running")]
    public async Task DashboardCountsTheActiveJobLimitExactlyAndRejectsAnExtraRow(string status)
    {
        using SqliteConnectionFactory factory = await OpenAsync(1);
        int limit = PathRecheckLimits.MaximumActiveJobs;
        bool running = status == "running";
        string? lease = running ? UtcTimestamp.Format(Now.AddSeconds(1)) : null;
        const string insert =
            """
            WITH RECURSIVE seq(n) AS (VALUES ($first) UNION ALL SELECT n+1 FROM seq WHERE n < $last)
            INSERT INTO index_jobs (root_id, job_type, dedupe_key, status, created_at, next_attempt_at, started_at,
                lease_owner, lease_until, expected_policy_revision)
            SELECT 1, 'reconcile', 'synthetic-active-' || n, $status, $stamp, $stamp,
                CASE WHEN $lease IS NOT NULL THEN $stamp END,
                CASE WHEN $lease IS NOT NULL THEN 'synthetic-worker' END, $lease, 1 FROM seq;
            """;
        WorkerHealthQueries health = Ready(factory);
        await AddAsync(1, limit);
        DashboardStatusResult.Available snapshot = await DashboardAsync(health);
        DashboardActiveJobs expected = running ? new(0, limit, 0) : new(limit, 0, 0);
        Assert.Equal(expected, snapshot.Totals.Jobs);
        Assert.Equal(expected, Assert.Single(snapshot.Roots).Jobs);

        await AddAsync(limit + 1, limit + 1);
        await AssertDashboardIssueAsync(health, DashboardStatusIssue.Unreadable);

        Task AddAsync(int first, int last) => ExecuteAsync(factory, insert, ("$first", first), ("$last", last),
            ("$status", status), ("$stamp", UtcTimestamp.Format(Now)), ("$lease", (object?)lease ?? DBNull.Value));
    }

    [Fact]
    public async Task DashboardUsesActiveIndexesAndDoesNotValidateTerminalHistory()
    {
        using SqliteConnectionFactory factory = await OpenAsync(1);
        await AddTerminalHistoryAsync(factory, 500);
        await using (SqliteConnectionLease lease = await factory.OpenReaderAsync())
        {
            await AssertIndexedAsync(SqliteIndexStatusReader.RunningScansSql, "scan_runs_running", "scan_runs");
            await AssertIndexedAsync(SqliteIndexStatusReader.QueuedJobsSql, "jobs_ready", "index_jobs");
            await AssertIndexedAsync(SqliteIndexStatusReader.RunningJobsSql, "jobs_ready", "index_jobs");

            async Task AssertIndexedAsync(string sql, string index, string table)
            {
                await using SqliteCommand command = lease.Connection.CreateCommand();
                command.CommandText = "EXPLAIN QUERY PLAN " + sql;
                command.Parameters.AddWithValue("$limit", PathRecheckLimits.MaximumActiveJobs + 1);
                await using SqliteDataReader reader = await command.ExecuteReaderAsync();
                List<string> plan = [];
                while (await reader.ReadAsync())
                {
                    plan.Add(reader.GetString(3));
                }

                Assert.Contains(plan, step => step.Contains($"INDEX {index}", StringComparison.Ordinal));
                Assert.DoesNotContain(plan, step => step == $"SCAN {table}");
            }
        }

        await ExecuteAsync(factory,
            "PRAGMA ignore_check_constraints=ON; UPDATE index_jobs SET status = 'historical-invalid' WHERE id = 1;");
        WorkerHealthQueries health = Ready(factory);
        DashboardStatusResult.Available snapshot = await DashboardAsync(health);
        Assert.Equal(default, snapshot.Totals.Jobs);
        Assert.Equal(500, Assert.Single(snapshot.Roots).LatestScan?.Generation);
        await AssertFailureAsync(health, IndexStatusErrors.ReadFailed);
    }

    [Fact]
    public async Task DashboardRejectsAMalformedRunningLease()
    {
        using SqliteConnectionFactory factory = await OpenAsync(1);
        await ExecuteAsync(factory,
            """
            PRAGMA ignore_check_constraints=ON;
            INSERT INTO index_jobs (root_id, job_type, dedupe_key, status, created_at, next_attempt_at,
                started_at, lease_owner, lease_until, expected_policy_revision)
            VALUES (1, 'reconcile', 'synthetic-malformed-lease', 'running', $stamp, $stamp, $stamp, 'owner', 'invalid', 1);
            """, ("$stamp", UtcTimestamp.Format(Now)));
        await AssertDashboardIssueAsync(Ready(factory), DashboardStatusIssue.Unreadable);
    }

    [Fact]
    public async Task LatestRecoveredScanRetainsIts64BitProgressAndDegradation()
    {
        using SqliteConnectionFactory factory = await OpenAsync(1);
        SqliteScanRunRepository scans = new(factory);
        ScanRun first = await scans.StartAsync(1, ScanType.Initial, Now);
        await scans.FinishAsync(first, ScanTerminalReason.Cancelled, Now);
        ScanRun latest = await scans.StartAsync(1, ScanType.Manual, Now);
        await ExecuteAsync(factory,
            "UPDATE scan_runs SET files_discovered = $count, files_processed = $count WHERE id = $id;",
            ("$count", 4_000_000_000L), ("$id", latest.Id));
        Assert.True(await scans.RecoverInterruptedAsync(1, Now.AddSeconds(1)));

        RootIndexHealth result = Assert.Single((await SuccessAsync(Ready(factory))).Roots);
        ScanRunSnapshot scan = Assert.IsType<ScanRunSnapshot>(result.Index.LatestScan);
        Assert.Equal(latest.Id, scan.Id);
        Assert.Equal(new ScanProgress(4_000_000_000, 4_000_000_000, 0), scan.Progress);
        Assert.Equal(ScanTerminalReason.Interrupted, scan.Reason);
        Assert.Equal(ScanCoverage.Incomplete, result.MetadataCoverage);
        Assert.Equal(IndexHealth.Degraded, result.Health);
        Assert.Null(result.RunningScan);
    }

    [Theory]
    [InlineData(true, RunningScanState.Stranded, ScanCoverage.Incomplete, IndexHealth.Degraded)]
    [InlineData(false, RunningScanState.Observed, ScanCoverage.Unknown, IndexHealth.Unknown)]
    public async Task OnlyAMatchingUncommittedFinishReportsAttemptDetails(
        bool matching, RunningScanState running, ScanCoverage coverage, IndexHealth expectedHealth)
    {
        using SqliteConnectionFactory factory = await OpenAsync(1);
        ScanRun run = await new SqliteScanRunRepository(factory).StartAsync(1, ScanType.Initial, Now);
        WorkerHealthQueries health = Ready(factory, idle: false);
        health.RootAdded(run.RootId);
        health.RootObserved(run.RootId, new(RootStartupState.FinishUncommitted,
            matching ? run.CorrelationId : Guid.Empty, ScanTerminalReason.WriteFailed, HashCoverageComplete: true));

        IndexStatusResult.Success status = await SuccessAsync(health);
        Assert.Equal(ServicePhase.Indexing, status.Lifecycle.Phase);
        Assert.Equal(expectedHealth, status.Health);
        RootIndexHealth root = Assert.Single(status.Roots);
        Assert.Equal(expectedHealth, root.Health);
        Assert.Equal(running, root.RunningScan);
        Assert.Equal(coverage, root.MetadataCoverage);
        Assert.Equal<ScanTerminalReason?>(matching ? ScanTerminalReason.WriteFailed : null, root.UncommittedReason);
        Assert.Equal<bool?>(matching ? true : null, root.HashCoverageComplete);
    }

    [Fact]
    public async Task LateUnregisteredObservationsDoNotInvalidateStatusReads()
    {
        using SqliteConnectionFactory factory = await OpenAsync(1);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int checkpoints = 0;
        WorkerHealthQueries health = Ready(factory, checkpoint: async token =>
        {
            Interlocked.Increment(ref checkpoints);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        }, idle: false);
        health.RootAdded(1);

        Task<IndexStatusResult> reading = health.GetIndexStatusAsync();
        try
        {
            await entered.Task.WaitAsync(Wait);
            for (int id = 1; id <= IndexingConfiguration.MaximumSelectedFolders + 1; id++)
            {
                health.RootObserved(id, new(RootStartupState.Skipped));
            }
        }
        finally
        {
            release.TrySetResult();
            await reading.WaitAsync(Wait);
        }

        var inFlight = Assert.IsType<IndexStatusResult.Success>(await reading);
        Assert.Equal(1, Assert.Single(inFlight.Roots).Index.RootId);
        Assert.Equal(ServicePhase.Indexing, health.GetLifecycle().Phase);
        Assert.Equal(1, Volatile.Read(ref checkpoints));
    }

    [Fact]
    public async Task ReadPreservesPhaseAndSqliteSnapshotAcrossBatches()
    {
        using SqliteConnectionFactory factory = await OpenAsync(1);
        await AddFilesAsync(factory, 1026);
        await new SqliteScanRunRepository(factory).StartAsync(1, ScanType.Initial, Now);
        TaskCompletionSource between = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int checkpoints = 0;
        WorkerHealthQueries health = Ready(factory, checkpoint: async token =>
        {
            if (Interlocked.Increment(ref checkpoints) == 2)
            {
                between.SetResult();
                await resume.Task.WaitAsync(token);
            }
        }, idle: false);

        Task<IndexStatusResult> reading = health.GetIndexStatusAsync();
        try
        {
            await between.Task.WaitAsync(Wait);
            await ExecuteAsync(factory, "UPDATE file_entries SET indexing_status = 'failed' WHERE id > 1024;");
            health.PassCompleted();
        }
        finally
        {
            resume.SetResult();
        }

        IndexStatusResult.Success earlier = Assert.IsType<IndexStatusResult.Success>(await reading.WaitAsync(Wait));
        Assert.Equal(ServicePhase.Indexing, earlier.Lifecycle.Phase);
        RootIndexHealth previous = Assert.Single(earlier.Roots);
        Assert.Equal(RunningScanState.Observed, previous.RunningScan);
        Assert.Equal(IndexHealth.Unknown, previous.Health);
        Assert.Equal(new RootInventory.Counted(new(1026, 0, 0, 0), default), previous.Index.Inventory);
        Assert.Equal(2, checkpoints);

        RootIndexHealth idle = Assert.Single((await SuccessAsync(health)).Roots);
        Assert.Equal(RunningScanState.Stranded, idle.RunningScan);
        Assert.Equal(IndexHealth.Degraded, idle.Health);
        Assert.Equal(new RootInventory.Counted(new(1024, 0, 2, 0), default), idle.Index.Inventory);
    }

    [Theory]
    [InlineData(false, false, RunningScanState.Active)]
    [InlineData(false, true, RunningScanState.Active)]
    [InlineData(true, true, RunningScanState.Observed)]
    public async Task FinishingOrReplacingARuntimeScanDuringAReadDoesNotMakeItStranded(
        bool startDuringRead, bool startSuccessor, RunningScanState expected)
    {
        using SqliteConnectionFactory factory = await OpenAsync(1);
        await AddFilesAsync(factory, 1026);
        TestClock clock = new(Now);
        SqliteScanRunRepository scans = new(factory);
        SqliteIndexRootRepository roots = new(factory);
        RootScanRunner runner = new(scans, new(new(roots, new TestReader(_ => null), clock),
            new SqliteFileEntryRepository(factory), clock), clock);
        TaskCompletionSource opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource readSnapshot = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource captured = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int checkpoints = 0;
        WorkerHealthQueries health = Ready(factory, clock, async token =>
        {
            switch (Interlocked.Increment(ref checkpoints))
            {
                case 1 when startDuringRead:
                    opened.SetResult();
                    await readSnapshot.Task.WaitAsync(token);
                    break;
                case 2:
                    captured.SetResult();
                    await resume.Task.WaitAsync(token);
                    break;
            }
        });

        health.RootAdded(1);
        ScanRun? active = startDuringRead ? null : await StartRuntimeScanAsync();
        ScanRun? successor = null;
        Task<IndexStatusResult> reading = health.GetIndexStatusAsync();
        try
        {
            if (startDuringRead)
            {
                await opened.Task.WaitAsync(Wait);
                active = await StartRuntimeScanAsync();
                readSnapshot.SetResult();
            }

            await captured.Task.WaitAsync(Wait);
            ScanRun run = Assert.IsType<ScanRun>(active);
            RootScanResult completed = await runner.RunStartedAsync(run, Wait, TimeSpan.FromSeconds(1), default);
            Assert.Equal(ScanStatus.Completed, completed.Finish.Status);
            health.RuntimeObserved(new(RootReconciliationEvent.Result, 1, run.ExpectedPolicyRevision,
                run.CorrelationId, Status: completed.Finish.Status, HashCoverageComplete: completed.Collection.HashCoverageComplete));
            if (startSuccessor)
            {
                successor = await StartRuntimeScanAsync();
            }
        }
        finally
        {
            readSnapshot.TrySetResult();
            resume.SetResult();
        }

        RootIndexHealth earlier = Assert.Single(Assert.IsType<IndexStatusResult.Success>(await reading.WaitAsync(Wait)).Roots);
        Assert.Equal(active?.CorrelationId, earlier.Index.LatestScan?.CorrelationId);
        Assert.Equal(ScanStatus.Running, earlier.Index.LatestScan?.Status);
        Assert.Equal(expected, earlier.RunningScan);
        Assert.Equal(expected == RunningScanState.Active ? ScanCoverage.InProgress : ScanCoverage.Unknown, earlier.MetadataCoverage);
        Assert.Equal(expected == RunningScanState.Active ? IndexHealth.Healthy : IndexHealth.Unknown, earlier.Health);
        Assert.Null(earlier.HashCoverageComplete);

        RootIndexHealth fresh = Assert.Single((await SuccessAsync(health)).Roots);
        Assert.Equal((successor ?? active)?.CorrelationId, fresh.Index.LatestScan?.CorrelationId);
        Assert.Equal(startSuccessor ? RunningScanState.Active : null, fresh.RunningScan);
        Assert.Equal(startSuccessor ? ScanCoverage.InProgress : ScanCoverage.Verified, fresh.MetadataCoverage);
        if (!startSuccessor)
        {
            Assert.True(fresh.HashCoverageComplete);
        }

        async Task<ScanRun> StartRuntimeScanAsync()
        {
            ScanRun run = await scans.StartAsync(1, ScanType.Reconciliation, Now);
            health.RuntimeObserved(new(RootReconciliationEvent.Started, 1, run.ExpectedPolicyRevision, run.CorrelationId));
            return run;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DeadlineIncludesReaderAdmissionAndBatchWork(bool waitForReaderSlot, bool dashboard)
    {
        using SqliteConnectionFactory factory = await OpenAsync(1, maxReaders: 1);
        await AddFilesAsync(factory, 1026);
        await using SqliteConnectionLease? held = waitForReaderSlot ? await factory.OpenReaderAsync() : null;
        SignalingClock clock = new(Now);
        TaskCompletionSource between = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int checkpoints = 0;
        WorkerHealthQueries health = Ready(factory, clock, async token =>
        {
            if (Interlocked.Increment(ref checkpoints) == 2)
            {
                between.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        });

        Task reading = dashboard ? AssertDashboardIssueAsync(health, DashboardStatusIssue.Deadline)
            : AssertFailureAsync(health, IndexStatusErrors.Deadline);
        try
        {
            await (waitForReaderSlot ? clock.TimerCreated : between.Task).WaitAsync(Wait);
            clock.Advance(TimeSpan.FromSeconds(3));
            await reading.WaitAsync(Wait);
            Assert.Equal(waitForReaderSlot ? 0 : 2, checkpoints);
        }
        finally
        {
            clock.Advance(TimeSpan.FromSeconds(3));
            await reading.WaitAsync(Wait);
        }
    }

    [Fact]
    public async Task ExclusiveWalWriterReturnsBusyRatherThanEmptyCounts()
    {
        using SqliteConnectionFactory factory = await OpenAsync(1);
        await using SqliteConnection exclusive = new(new SqliteConnectionStringBuilder
        {
            DataSource = factory.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            DefaultTimeout = 1,
            Pooling = false,
        }.ToString());
        await exclusive.OpenAsync();
        await using SqliteCommand lockCommand = exclusive.CreateCommand();
        lockCommand.CommandText = "PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE; UPDATE index_roots SET index_revision = 99;";
        await lockCommand.ExecuteNonQueryAsync();
        await AssertFailureAsync(Ready(factory), IndexStatusErrors.Busy);
        await AssertDashboardIssueAsync(Ready(factory), DashboardStatusIssue.Busy);
        Assert.True(WorkerHealthQueries.IsBusy(new SqliteException("synthetic busy recovery", 261)));
        Assert.True(WorkerHealthQueries.IsBusy(new SqliteException("synthetic shared-cache lock", 262)));
        Assert.False(WorkerHealthQueries.IsBusy(new SqliteException("synthetic constraint", 19)));
    }

    [Fact]
    public async Task UnexpectedJournalModeReturnsReadFailedAndReleasesTheReaderSlot()
    {
        using SqliteConnectionFactory factory = await OpenAsync(1, maxReaders: 1);
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await using SqliteCommand command = writer.Connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=DELETE;";
            Assert.Equal("delete", await command.ExecuteScalarAsync());
        }

        WorkerHealthQueries health = Ready(factory);
        await AssertFailureAsync(health, IndexStatusErrors.ReadFailed);
        await AssertFailureAsync(health, IndexStatusErrors.ReadFailed);
    }

    [Fact]
    public void ScanClassificationsCoverEveryReasonAndGap()
    {
        Assert.Equal(
            [ScanTerminalReason.RootIneligible, ScanTerminalReason.RootNotFound, ScanTerminalReason.PolicyChanged,
                ScanTerminalReason.ScanContextStale, ScanTerminalReason.CoverageGaps],
            ReasonsWith(ScanReasonHealth.CoverageOnly));
        Assert.Equal([ScanTerminalReason.Cancelled], ReasonsWith(ScanReasonHealth.Cancelled));
        Assert.Equal([ScanTerminalReason.Legacy], ReasonsWith(ScanReasonHealth.Unknown));
        Assert.Equal(16, ReasonsWith(ScanReasonHealth.Degraded).Count());
        Assert.Equal(
            [RootEnumerationGap.DepthLimit, RootEnumerationGap.UnsupportedName, RootEnumerationGap.UnsupportedCaseSensitivity,
                RootEnumerationGap.UnsupportedEntryType, RootEnumerationGap.ReparseNotFollowed, RootEnumerationGap.PlaceholderSkipped],
            Enum.GetValues<RootEnumerationGap>().Where(gap => !ScanHealthClassifier.IsDegradingGap(gap)));
        Assert.Throws<InvalidDataException>(() => ScanHealthClassifier.ClassifyReason((ScanTerminalReason)999));
        Assert.Throws<InvalidDataException>(() => ScanHealthClassifier.IsDegradingGap((RootEnumerationGap)999));

        static IEnumerable<ScanTerminalReason> ReasonsWith(ScanReasonHealth expected) =>
            Enum.GetValues<ScanTerminalReason>().Where(reason => ScanHealthClassifier.ClassifyReason(reason) == expected);
    }

    [StatusPerformanceFact]
    public async Task MeasureIndexStatusOnSyntheticStore()
    {
        using SqliteConnectionFactory factory = await OpenAsync(1);
        await AddFilesAsync(factory, 100_000);
        await ExecuteAsync(factory,
            """
            INSERT INTO excluded_paths (root_id, relative_path, path_key, recursive, created_at)
            VALUES (1, 'entry-1', 'ENTRY-1', 0, $stamp), (1, 'folder', 'FOLDER', 1, $stamp);
            """,
            ("$stamp", UtcTimestamp.Format(Now)));
        WorkerHealthQueries health = Ready(factory, TimeProvider.System);
        await MeasureAsync("100,000 synthetic files", 0, null);

        const int historyRows = 100_000;
        await AddTerminalHistoryAsync(factory, historyRows);
        await MeasureAsync("100,000 files, 100,000 jobs, 100,000 scans", historyRows, historyRows);

        async Task MeasureAsync(string workload, long completedJobs, long? latestGeneration)
        {
            _ = await health.GetIndexStatusAsync().WaitAsync(Wait);
            Stopwatch timer = Stopwatch.StartNew();
            IndexStatusResult measured = await health.GetIndexStatusAsync().WaitAsync(Wait);
            timer.Stop();
            if (measured is IndexStatusResult.Success success)
            {
                Assert.Equal(99_999, success.Totals.CountedInventory.Files.Pending);
                Assert.Equal(new IndexJobCounts(0, 0, completedJobs, 0, 0, 0, 0), success.Totals.Jobs);
                Assert.Equal(latestGeneration, Assert.Single(success.Roots).Index.LatestScan?.Generation);
                output.WriteLine($"{workload}: {timer.Elapsed.TotalMilliseconds:F0} ms, exact counts.");
            }
            else
            {
                Assert.Equal(IndexStatusErrors.Deadline, Assert.IsType<IndexStatusResult.Failure>(measured).Code);
                output.WriteLine($"{workload}: {timer.Elapsed.TotalMilliseconds:F0} ms, explicit deadline.");
            }

            _ = await health.GetDashboardStatusAsync().WaitAsync(Wait);
            timer.Restart();
            DashboardStatusResult dashboard = await health.GetDashboardStatusAsync().WaitAsync(Wait);
            timer.Stop();
            if (dashboard is DashboardStatusResult.Available snapshot)
            {
                Assert.Equal(99_999, snapshot.Totals.CountedInventory.Files.Total);
                Assert.Equal(default, snapshot.Totals.Jobs);
                Assert.Equal(latestGeneration, Assert.Single(snapshot.Roots).LatestScan?.Generation);
                output.WriteLine($"Dashboard, {workload}: {timer.Elapsed.TotalMilliseconds:F0} ms, exact counts.");
            }
            else
            {
                Assert.Equal(DashboardStatusIssue.Deadline, Assert.IsType<DashboardStatusResult.Unavailable>(dashboard).Issue);
                output.WriteLine($"Dashboard, {workload}: {timer.Elapsed.TotalMilliseconds:F0} ms, explicit deadline.");
            }
        }
    }

    private static Task AddTerminalHistoryAsync(SqliteConnectionFactory factory, int historyRows) => ExecuteAsync(factory,
            """
            WITH RECURSIVE seq(n) AS (VALUES (1) UNION ALL SELECT n+1 FROM seq WHERE n < $count)
            INSERT INTO scan_runs (root_id, generation, scan_type, status, started_at, completed_at)
            SELECT 1, n, 'reconciliation', 'completed', $stamp, $stamp FROM seq;
            WITH RECURSIVE seq(n) AS (VALUES (1) UNION ALL SELECT n+1 FROM seq WHERE n < $count)
            INSERT INTO index_jobs (root_id, job_type, dedupe_key, status, created_at, next_attempt_at,
                started_at, completed_at, expected_policy_revision, attempts, error_message)
            SELECT 1, 'reconcile', 'root-reconcile', 'completed', $stamp, $stamp, $stamp, $stamp, 1, 1, 'reconcile_completed'
            FROM seq;
            """,
            ("$count", historyRows), ("$stamp", UtcTimestamp.Format(Now)));
    private static WorkerHealthQueries Ready(SqliteConnectionFactory factory, TimeProvider? clock = null,
        Func<CancellationToken, ValueTask>? checkpoint = null, bool idle = true)
    {
        WorkerHealthQueries health = new(clock ?? new TestClock(Now), TimeSpan.FromSeconds(3));
        health.BeginMigration();
        health.BeginRecovery(new(factory, checkpoint), CancellationToken.None);
        health.RecoveryCompleted();
        if (idle)
        {
            health.PassCompleted();
        }

        return health;
    }

    private static async Task<IndexStatusResult.Success> SuccessAsync(IServiceHealthQueries health) =>
        Assert.IsType<IndexStatusResult.Success>(await health.GetIndexStatusAsync().WaitAsync(Wait));

    private static async Task<DashboardStatusResult.Available> DashboardAsync(IServiceHealthQueries health) =>
        Assert.IsType<DashboardStatusResult.Available>(await health.GetDashboardStatusAsync().WaitAsync(Wait));

    private static async Task AssertDashboardIssueAsync(IServiceHealthQueries health, DashboardStatusIssue issue)
    {
        var failure = Assert.IsType<DashboardStatusResult.Unavailable>(await health.GetDashboardStatusAsync().WaitAsync(Wait));
        Assert.Equal(issue, failure.Issue);
        Assert.NotEqual(Guid.Empty, failure.CorrelationId);
    }

    private static async Task<IndexStatusResult.Failure> AssertFailureAsync(IServiceHealthQueries health, string code)
    {
        IndexStatusResult.Failure failure = Assert.IsType<IndexStatusResult.Failure>(await health.GetIndexStatusAsync().WaitAsync(Wait));
        Assert.Equal(code, failure.Code);
        Assert.NotEqual(Guid.Empty, failure.CorrelationId);
        Assert.True(failure.Lifecycle.IsReady);
        return failure;
    }

    private async Task<SqliteConnectionFactory> OpenAsync(int rootCount = 0, int maxReaders = 4)
    {
        SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(_directory, maxReaders);
        try
        {
            await SqliteMigrationRunner.ApplyAsync(factory);
            if (rootCount > 0)
            {
                await AddRootsAsync(factory, rootCount);
            }

            return factory;
        }
        catch
        {
            factory.Dispose();
            throw;
        }
    }

    private static Task AddRootsAsync(SqliteConnectionFactory factory, int count) => ExecuteAsync(factory,
        """
        WITH RECURSIVE seq(n) AS (VALUES (1) UNION ALL SELECT n+1 FROM seq WHERE n < $count)
        INSERT INTO index_roots (id, path, path_key, display_name, volume_identity, directory_identity, last_error,
            enabled, status, index_revision, created_at, updated_at)
        SELECT n, 'C:\sentinel-root-' || n, 'C:\SENTINEL-KEY-' || n, 'sentinel-label', 'sentinel-volume',
            'sentinel-directory-' || n, 'sentinel-root-error', 1, 'ready', n*10, $stamp, $stamp FROM seq;
        """, ("$count", count), ("$stamp", UtcTimestamp.Format(Now)));

    private static Task AddFilesAsync(SqliteConnectionFactory factory, int count) => ExecuteAsync(factory,
        """
        WITH RECURSIVE seq(n) AS (VALUES (1) UNION ALL SELECT n+1 FROM seq WHERE n < $count)
        INSERT INTO file_entries (id, root_id, relative_path, path_key, name, parent_path_key, extension, entry_type,
            created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status)
        SELECT n, 1, 'entry-' || n, 'ENTRY-' || n, 'entry-' || n, '', '', 'file',
            $stamp, $stamp, $stamp, 'pending', 'pending' FROM seq;
        """, ("$count", count), ("$stamp", UtcTimestamp.Format(Now)));

    private static async Task ExecuteAsync(SqliteConnectionFactory factory, string sql, params (string Name, object Value)[] parameters)
    {
        await using SqliteConnectionLease lease = await factory.OpenWriterAsync();
        await using SqliteCommand command = lease.Connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class SignalingClock(DateTimeOffset utcNow) : TimeProvider
    {
        private readonly TestClock _inner = new(utcNow);
        private readonly TaskCompletionSource _created = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task TimerCreated => _created.Task;
        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();
        public override long TimestampFrequency => _inner.TimestampFrequency;
        public override long GetTimestamp() => _inner.GetTimestamp();
        internal void Advance(TimeSpan amount) => _inner.Advance(amount);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ITimer timer = _inner.CreateTimer(callback, state, dueTime, period);
            _created.TrySetResult();
            return timer;
        }
    }

    private sealed class StatusPerformanceFactAttribute : FactAttribute
    {
        public StatusPerformanceFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("LFI_RUN_PERFORMANCE") != "1")
            {
                Skip = "The Windows status performance fixture requires LFI_RUN_PERFORMANCE=1.";
            }
        }
    }
}
