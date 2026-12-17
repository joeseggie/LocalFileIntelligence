using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.ScanAndJobRepositoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class SqliteWorkerActivityReaderTests
{
    private static readonly DateTimeOffset Now = UtcTimestamp.Parse("2026-01-01T00:00:00.000Z");
    private static readonly Guid ScanCorrelation = new("d90f0a2b-2974-496f-8692-a785f8d360ca");

    [Theory]
    [InlineData(RootEnumerationGap.ChildBusy, RootEnumerationGap.FileVanished)]
    [InlineData(RootEnumerationGap.FileVanished, RootEnumerationGap.ChildBusy)]
    public void ScanGapGuidanceIsIndependentOfInputOrder(RootEnumerationGap first, RootEnumerationGap second)
    {
        Assert.Equal((ActivityReason.ItemInUse, true),
            WorkerActivityClassifier.Scan(ScanStatus.Incomplete, ScanTerminalReason.CoverageGaps, [first, second]));
    }

    [Theory]
    [InlineData(ActivityView.Scans)]
    [InlineData(ActivityView.Jobs)]
    public async Task EvaluationTimeIncludesChangesCommittedDuringReaderAdmission(ActivityView view)
    {
        await using DatabaseFixture database = await DatabaseFixture.CreateAsync();
        using CancellationTokenSource test = new(TimeSpan.FromSeconds(10));
        SqliteConnectionFactory factory = database.Factory;
        await using SqliteConnectionLease one = await factory.OpenReaderAsync(test.Token);
        await using SqliteConnectionLease two = await factory.OpenReaderAsync(test.Token);
        await using SqliteConnectionLease three = await factory.OpenReaderAsync(test.Token);
        await using SqliteConnectionLease four = await factory.OpenReaderAsync(test.Token);
        TestClock clock = new(Now);
        SqliteWorkerActivityReader reader = new(factory);
        Task<ActivityPage> pending = reader.ReadAsync(new(view, ActivityFilter.All, 0, 25), clock, test.Token);
        Assert.False(pending.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(1));
        await ExecuteActivitySqlAsync(factory, """
            INSERT INTO scan_runs (id, root_id, generation, scan_type, status, started_at)
            VALUES (1, 1, 1, 'manual', 'running', $now);
            INSERT INTO index_jobs (id, root_id, job_type, dedupe_key, status, attempts, created_at, next_attempt_at, expected_policy_revision)
            VALUES (1, 1, 'scan', 'synthetic', 'queued', 1, $now, $now, 1);
            """, ("$now", UtcTimestamp.Format(clock.GetUtcNow())));
        await four.DisposeAsync();

        ActivityPage page = await pending.WaitAsync(test.Token);
        Assert.Equal(clock.GetUtcNow(), page.EvaluatedAt);
        if (view == ActivityView.Scans)
        {
            Assert.False(Assert.IsType<ScanActivity>(Assert.Single(page.Entries)).ClockSkew);
        }
        else
        {
            Assert.Equal(ActivityJobState.RetryDue, Assert.IsType<JobActivity>(Assert.Single(page.Entries)).State);
        }
    }

    [Fact]
    public async Task ScanHistoryDistinguishesCoverageAndFailuresAfterAVerifiedScan()
    {
        await using DatabaseFixture database = await DatabaseFixture.CreateAsync();
        SqliteConnectionFactory factory = database.Factory;
        await ExecuteActivitySqlAsync(factory, """
            INSERT INTO scan_runs (id, root_id, generation, scan_type, status, started_at, completed_at, reason_code,
                expected_policy_revision, correlation_id, verified_end, last_relative_path, error_message)
            VALUES
                (1, 1, 1, 'initial', 'failed', $now, $now, 'root_access_denied', 1, $correlation, 0,
                    'private-synthetic-path', 'private-synthetic-scan-error'),
                (2, 1, 2, 'manual', 'failed', $now, $now, 'volume_unavailable', 1, NULL, 0, NULL, NULL),
                (3, 1, 3, 'manual', 'incomplete', $now, $now, 'coverage_gaps', 1, NULL, 0, NULL, NULL),
                (4, 1, 4, 'manual', 'incomplete', $now, $now, 'coverage_gaps', 1, NULL, 0, NULL, NULL),
                (5, 1, 5, 'manual', 'incomplete', $now, $now, 'coverage_gaps', 1, NULL, 0, NULL, NULL),
                (6, 1, 6, 'manual', 'failed', $now, $now, NULL, NULL, NULL, 0, NULL, 'legacy-synthetic-error'),
                (7, 1, 7, 'manual', 'incomplete', $now, $now, NULL, NULL, NULL, 0, NULL, NULL),
                (8, 1, 8, 'manual', 'completed', $now, $now, NULL, 1, $correlation, 1, NULL, NULL),
                (9, 1, 9, 'manual', 'running', $future, NULL, NULL, 1, NULL, 0, NULL, NULL),
                (10, 1, 10, 'manual', 'cancelled', $now, $now, 'cancelled', 1, NULL, 0, NULL, NULL),
                (11, 1, 11, 'manual', 'incomplete', $now, $now, 'coverage_gaps', 1, NULL, 0, NULL, NULL);
            INSERT INTO scan_run_gaps VALUES (3, 'depth_limit', 1), (3, 'file_vanished', 1), (3, 'child_denied', 1),
                (4, 'child_busy', 1), (5, 'placeholder_skipped', 1);
            """, ("$now", UtcTimestamp.Format(Now)), ("$future", UtcTimestamp.Format(Now.AddSeconds(1))),
            ("$correlation", ScanCorrelation.ToString("D")));

        SqliteWorkerActivityReader reader = new(factory);
        ActivityPage all = await reader.ReadAsync(new(ActivityView.Scans, ActivityFilter.All, 0, 25), new TestClock(Now), default);
        ScanActivity[] rows = all.Entries.Cast<ScanActivity>().OrderBy(row => row.Id).ToArray();
        Assert.Equal(new[]
        {
            ActivityReason.Permission, ActivityReason.VolumeUnavailable, ActivityReason.Permission,
            ActivityReason.ItemInUse, ActivityReason.ExpectedCoverage, ActivityReason.Unknown, ActivityReason.Unknown,
            ActivityReason.None, ActivityReason.None, ActivityReason.None, ActivityReason.Unknown,
        }, rows.Select(row => row.Reason));
        Assert.Equal(ScanCorrelation, rows[0].CorrelationId);
        Assert.True(rows[7].VerifiedEnd);
        Assert.True(rows[8].ClockSkew);
        Assert.Null(all.NextBeforeId);

        ActivityPage failures = await reader.ReadAsync(new(ActivityView.Scans, ActivityFilter.RecordedFailures, 0, 25), new TestClock(Now), default);
        Assert.Equal(new long[] { 6, 4, 3, 2, 1 }, failures.Entries.Select(row => row.Id));
    }

    [Fact]
    public async Task JobHistoryUsesPersistedRetryAndDoesNotTreatPolicyOrPacingAsFailures()
    {
        await using DatabaseFixture database = await DatabaseFixture.CreateAsync();
        SqliteConnectionFactory factory = database.Factory;
        await ExecuteActivitySqlAsync(factory, """
            INSERT INTO file_entries (id, root_id, relative_path, path_key, parent_path_key, name, extension, entry_type,
                created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status, last_error)
            VALUES (9173551, 1, 'private-synthetic-file', 'private-synthetic-file', '', 'private-synthetic-file', '', 'file',
                $now, $now, $now, 'failed', 'failed', 'private-synthetic-entry-error');
            WITH fixtures(id, root, kind, dedupe, status, attempts, due, reason, revision, file) AS (VALUES
                (1, 1, 'reconcile', 'new', 'queued', 0, $now, 'stopped', 2, NULL),
                (2, 1, 'reconcile', 'retry', 'queued', 2, $later, 'path_busy', 2, NULL),
                (3, 1, 'reconcile', 'due', 'queued', 1, $now, NULL, 2, NULL),
                (4, 1, 'reconcile', 'pace', 'queued', 1, $later, 'lease_lost', 2, NULL),
                (5, 1, 'scan', 'expired', 'running', 1, $now, NULL, 2, NULL),
                (6, 1, 'scan', 'private-synthetic-dedupe-key', 'running', 1, $later, NULL, 2, NULL),
                (7, 2, 'scan', 'cancelled', 'queued', 1, $now, 'path_access_denied', 1, NULL),
                (8, 1, 'reconcile', 'root-reconcile', 'completed', 1, $now, 'prior:reconcile_completed', 2, NULL),
                (9, 1, 'reconcile', 'root-reconcile', 'completed', 1, $now, 'prior:reconcile_coverage_only', 2, NULL),
                (10, 1, 'extract', 'extract', 'failed', 1, $now, 'private-synthetic-job-error', 2, 9173551),
                (11, 1, 'extract', 'permission', 'failed', 1, $now, 'root_access_denied', 2, 9173551),
                (12, 1, 'reconcile', 'root-reconcile', 'failed', 3, $now, 'prior:reconcile_failed:probe_unavailable', 2, NULL),
                (13, 1, 'reconcile', 'root-reconcile', 'failed', 3, $now, 'reconcile_failed:probe_access_denied', 1, NULL),
                (14, 1, 'reconcile', 'root-reconcile', 'failed', 1, $now, 'prior:reconcile_failed:probe_access_denied', 2, 9173551),
                (15, 1, 'hash', 'old-path-job', 'failed', 1, $now, 'hash_read_failed', 1, 9173551),
                (16, 1, 'reconcile', 'root-reconcile', 'failed', 1, $now, 'prior:reconcile_failed:legacy', 2, NULL),
                (17, 1, 'reconcile', 'root-reconcile', 'failed', 1, $now, 'reconcile_failed:coverage_gaps', 2, NULL),
                (18, 1, 'hash', 'nul', 'failed', 1, $now, 'path_access_denied' || char(0) || 'synthetic', 2, 9173551),
                (19, 1, 'hash', 'long', 'failed', 1, $now, 'path_access_denied' || printf('%064d', 1), 2, 9173551),
                (20, 1, 'reconcile', 'root-reconcile', 'failed', 1, $now, 'prior:reconcile_failed:probe_access_deniedx', 2, NULL),
                (21, 1, 'hash', 'lease-lost', 'failed', 1, $now, 'lease_expired', 2, 9173551),
                (22, 1, 'reconcile', 'root-reconcile', 'failed', 1, $now, 'reconcile_failed:policy_changed', 2, NULL),
                (23, 1, 'extract', 'old-extract', 'failed', 1, $now, 'private-synthetic-job-error', 1, 9173551),
                (24, 1, 'reconcile', 'root-reconcile', 'queued', 1, $later, 'coverage_gaps', 2, NULL),
                (25, 1, 'reconcile', 'root-reconcile', 'failed', 1, $now, 'prior:reconcile_failed:coverage_gaps', 2, NULL),
                (26, 1, 'reconcile', 'root-reconcile', 'failed', 1, $now, 'policy_changed', 2, NULL)
            )
            INSERT INTO index_jobs (id, root_id, job_type, dedupe_key, status, attempts, created_at, started_at, completed_at,
                next_attempt_at, lease_owner, lease_until, error_message, expected_policy_revision, file_id, expected_file_revision)
            SELECT id, root, kind, dedupe, status, attempts, $now,
                CASE WHEN status = 'running' THEN $now END,
                CASE WHEN status IN ('failed', 'completed') THEN $now END,
                due, CASE WHEN status = 'running' THEN 'private-synthetic-lease-owner' END,
                CASE WHEN status = 'running' THEN due END, reason, revision, file,
                CASE WHEN file IS NOT NULL THEN 1 END
            FROM fixtures;

            INSERT INTO path_recheck_jobs (job_id, root_id, path_key, pacing_only, cooldown_seconds)
            VALUES (4, 1, 'private-synthetic-recheck-key', 1, 30);
            UPDATE index_roots SET status = 'offline' WHERE id = 2;
            UPDATE index_roots SET policy_revision = 2 WHERE id = 1;
            INSERT INTO scan_runs (root_id, generation, scan_type, status, started_at, completed_at,
                expected_policy_revision, correlation_id, verified_end)
            VALUES (1, 1, 'manual', 'completed', $now, $now, 2, $correlation, 1);
            """, ("$now", UtcTimestamp.Format(Now)), ("$later", UtcTimestamp.Format(Now.AddMinutes(1))),
            ("$correlation", ScanCorrelation.ToString("D")));

        SqliteWorkerActivityReader reader = new(factory);
        ActivityPage all = await reader.ReadAsync(new(ActivityView.Jobs, ActivityFilter.All, 0, 50), new TestClock(Now), default);
        Assert.Collection(all.Entries.Cast<JobActivity>().Reverse(),
            row => AssertJob(row, ActivityJobState.Queued),
            row => AssertJob(row, ActivityJobState.RetryWaiting, ActivityReason.ItemInUse, Now.AddMinutes(1)),
            row => AssertJob(row, ActivityJobState.RetryDue, ActivityReason.Unknown, Now),
            row => AssertJob(row, ActivityJobState.Reserved),
            row => AssertJob(row, ActivityJobState.ExpiredLease),
            row => AssertJob(row, ActivityJobState.RunningLease),
            row => AssertJob(row, ActivityJobState.Cancelled),
            row => AssertJob(row, ActivityJobState.Completed),
            row => AssertJob(row, ActivityJobState.LimitedCoverage),
            row =>
            {
                Assert.Equal(IndexJobType.Extract, row.Type);
                AssertJob(row, ActivityJobState.Failed, ActivityReason.Extraction);
            },
            row => AssertJob(row, ActivityJobState.Failed, ActivityReason.Permission),
            row => AssertJob(row, ActivityJobState.Resolved, ActivityReason.RootUnavailable),
            row => AssertJob(row, ActivityJobState.Superseded, ActivityReason.Permission),
            row => AssertJob(row, ActivityJobState.Failed, ActivityReason.Unknown),
            row => AssertJob(row, ActivityJobState.Superseded, ActivityReason.IndexingFailure),
            row => AssertJob(row, ActivityJobState.Failed, ActivityReason.Unknown),
            row => AssertJob(row, ActivityJobState.Failed, ActivityReason.Unknown),
            row => AssertJob(row, ActivityJobState.Failed, ActivityReason.Unknown),
            row => AssertJob(row, ActivityJobState.Failed, ActivityReason.Unknown),
            row => AssertJob(row, ActivityJobState.Failed, ActivityReason.Unknown),
            row => AssertJob(row, ActivityJobState.Failed, ActivityReason.ServiceOrStorage),
            row => AssertJob(row, ActivityJobState.Superseded, ActivityReason.ExpectedCoverage),
            row => AssertJob(row, ActivityJobState.Superseded, ActivityReason.Extraction),
            row => AssertJob(row, ActivityJobState.RetryWaiting, ActivityReason.Unknown, Now.AddMinutes(1)),
            row => AssertJob(row, ActivityJobState.Resolved, ActivityReason.Unknown),
            row => AssertJob(row, ActivityJobState.Failed, ActivityReason.Unknown));

        ActivityPage failures = await reader.ReadAsync(new(ActivityView.Jobs, ActivityFilter.RecordedFailures, 0, 50), new TestClock(Now), default);
        Assert.Equal(new long[] { 26, 21, 20, 19, 18, 17, 16, 14, 11, 10 }, failures.Entries.Select(row => row.Id));

        await ExecuteActivitySqlAsync(factory, """
            UPDATE index_jobs SET error_message = 'reconcile_failed:root_access_denied' WHERE id = 24;
            """);
        ActivityPage queued = await reader.ReadAsync(new(ActivityView.Jobs, ActivityFilter.All, 25, 1), new TestClock(Now), default);
        JobActivity malformedRetry = Assert.IsType<JobActivity>(Assert.Single(queued.Entries));
        Assert.Equal(24, malformedRetry.Id);
        AssertJob(malformedRetry, ActivityJobState.RetryWaiting, ActivityReason.Unknown, Now.AddMinutes(1));

        static void AssertJob(JobActivity row, ActivityJobState state, ActivityReason reason = ActivityReason.None,
            DateTimeOffset? retry = null)
        {
            Assert.Equal((state, reason, retry), (row.State, row.Reason, row.NextRetryAt));
        }
    }

    [Fact]
    public async Task CompletedMarkersReflectJobHistoryWithoutExposingRetryOrFailureDetails()
    {
        await using DatabaseFixture database = await DatabaseFixture.CreateAsync();
        await ExecuteActivitySqlAsync(database.Factory, """
            WITH fixtures(id, dedupe, reason) AS (VALUES
                (1, 'root-reconcile', NULL),
                (2, 'root-reconcile', 'reconcile_completed'),
                (3, 'root-reconcile', 'reconcile_coverage_only'),
                (4, 'root-reconcile', 'cancelled'),
                (5, 'root-reconcile', 'root_missing'),
                (6, 'root-reconcile', 'root_ineligible'),
                (7, 'root-reconcile', 'root_not_found'),
                (8, 'root-reconcile', 'policy_changed'),
                (9, 'root-reconcile', 'scan_context_stale'),
                (10, 'not-a-root-marker', 'root_ineligible')
            )
            INSERT INTO index_jobs (id, root_id, job_type, dedupe_key, status, attempts, created_at, started_at,
                completed_at, next_attempt_at, error_message, expected_policy_revision)
            SELECT id, 1, 'reconcile', dedupe, 'completed', 1, $now, $now, $now, $later, reason, 1
            FROM fixtures;
            """, ("$now", UtcTimestamp.Format(Now)), ("$later", UtcTimestamp.Format(Now.AddMinutes(1))));

        SqliteWorkerActivityReader reader = new(database.Factory);
        ActivityQuery query = new(ActivityView.Jobs, ActivityFilter.All, 0, 25);
        ActivityPage all = await reader.ReadAsync(query, new TestClock(Now), default);
        JobActivity[] rows = all.Entries.Cast<JobActivity>().Reverse().ToArray();
        Assert.Equal(new[]
        {
            ActivityJobState.Completed, ActivityJobState.Completed, ActivityJobState.LimitedCoverage,
            ActivityJobState.Completed, ActivityJobState.Completed, ActivityJobState.Superseded,
            ActivityJobState.Superseded, ActivityJobState.Superseded, ActivityJobState.Superseded, ActivityJobState.Completed,
        }, rows.Select(row => row.State));
        Assert.All(rows, row =>
        {
            Assert.Equal(ActivityReason.None, row.Reason);
            Assert.Null(row.NextRetryAt);
        });
        Assert.Empty((await reader.ReadAsync(query with { Filter = ActivityFilter.RecordedFailures }, new TestClock(Now), default)).Entries);
    }

    [Fact]
    public async Task JobStampedWithAFuturePolicyRevisionMakesThePageUnreadable()
    {
        await using DatabaseFixture database = await DatabaseFixture.CreateAsync();
        await ExecuteActivitySqlAsync(database.Factory, """
            INSERT INTO index_jobs (root_id, job_type, dedupe_key, status, created_at, next_attempt_at, expected_policy_revision)
            SELECT id, 'scan', 'synthetic', 'failed', $now, $now, policy_revision + 1 FROM index_roots WHERE id = 1;
            """, ("$now", UtcTimestamp.Format(Now)));

        SqliteWorkerActivityReader reader = new(database.Factory);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.ReadAsync(new(ActivityView.Jobs, ActivityFilter.RecordedFailures, 0, 25), new TestClock(Now), default));
    }

    [Fact]
    public async Task BothViewsUseOrderedKeysetPlansAndScanOnlyABoundedFailureWindow()
    {
        await using DatabaseFixture database = await DatabaseFixture.CreateAsync();
        SqliteConnectionFactory factory = database.Factory;
        await ExecuteActivitySqlAsync(factory, """
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i < 210)
            INSERT INTO scan_runs (id, root_id, generation, scan_type, status, started_at, completed_at, reason_code)
            SELECT i, 1, i, 'manual', 'incomplete', $now, $now, 'coverage_gaps' FROM n;
            INSERT INTO scan_run_gaps SELECT id, CASE WHEN id IN (3, 200) THEN 'child_denied' ELSE 'depth_limit' END, 1 FROM scan_runs;
            UPDATE scan_runs SET started_at = 'xxxx-xx-xxTxx:xx:xx.xxxZ', completed_at = 'xxxx-xx-xxTxx:xx:xx.xxxZ' WHERE id = 202;
            INSERT INTO index_jobs (id, root_id, job_type, dedupe_key, status, created_at, next_attempt_at, expected_policy_revision)
            SELECT id, 1, 'scan', 'synthetic', 'failed', $now, $now, 1 FROM scan_runs WHERE id <= 180;
            """, ("$now", UtcTimestamp.Format(Now)));

        SqliteWorkerActivityReader reader = new(factory);
        ActivityQuery query = new(ActivityView.Scans, ActivityFilter.RecordedFailures, 0, 2);
        ActivityPage empty = await reader.ReadAsync(query, new TestClock(Now), default);
        Assert.Empty(empty.Entries);
        Assert.Equal(203, empty.NextBeforeId);

        await ExecuteActivitySqlAsync(factory, """
            UPDATE scan_runs SET started_at = $now, completed_at = $now WHERE id = 202;
            DELETE FROM scan_runs WHERE id = 203;
            INSERT INTO scan_runs (id, root_id, generation, scan_type, status, started_at, completed_at, reason_code)
            VALUES (211, 1, 211, 'manual', 'failed', $now, $now, 'root_missing');
            """, ("$now", UtcTimestamp.Format(Now)));
        ActivityPage shortPage = await reader.ReadAsync(query with { BeforeId = 203 }, new TestClock(Now), default);
        Assert.Equal(200, Assert.Single(shortPage.Entries).Id);
        Assert.Equal(195, shortPage.NextBeforeId);
        Assert.Equal(211, Assert.Single((await reader.ReadAsync(query with { Limit = 1 }, new TestClock(Now), default)).Entries).Id);

        ActivityQuery jobs = new(ActivityView.Jobs, ActivityFilter.All, 0, 50);
        ActivityPage first = await reader.ReadAsync(jobs, new TestClock(Now), default);
        Assert.Equal(Enumerable.Range(131, 50).Reverse().Select(id => (long)id), first.Entries.Select(row => row.Id));
        Assert.Equal(131, first.NextBeforeId);
        ActivityPage second = await reader.ReadAsync(jobs with { BeforeId = 131 }, new TestClock(Now), default);
        Assert.Equal(130, second.Entries[0].Id);
        ActivityPage failedJobs = await reader.ReadAsync(jobs with { Filter = ActivityFilter.RecordedFailures }, new TestClock(Now), default);
        Assert.Equal(first.Entries, failedJobs.Entries);

        await using SqliteConnectionLease lease = await factory.OpenReaderAsync();
        foreach (ActivityView view in Enum.GetValues<ActivityView>())
        {
            foreach (long cursor in new long[] { 0, 203 })
            {
                foreach (ActivityFilter filter in Enum.GetValues<ActivityFilter>())
                {
                    await using SqliteCommand explain = lease.Connection.CreateCommand();
                    explain.CommandText = "EXPLAIN QUERY PLAN " + SqliteWorkerActivityReader.PageSql(new(view, filter, cursor, 2));
                    explain.Parameters.AddWithValue("$take", 9);
                    if (cursor > 0)
                    {
                        explain.Parameters.AddWithValue("$beforeId", cursor);
                    }

                    await using SqliteDataReader steps = await explain.ExecuteReaderAsync();
                    List<string> plan = [];
                    while (await steps.ReadAsync())
                    {
                        plan.Add(steps.GetString(3));
                    }

                    if (filter == ActivityFilter.RecordedFailures)
                    {
                        string index = view == ActivityView.Scans ? "scan_runs_activity_candidates" : "jobs_activity_candidates";
                        Assert.Contains(plan, step => step.Contains($"INDEX {index}", StringComparison.Ordinal));
                    }

                    Assert.DoesNotContain(plan, step => step.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase));
                }
            }
        }
    }

    [Fact]
    public void PersistedClassifierCoversAllTypedProducerReasons()
    {
        foreach (ScanTerminalReason terminal in Enum.GetValues<ScanTerminalReason>())
        {
            ActivityReason category = WorkerActivityClassifier.ScanReason(terminal);
            if (terminal == ScanTerminalReason.Legacy)
            {
                Assert.Equal(ActivityReason.Unknown, category);
                Assert.Equal(category, RootMarkerReason("legacy"));
                continue;
            }

            Assert.Equal(category, RootMarkerReason(new RootMarkerOutcome(RootMarkerDisposition.Failed, ScanReason: terminal).ReasonCode));
        }

        foreach (RootProbeFailure probe in Enum.GetValues<RootProbeFailure>())
        {
            Assert.Equal(WorkerActivityClassifier.Probe(probe),
                RootMarkerReason(new RootMarkerOutcome(RootMarkerDisposition.Failed, ProbeFailure: probe).ReasonCode));
        }

        foreach (RootReconciliationIssue issue in Enum.GetValues<RootReconciliationIssue>())
        {
            Assert.Equal(ActivityReason.ServiceOrStorage, WorkerActivityClassifier.Reconciliation(issue));
            Assert.Equal(ActivityReason.ServiceOrStorage,
                RootMarkerReason(new RootMarkerOutcome(RootMarkerDisposition.Failed, Issue: issue).ReasonCode));
        }

        foreach (PathJobOutcome outcome in Enum.GetValues<PathJobOutcome>())
        {
            Assert.Equal(WorkerActivityClassifier.Path(outcome),
                SqliteWorkerActivityReader.DecodeReason(PathJobDiagnostics.Code(outcome), rootMarker: false, failed: true).Reason);
        }

        foreach (RootEnumerationGap gap in Enum.GetValues<RootEnumerationGap>())
        {
            Assert.NotEqual(ActivityReason.Unknown, WorkerActivityClassifier.Gap(gap));
        }

        Assert.Equal(ActivityReason.ChangedOrUnverified, WorkerActivityClassifier.Gap(RootEnumerationGap.FileVanished));
        Assert.Equal(ActivityReason.ItemInUse, WorkerActivityClassifier.Path(PathJobOutcome.HashBusy));
        Assert.Equal(ActivityReason.ServiceOrStorage, WorkerActivityClassifier.Path(PathJobOutcome.StorageBusy));
        Assert.Throws<InvalidDataException>(() => WorkerActivityClassifier.Gap((RootEnumerationGap)int.MaxValue));

        static ActivityReason RootMarkerReason(string reason) =>
            SqliteWorkerActivityReader.DecodeReason("reconcile_failed:" + reason, rootMarker: true, failed: true).Reason;
    }

    internal static Task AddActivityRootAsync(SqliteConnectionFactory factory, long id, bool enabled = true) =>
        ExecuteActivitySqlAsync(factory, """
            INSERT INTO index_roots (id, path, path_key, display_name, enabled, status, volume_identity, directory_identity,
                created_at, updated_at)
            VALUES ($id, 'C:\private-synthetic-activity-root', 'root-' || $id, 'private-synthetic-root-name',
                $enabled, 'paused', 'synthetic-volume', 'synthetic-directory', $now, $now);
            """, ("$id", id), ("$enabled", enabled), ("$now", UtcTimestamp.Format(Now)));

    internal static async Task ExecuteActivitySqlAsync(SqliteConnectionFactory factory, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using SqliteConnectionLease lease = await factory.OpenWriterAsync();
        await using SqliteCommand command = lease.Connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }
}
