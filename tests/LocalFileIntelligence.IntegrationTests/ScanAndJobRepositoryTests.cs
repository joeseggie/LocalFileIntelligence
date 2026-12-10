using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class ScanAndJobRepositoryTests
{
    private const string RootRows = "SELECT * FROM index_roots ORDER BY id;";
    private const string EntryRows = "SELECT * FROM file_entries ORDER BY id;";
    private const string ScanRows = "SELECT * FROM scan_runs ORDER BY id;";
    private const string JobRows = "SELECT * FROM index_jobs ORDER BY id;";
    private const string Worker = "worker";
    private const string InvalidLeaseMessage = "The job does not have a valid lease for this owner.";
    private const string BlockScanTerminalWrite =
        """
        CREATE TRIGGER lfi_test_abort_scan_terminal BEFORE UPDATE OF status ON scan_runs
        BEGIN
            SELECT RAISE(ABORT, 'synthetic scan terminal write failure');
        END;
        """;
    private const string UnblockScanTerminalWrite = "DROP TRIGGER lfi_test_abort_scan_terminal;";
    private static readonly DateTimeOffset StartTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan JobLease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan WriterWaitTimeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleReconcileAdmissionDoesNotRetireTheCurrentQueuedOrRunningJob(bool running)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexRootRepository roots = new(fixture.Factory);
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        IndexRoot updated = await roots.ReplaceExclusionsAsync(1, 1, [new("excluded", true)], StartTime);
        Assert.Equal(ReconcileEnqueueOutcome.Queued,
            await jobs.TryEnqueueAsync(1, updated.PolicyRevision, StartTime, CancellationToken.None));
        if (running)
        {
            await SeedLegacyRootLeaseAsync(fixture, StartTime);
        }

        object[] original = Assert.Single(await fixture.ReadRowsAsync(JobRows));
        Assert.Equal(ReconcileEnqueueOutcome.NotAdmitted,
            await jobs.TryEnqueueAsync(1, 1, StartTime.AddSeconds(1), CancellationToken.None));
        Assert.Equal(original, Assert.Single(await fixture.ReadRowsAsync(JobRows)));
        Assert.Equal(running ? ReconcileEnqueueOutcome.AlreadyRunning : ReconcileEnqueueOutcome.Queued,
            await jobs.TryEnqueueAsync(1, updated.PolicyRevision, StartTime.AddSeconds(1), CancellationToken.None));
        Assert.Equal(original, Assert.Single(await fixture.ReadRowsAsync(JobRows)));
    }

    [Fact]
    public async Task OnlyTypedReconciliationCanEnqueueOnErrorAndRetirePriorPolicyWork()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexRootRepository roots = new(fixture.Factory);
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        await jobs.TryEnqueueAsync(1, 1, StartTime, CancellationToken.None);
        long previous = await SeedLegacyRootLeaseAsync(fixture, StartTime);
        IndexRoot updated = await roots.ReplaceExclusionsAsync(1, 1, [new("excluded", true)], StartTime);
        await roots.UpdateStateAsync(1, true, IndexRootStatus.Error, StartTime);
        IndexJobRequest legacy = JobRequest(IRootReconciliationScheduler.DedupeKey, 50, policyRevision: updated.PolicyRevision);
        foreach (IndexJobType type in new[] { IndexJobType.Scan, IndexJobType.Reconcile, IndexJobType.Purge })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.EnqueueAsync(legacy with { JobType = type }));
        }

        foreach (IndexJobType type in new[] { IndexJobType.Hash, IndexJobType.Extract })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.EnqueueAsync(
                FileJobRequest(1) with { JobType = type, ExpectedPolicyRevision = updated.PolicyRevision }));
        }

        Assert.Equal("running", await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", previous));
        Assert.Equal(ReconcileEnqueueOutcome.Queued,
            await jobs.TryEnqueueAsync(1, updated.PolicyRevision, StartTime.AddSeconds(1), CancellationToken.None));
        Assert.Equal("cancelled", await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", previous));
        Assert.Null(await jobs.ClaimNextAsync(Worker, StartTime.AddSeconds(1), JobLease));
        RootMarker current = Assert.IsType<RootMarker>(Assert.Single(await jobs.ReadRootWorkAsync([1], default)).Marker);
        Assert.Equal(updated.PolicyRevision, current.PolicyRevision);
    }

    [Theory]
    [InlineData(true, IndexRootStatus.Paused)]
    [InlineData(true, IndexRootStatus.Offline)]
    [InlineData(true, IndexRootStatus.AccessDenied)]
    [InlineData(false, IndexRootStatus.Ready)]
    [InlineData(false, null)]
    public async Task ReconcileAdmissionDoesNotChangeJobsForIneligibleOrRemovedRoots(bool enabled, IndexRootStatus? status)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexRootRepository roots = new(fixture.Factory);
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        await jobs.TryEnqueueAsync(1, 1, StartTime, CancellationToken.None);
        await jobs.TryEnqueueAsync(2, 1, StartTime, CancellationToken.None);
        long revision = 1;
        if (status.HasValue)
        {
            revision = (await roots.UpdateStateAsync(1, enabled, status.Value, StartTime))!.PolicyRevision;
        }
        else
        {
            Assert.True(await roots.RemoveAsync(1));
        }

        object[][] before = await fixture.ReadRowsAsync(JobRows);
        Assert.Equal(ReconcileEnqueueOutcome.NotAdmitted, await jobs.TryEnqueueAsync(1, revision, StartTime, CancellationToken.None));
        object[][] after = await fixture.ReadRowsAsync(JobRows);
        Assert.Equal(before.Length, after.Length);
        for (int i = 0; i < before.Length; i++)
        {
            Assert.Equal(before[i], after[i]);
        }
    }

    [Theory]
    [InlineData(true, RootEnumerationFailure.CheckpointWriteFailed, "write_failed")]
    [InlineData(false, RootEnumerationFailure.ConsumerFailed, "consumer_failed")]
    public async Task IncompleteScanDoesNotTombstoneUnseenEntriesOrDiscardQueuedWork(
        bool checkpoint, RootEnumerationFailure failure, string code)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1));
        TestReader reader = new(i => checkpoint && i < 64
            ? new RootEnumerationRecord.Gap(RootEnumerationGap.ChildDenied)
            : i == (checkpoint ? 64 : 0) ? Verified(root, "safe.txt") : null);
        ScanRepositoryProbe probe = new(scans)
        {
            Checkpoint = async (run, gaps, token) =>
            {
                await fixture.ExecuteAsync(
                    """
                    CREATE TRIGGER lfi_test_abort_checkpoint BEFORE INSERT ON scan_run_gaps
                    BEGIN
                        SELECT RAISE(ABORT, 'synthetic diagnostic detail');
                    END;
                    """);
                try
                {
                    return await scans.RecordGapsAsync(run, gaps, token);
                }
                finally
                {
                    await fixture.ExecuteAsync("DROP TRIGGER lfi_test_abort_checkpoint;");
                }
            },
        };
        if (!checkpoint)
        {
            await fixture.ExecuteAsync(
                """
                CREATE TRIGGER lfi_test_abort_observation BEFORE UPDATE OF files_processed ON scan_runs
                WHEN NEW.files_processed <> OLD.files_processed
                BEGIN
                    SELECT RAISE(ABORT, 'synthetic diagnostic detail');
                END;
                """);
        }
        long jobId = await jobs.EnqueueAsync(FileJobRequest(fileRevision: 1));
        RootScanResult result = await CreateRunner(fixture.Factory, reader, probe)
            .RunAsync(1, ScanType.Initial, TestTimeout);

        Assert.Equal(failure, result.Collection.Enumeration.Failure);
        Assert.Equal(checkpoint ? 64 : 1, reader.Reads);
        ScanRunSnapshot snapshot = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(ScanStatus.Incomplete, snapshot.Status);
        Assert.Equal(code, snapshot.ReasonCode);
        Assert.Equal(checkpoint ? new ScanProgress(64, 0, 64) : new ScanProgress(0, 0, 0), snapshot.Progress);
        Assert.Equal(checkpoint ? 64 : 0, snapshot.GapCounts?.GetValueOrDefault(RootEnumerationGap.ChildDenied));
        Assert.Equal(0, await fixture.ScalarAsync("SELECT is_deleted FROM file_entries WHERE id = 1;"));
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM file_entries WHERE relative_path = 'safe.txt';"));
        Assert.Equal(2, await fixture.ScalarAsync("SELECT index_revision FROM index_roots WHERE id = 1;"));
        Assert.Equal("pending", await fixture.ScalarTextAsync("SELECT status FROM index_roots WHERE id = 1;"));
        Assert.Equal(code, (await roots.GetByIdAsync(1))?.LastError);
        Assert.Equal(1, await fixture.ScalarAsync(
            "SELECT count(*) FROM scan_runs WHERE error_message IS NULL AND last_relative_path IS NULL;"));
        IndexJob? job = await jobs.ClaimNextAsync("worker", StartTime.AddMinutes(1), TimeSpan.FromMinutes(1));
        Assert.NotNull(job);
        Assert.Equal(jobId, job.Id);
    }

    public static TheoryData<ScanTerminalReason> PersistableTerminalReasons()
    {
        TheoryData<ScanTerminalReason> cases = new();
        foreach (ScanTerminalReason reason in Enum.GetValues<ScanTerminalReason>())
        {
            if (reason is not (ScanTerminalReason.Legacy or ScanTerminalReason.RootNotFound))
            {
                cases.Add(reason);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(PersistableTerminalReasons))]
    public async Task TerminalReasonsRoundTripAndApplyTheExpectedFileJobGate(ScanTerminalReason reason)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        DateTimeOffset previousSuccess = StartTime.AddDays(-1);
        DateTimeOffset completedAt = StartTime.AddMinutes(1);
        await fixture.ExecuteAsync("UPDATE index_roots SET last_scan_at = $previous WHERE id = 1;",
            ("$previous", UtcTimestamp.Format(previousSuccess)));
        long jobId = await jobs.EnqueueAsync(FileJobRequest(fileRevision: 1));
        ScanRun run = await scans.StartAsync(1, ScanType.Reconciliation, StartTime);

        if (reason == ScanTerminalReason.Interrupted)
        {
            Assert.True(await scans.RecoverInterruptedAsync(1, completedAt));
        }
        else
        {
            await scans.FinishAsync(run, reason, completedAt);
        }

        ScanTermination expected = ScanDiagnostics.Describe(reason);
        ScanRunSnapshot snapshot = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(expected.Status, snapshot.Status);
        Assert.Equal(expected.Code, snapshot.ReasonCode);
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1));
        Assert.Equal(expected.Status switch
        {
            ScanStatus.Failed => IndexRootStatus.Error,
            ScanStatus.Cancelled => IndexRootStatus.Pending,
            _ => IndexRootStatus.Ready,
        }, root.Status);
        Assert.Equal(expected.Code, root.LastError);
        Assert.Equal(previousSuccess, root.LastScanAt);

        IndexJob? claimed = await jobs.ClaimNextAsync(Worker, completedAt, JobLease);
        if (expected.Status == ScanStatus.Failed)
        {
            Assert.Null(claimed);
        }
        else
        {
            Assert.Equal(jobId, Assert.IsType<IndexJob>(claimed).Id);
        }
    }

    [Fact]
    public async Task CheckpointRoundTripsEveryCatalogGapCode()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        ScanRun run = await scans.StartAsync(1, ScanType.Reconciliation, StartTime);
        Dictionary<RootEnumerationGap, long> gaps = Enum.GetValues<RootEnumerationGap>()
            .Select((gap, index) => (Gap: gap, Count: index + 1L))
            .ToDictionary(item => item.Gap, item => item.Count);

        Assert.Equal(ScanCheckpointOutcome.Recorded, await scans.RecordGapsAsync(run, gaps));
        ScanRunSnapshot snapshot = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(ScanStatus.Running, snapshot.Status);
        Assert.Equal(gaps.OrderBy(pair => pair.Key), snapshot.GapCounts?.OrderBy(pair => pair.Key));
        long total = gaps.Values.Sum();
        Assert.Equal(new ScanProgress(total, 0, total), snapshot.Progress);
    }

    [Fact]
    public async Task OnlySuccessfulCompleteScanTombstonesAndResetsEntriesAndAdvancesIndexRevision()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        SqliteFileEntryRepository entries = new(fixture.Factory);
        await fixture.SeedContentAsync(1, "unseenterm");
        await fixture.SeedContentAsync(2, "otherrootterm");
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1));
        long seenId = 0, revisionBeforeFinish = 0;
        ScanRepositoryProbe probe = new(scans)
        {
            Complete = async (evidence, time, token) =>
            {
                FileEntry seen = Assert.IsType<FileEntry>(await entries.GetByPathAsync(1, "seen.txt", token));
                seenId = seen.Id;
                await fixture.SeedContentAsync(seen.Id, "seenterm");
                revisionBeforeFinish = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1, token)).IndexRevision;
                return await scans.CompleteAsync(evidence, time, token);
            },
        };
        FileEntry? otherRootEntry = await entries.GetByIdAsync(2, 2);
        Assert.NotNull(otherRootEntry);
        Assert.Equal(1, await fixture.FtsMatchesAsync("unseenterm"));

        RootScanResult result = await CreateRunner(fixture.Factory, new TestReader(i => i == 0 ? Verified(root, "seen.txt") : null), probe)
            .RunAsync(1, ScanType.Reconciliation, TestTimeout);

        Assert.Equal(new ScanFinishResult(ScanStatus.Completed, null), result.Finish);
        ScanRunSnapshot snapshot = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(result.Run.CorrelationId, snapshot.CorrelationId);
        Assert.Equal(root.PolicyRevision, snapshot.ExpectedPolicyRevision);
        Assert.Equal(new ScanProgress(1, 1, 0), snapshot.Progress);
        Assert.True(snapshot.VerifiedEnd);
        Assert.Equal(1, snapshot.Generation);
        Assert.Equal(StartTime, (await roots.GetByIdAsync(1))?.LastScanAt);
        Assert.Equal(1, await fixture.ScalarAsync("SELECT is_deleted FROM file_entries WHERE id = 1;"));
        Assert.Equal(2, await fixture.ScalarAsync("SELECT revision FROM file_entries WHERE id = 1;"));
        Assert.Equal(1, await fixture.ScalarAsync(
            """
            SELECT count(*) FROM file_entries
            WHERE id = 1 AND sha256 IS NULL AND last_indexed_at IS NULL AND last_error IS NULL
              AND extraction_status = 'pending' AND indexing_status = 'pending';
            """));
        Assert.False(Assert.IsType<FileEntry>(await entries.GetByIdAsync(1, seenId)).IsDeleted);
        Assert.Equal(otherRootEntry, await entries.GetByIdAsync(2, 2));
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM file_contents WHERE file_id = 1;"));
        Assert.Equal(1, await fixture.ScalarAsync("SELECT count(*) FROM file_contents WHERE file_id = $id;", seenId));
        Assert.Equal(0, await fixture.FtsMatchesAsync("unseenterm"));
        Assert.Equal(1, await fixture.FtsMatchesAsync("seenterm"));
        Assert.Equal(1, await fixture.FtsMatchesAsync("otherrootterm"));
        Assert.Equal(revisionBeforeFinish + 1,
            await fixture.ScalarAsync("SELECT index_revision FROM index_roots WHERE id = 1;"));
        Assert.Equal("ready", await fixture.ScalarTextAsync("SELECT status FROM index_roots WHERE id = 1;"));
    }

    [Fact]
    public async Task ExcludedRowsAreNotEligibleForFileJobsOrAnUnseenSweep()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexRootRepository roots = new(fixture.Factory);
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        SqliteFileEntryRepository entries = new(fixture.Factory);
        await fixture.SeedContentAsync(1, "excludedterm");
        IndexRoot root = await roots.ReplaceExclusionsAsync(1, 1, [new("one.txt", false)], StartTime);
        FileEntry ruleOnly = await entries.UpsertAsync(1, Observation("rule-only.txt", 0));
        await fixture.SeedContentAsync(ruleOnly.Id, "ruleonlyterm");
        await SqliteFileEntryRepositoryTests.InsertRawExclusionAsync(fixture.Factory, 1, ruleOnly.RelativePath, recursive: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.EnqueueAsync(
            FileJobRequest(fileRevision: 1) with { ExpectedPolicyRevision = root.PolicyRevision }));
        RootScanResult result = await CreateRunner(fixture.Factory, new TestReader(_ => null))
            .RunAsync(1, ScanType.Reconciliation, TestTimeout);

        Assert.Equal(ScanStatus.Completed, result.Finish.Status);
        Assert.Equal(1, await fixture.ScalarAsync(
            "SELECT count(*) FROM file_entries WHERE id = 1 AND is_deleted = 0 AND indexing_status = 'excluded';"));
        Assert.Equal(1, await fixture.ScalarAsync(
            "SELECT count(*) FROM file_entries WHERE id = $id AND is_deleted = 0 AND indexing_status = 'indexed' AND sha256 IS NOT NULL;",
            ruleOnly.Id));
        Assert.Equal(0, await fixture.FtsMatchesAsync("excludedterm"));
        Assert.Equal(1, await fixture.FtsMatchesAsync("ruleonlyterm"));
    }

    [Fact]
    public async Task JobGuardsRejectRuleMatchesEvenWithoutAnUpdatedMarker()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        IndexJobRequest request = FileJobRequest(fileRevision: 1);
        long runningId = await jobs.EnqueueAsync(request);
        IndexJob running = Assert.IsType<IndexJob>(await jobs.ClaimNextAsync(Worker, StartTime, JobLease));
        long queuedId = await jobs.EnqueueAsync(request with { DedupeKey = "second-extract" });
        await SqliteFileEntryRepositoryTests.InsertRawExclusionAsync(fixture.Factory, 1, "one.txt", recursive: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.EnqueueAsync(request with { DedupeKey = "new-extract" }));
        Assert.Null(await jobs.ClaimNextAsync(Worker, StartTime.AddSeconds(1), JobLease));
        InvalidOperationException completion = await Assert.ThrowsAsync<InvalidOperationException>(
            () => jobs.CompleteAsync(runningId, Worker, running.Attempts, StartTime.AddSeconds(2)));
        Assert.Contains("stale job was cancelled", completion.Message, StringComparison.Ordinal);

        Assert.Equal("cancelled", await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", queuedId));
        Assert.Equal("cancelled", await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", runningId));
    }

    [Fact]
    public async Task FailedFinalRootUpdateRollsBackScanFinishAndContentInvalidation()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        await fixture.SeedContentAsync(1, "rollbackterm");
        ScanRepositoryProbe probe = new(scans)
        {
            Complete = async (evidence, time, token) =>
            {
                object[][] rootsBefore = await fixture.ReadRowsAsync(RootRows);
                object[][] entriesBefore = await fixture.ReadRowsAsync(EntryRows);
                object[][] scansBefore = await fixture.ReadRowsAsync(ScanRows);
                await fixture.ExecuteAsync(
                    """
                    CREATE TRIGGER lfi_test_abort_scan_finish
                    BEFORE UPDATE OF status ON index_roots
                    WHEN OLD.status = 'scanning' AND NEW.status = 'ready'
                    BEGIN
                        SELECT RAISE(ABORT, 'synthetic scan finalization failure');
                    END;
                    """);
                try
                {
                    return await scans.CompleteAsync(evidence, time, token);
                }
                catch (ScanRunWriteException error)
                {
                    Assert.IsType<SqliteException>(error.InnerException);
                    Assert.Equal(scansBefore, await fixture.ReadRowsAsync(ScanRows));
                    Assert.Equal(rootsBefore, await fixture.ReadRowsAsync(RootRows));
                    Assert.Equal(entriesBefore, await fixture.ReadRowsAsync(EntryRows));
                    Assert.Equal(1, await fixture.FtsMatchesAsync("rollbackterm"));
                    throw;
                }
            },
        };

        RootScanResult result = await CreateRunner(fixture.Factory, new TestReader(_ => null), probe)
            .RunAsync(1, ScanType.Reconciliation, TestTimeout);
        Assert.Equal(new ScanFinishResult(ScanStatus.Incomplete, ScanTerminalReason.WriteFailed), result.Finish);
        ScanRunSnapshot snapshot = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.False(snapshot.VerifiedEnd);
        Assert.Equal("write_failed", snapshot.ReasonCode);
        Assert.Null((await roots.GetByIdAsync(1))?.LastScanAt);
        Assert.Equal(1, await fixture.FtsMatchesAsync("rollbackterm"));
        await fixture.ExecuteAsync("DROP TRIGGER lfi_test_abort_scan_finish;");

        RootScanResult retry = await CreateRunner(fixture.Factory, new TestReader(_ => null))
            .RunAsync(1, ScanType.Reconciliation, TestTimeout);
        Assert.Equal(ScanStatus.Completed, retry.Finish.Status);
        Assert.Equal(0, await fixture.FtsMatchesAsync("rollbackterm"));
    }

    [Theory]
    [InlineData(false, ScanTerminalReason.RootAccessDenied, "root_access_denied")]
    [InlineData(true, ScanTerminalReason.ProgressMismatch, "progress_mismatch")]
    public async Task TerminalWriteRetryPreservesRootErrorAndBlocksFileJobs(
        bool rejectCompletion, ScanTerminalReason reason, string code)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long jobId = await jobs.EnqueueAsync(FileJobRequest(fileRevision: 1));
        int terminalAttempts = 0;
        ScanRepositoryProbe probe = new(scans)
        {
            Complete = async (evidence, time, token) =>
            {
                await fixture.ExecuteAsync("UPDATE scan_runs SET files_discovered = 1, files_processed = 1 WHERE id = $id;",
                    ("$id", evidence.Run.Id));
                return await FailFirstWriteAsync(() => scans.CompleteAsync(evidence, time, token));
            },
            Finish = (run, diagnosis, time, gaps, token, evidence) =>
                FailFirstWriteAsync(() => scans.FinishAsync(run, diagnosis, time, gaps, token, evidence)),
        };
        TestReader reader = new(_ => rejectCompletion ? null : new RootEnumerationRecord.Fatal(RootEnumerationFailure.RootAccessDenied));

        RootScanResult result = await CreateRunner(fixture.Factory, reader, probe)
            .RunAsync(1, ScanType.Reconciliation, TestTimeout);

        Assert.Equal(2, terminalAttempts);
        Assert.Equal(new ScanFinishResult(ScanStatus.Failed, reason), result.Finish);
        ScanRunSnapshot snapshot = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(ScanStatus.Failed, snapshot.Status);
        Assert.Equal(code, snapshot.ReasonCode);
        Assert.False(snapshot.VerifiedEnd);
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1));
        Assert.Equal(IndexRootStatus.Error, root.Status);
        Assert.Equal(code, root.LastError);
        Assert.Equal(0, await fixture.ScalarAsync("SELECT is_deleted FROM file_entries WHERE id = 1;"));
        Assert.Null(await jobs.ClaimNextAsync(Worker, StartTime, JobLease));
        Assert.Equal("cancelled", await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", jobId));

        async Task<ScanFinishResult> FailFirstWriteAsync(Func<Task<ScanFinishResult>> write)
        {
            if (++terminalAttempts != 1)
            {
                return await write();
            }

            await fixture.ExecuteAsync(BlockScanTerminalWrite);
            try
            {
                return await write();
            }
            finally
            {
                await fixture.ExecuteAsync(UnblockScanTerminalWrite);
            }
        }
    }

    [Fact]
    public async Task FailedTerminalWriteAndRetryLeaveCommittedProgressForRecovery()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1));
        await fixture.SeedContentAsync(1, "preservedterm");
        await fixture.ExecuteAsync(BlockScanTerminalWrite);
        TestReader reader = new(i => i switch
        {
            0 => Verified(root, "safe.txt"),
            <= 65 => new RootEnumerationRecord.Gap(RootEnumerationGap.ChildDenied),
            _ => null,
        });
        List<ScanTerminalReason> attempts = [];
        ScanRepositoryProbe probe = new(scans)
        {
            Finish = (run, reason, time, gaps, token, evidence) =>
            {
                attempts.Add(reason);
                return scans.FinishAsync(run, reason, time, gaps, token, evidence);
            },
        };
        RootScanRunner runner = CreateRunner(fixture.Factory, reader, probe);

        ScanRunWriteException failure = await Assert.ThrowsAsync<ScanRunWriteException>(
            () => runner.RunAsync(1, ScanType.Reconciliation, TestTimeout));

        Assert.IsType<SqliteException>(failure.InnerException);
        Assert.Equal(new[] { ScanTerminalReason.CoverageGaps, ScanTerminalReason.WriteFailed }, attempts);
        ScanRunSnapshot running = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(ScanStatus.Running, running.Status);
        Assert.Null(running.ReasonCode);
        Assert.Equal(new ScanProgress(65, 1, 64), running.Progress);
        Assert.Equal(64, running.GapCounts?[RootEnumerationGap.ChildDenied]);
        Assert.Equal(IndexRootStatus.Scanning, (await roots.GetByIdAsync(1))?.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scans.StartAsync(1, ScanType.Reconciliation, StartTime));
        object[][] entriesBeforeRecovery = await fixture.ReadRowsAsync(EntryRows);

        await fixture.ExecuteAsync(UnblockScanTerminalWrite);
        Assert.True(await scans.RecoverInterruptedAsync(1, StartTime.AddMinutes(1)));
        ScanRunSnapshot recovered = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(running.Id, recovered.Id);
        Assert.Equal(ScanStatus.Incomplete, recovered.Status);
        Assert.Equal("interrupted", recovered.ReasonCode);
        Assert.False(recovered.VerifiedEnd);
        Assert.Equal(running.Progress, recovered.Progress);
        Assert.Equal(running.GapCounts?.ToArray(), recovered.GapCounts?.ToArray());
        Assert.Equal(entriesBeforeRecovery, await fixture.ReadRowsAsync(EntryRows));
        Assert.Equal(1, await fixture.FtsMatchesAsync("preservedterm"));
    }

    [Fact]
    public async Task CancellationWhileWaitingToCompleteAVerifiedWalkDoesNotSweep()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        using CancellationTokenSource cancellation = new();
        ScanRepositoryProbe probe = new(scans)
        {
            Complete = async (evidence, time, token) =>
            {
                await using SqliteConnectionLease writer = await fixture.Factory.OpenWriterAsync(token);
                Task<ScanFinishResult> finishing = scans.CompleteAsync(evidence, time, token);
                Assert.False(finishing.IsCompleted);
                await cancellation.CancelAsync();
                return await finishing.WaitAsync(WriterWaitTimeout);
            },
        };
        RootScanResult result = await CreateRunner(fixture.Factory, new TestReader(_ => null), probe)
            .RunAsync(1, ScanType.Reconciliation, TestTimeout, cancellationToken: cancellation.Token);

        Assert.True(result.Collection.Enumeration.Exhausted);
        Assert.Equal(new ScanFinishResult(ScanStatus.Cancelled, ScanTerminalReason.Cancelled), result.Finish);
        ScanRunSnapshot snapshot = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal("cancelled", snapshot.ReasonCode);
        Assert.False(snapshot.VerifiedEnd);
        Assert.Equal(0, await fixture.ScalarAsync("SELECT is_deleted FROM file_entries WHERE id = 1;"));
    }

    [Theory]
    [InlineData(true, IndexRootStatus.Paused)]
    [InlineData(true, IndexRootStatus.Offline)]
    [InlineData(false, IndexRootStatus.Paused)]
    public async Task RootStateChangeBlocksCompletionWithoutTombstoning(bool enabled, IndexRootStatus status)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        ScanRepositoryProbe probe = new(scans)
        {
            Complete = async (evidence, time, token) =>
            {
                IndexRoot changed = Assert.IsType<IndexRoot>(await roots.UpdateStateAsync(1, enabled, status, time, token));
                object[][] entriesBefore = await fixture.ReadRowsAsync(EntryRows);
                ScanFinishResult finish = await scans.CompleteAsync(evidence, time, token);
                Assert.Equal(entriesBefore, await fixture.ReadRowsAsync(EntryRows));
                Assert.Equal(changed, await roots.GetByIdAsync(1, token));
                return finish;
            },
        };
        RootScanResult result = await CreateRunner(fixture.Factory, new TestReader(_ => null), probe)
            .RunAsync(1, ScanType.Reconciliation, TestTimeout);
        Assert.Equal(new ScanFinishResult(ScanStatus.Incomplete, ScanTerminalReason.ScanContextStale), result.Finish);
        Assert.Equal(0, await fixture.ScalarAsync("SELECT is_deleted FROM file_entries WHERE id = 1;"));
    }

    [Theory]
    [InlineData(ScanTerminalReason.CoverageGaps)]
    [InlineData(ScanTerminalReason.Cancelled)]
    [InlineData(ScanTerminalReason.RootMissing)]
    [InlineData(null)]
    public async Task ScanFinishAndRecoveryRejectTimestampsBeforeStart(ScanTerminalReason? reason)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        await fixture.ExecuteAsync("UPDATE index_roots SET last_error = 'synthetic root error' WHERE id = 1;");
        ScanRun scan = await scans.StartAsync(1, ScanType.Initial, StartTime);
        object[][] rootsBefore = await fixture.ReadRowsAsync(RootRows);
        object[][] entriesBefore = await fixture.ReadRowsAsync(EntryRows);
        object[][] scansBefore = await fixture.ReadRowsAsync(ScanRows);
        DateTimeOffset beforeStart = StartTime.AddMilliseconds(-1);

        InvalidOperationException error = reason is { } failure
            ? await Assert.ThrowsAsync<ScanClockRegressionException>(() => scans.FinishAsync(scan, failure, beforeStart))
            : await Assert.ThrowsAsync<InvalidOperationException>(() => scans.RecoverInterruptedAsync(1, beforeStart));

        Assert.Equal(reason.HasValue
            ? "The scan completion time precedes its start."
            : "The recovery time precedes the running scan's start.", error.Message);
        Assert.Equal(rootsBefore, await fixture.ReadRowsAsync(RootRows));
        Assert.Equal(entriesBefore, await fixture.ReadRowsAsync(EntryRows));
        Assert.Equal(scansBefore, await fixture.ReadRowsAsync(ScanRows));

        Assert.True(await scans.RecoverInterruptedAsync(1, StartTime));
        Assert.Equal("incomplete",
            await fixture.ScalarTextAsync("SELECT status FROM scan_runs WHERE id = $id;", scan.Id));
        Assert.Equal(UtcTimestamp.Format(StartTime),
            await fixture.ScalarTextAsync("SELECT completed_at FROM scan_runs WHERE id = $id;", scan.Id));
        Assert.Equal(entriesBefore, await fixture.ReadRowsAsync(EntryRows));
        ScanRun restarted = await scans.StartAsync(1, ScanType.Reconciliation, StartTime.AddSeconds(1));
        Assert.Equal(scan.Generation + 1, restarted.Generation);
    }

    [Fact]
    public async Task NonScanMutationsDoNotChangeFirstCreditsOrPreventVerifiedCompletion()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        SqliteFileEntryRepository entries = new(fixture.Factory);
        IndexRoot root = Assert.IsType<IndexRoot>(await new SqliteIndexRootRepository(fixture.Factory).GetByIdAsync(1));
        ScanRepositoryProbe probe = new(scans)
        {
            Complete = async (evidence, time, token) =>
            {
                await entries.TombstoneAsync(1, "seen.txt", time, token);
                await entries.UpsertAsync(1, Observation("late1.txt", evidence.Run.Generation), token);
                await entries.UpsertAsync(1, Observation("late2.txt", evidence.Run.Generation), token);
                return await scans.CompleteAsync(evidence, time, token);
            },
        };
        RootScanResult result = await CreateRunner(fixture.Factory, new TestReader(i => i == 0 ? Verified(root, "seen.txt") : null), probe)
            .RunAsync(1, ScanType.Reconciliation, TestTimeout);

        Assert.Equal(ScanStatus.Completed, result.Finish.Status);
        Assert.Equal(new ScanProgress(1, 1, 0), (await scans.GetLatestAsync(1))?.Progress);
        Assert.True(Assert.IsType<FileEntry>(await entries.GetByPathAsync(1, "seen.txt")).IsDeleted);
        Assert.Equal(new[] { "late1.txt", "late2.txt" },
            (await entries.ListChildrenAsync(1, "", null, 10)).Select(entry => entry.RelativePath));
        Assert.True(Assert.IsType<FileEntry>(await entries.GetByIdAsync(1, 1)).IsDeleted);
    }

    [Theory]
    [InlineData(true, ScanStatus.Completed)]
    [InlineData(false, ScanStatus.Incomplete)]
    public async Task ZeroObservationsRequireVerifiedExhaustion(bool exhausted, ScanStatus status)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        TestReader reader = new(_ => exhausted ? null : new RootEnumerationRecord.Fatal(RootEnumerationFailure.NativeIoFailed));
        RootScanResult result = await CreateRunner(fixture.Factory, reader).RunAsync(1, ScanType.Initial, TestTimeout);
        ScanRunSnapshot snapshot = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(status, result.Finish.Status);
        Assert.Equal(status, snapshot.Status);
        Assert.Equal(new ScanProgress(0, 0, 0), snapshot.Progress);
        Assert.Equal(exhausted, snapshot.VerifiedEnd);
        Assert.Equal(exhausted ? 1 : 0, await fixture.ScalarAsync("SELECT is_deleted FROM file_entries WHERE id = 1;"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InconsistentDurableCountsOrGapsPreventCompletion(bool persistedGap)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        ScanRepositoryProbe probe = new(scans)
        {
            Complete = async (evidence, time, token) =>
            {
                await fixture.ExecuteAsync(persistedGap
                    ? "INSERT INTO scan_run_gaps VALUES ($id, 'child_denied', 1);"
                    : "UPDATE scan_runs SET files_discovered = 1, files_processed = 1 WHERE id = $id;",
                    ("$id", evidence.Run.Id));
                return await scans.CompleteAsync(evidence, time, token);
            },
        };
        RootScanResult result = await CreateRunner(fixture.Factory, new TestReader(_ => null), probe)
            .RunAsync(1, ScanType.Manual, TestTimeout);

        Assert.Equal(new ScanFinishResult(ScanStatus.Failed, ScanTerminalReason.ProgressMismatch), result.Finish);
        Assert.False(Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1)).VerifiedEnd);
        Assert.Equal(0, await fixture.ScalarAsync("SELECT is_deleted FROM file_entries WHERE id = 1;"));
        Assert.Equal("error", await fixture.ScalarTextAsync("SELECT status FROM index_roots WHERE id = 1;"));
    }

    [Fact]
    public async Task CompletionRequiresTheSameBoundRunAndCannotBeReplayed()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        ScanRepositoryProbe probe = new(scans)
        {
            Complete = async (evidence, time, token) =>
            {
                ScanRun run = evidence.Run;
                await fixture.ExecuteAsync("UPDATE scan_runs SET correlation_id = $correlation WHERE id = $id;",
                    ("$id", run.Id), ("$correlation", Guid.NewGuid().ToString("D")));
                ScanFinishResult stale = new(null, ScanTerminalReason.ScanContextStale);
                Assert.Equal(stale, await scans.CompleteAsync(evidence, time, token));
                Assert.Equal(ScanCheckpointOutcome.Stale, await scans.RecordGapsAsync(run, GapCounts(), token));
                Assert.Equal(ScanStatus.Running, (await scans.GetLatestAsync(1, token))?.Status);
                Assert.Equal(0, await fixture.ScalarAsync("SELECT is_deleted FROM file_entries WHERE id = 1;"));

                await fixture.ExecuteAsync("UPDATE scan_runs SET expected_policy_revision = NULL, correlation_id = NULL WHERE id = $id;",
                    ("$id", run.Id));
                Assert.Equal(stale, await scans.CompleteAsync(evidence, time, token));
                Assert.Equal(0, await fixture.ScalarAsync("SELECT is_deleted FROM file_entries WHERE id = 1;"));

                await fixture.ExecuteAsync("UPDATE scan_runs SET expected_policy_revision = $policy, correlation_id = $correlation WHERE id = $id;",
                    ("$id", run.Id), ("$policy", run.ExpectedPolicyRevision), ("$correlation", run.CorrelationId.ToString("D")));
                ScanFinishResult finish = await scans.CompleteAsync(evidence, time, token);
                await scans.StartAsync(1, ScanType.Reconciliation, time, token);
                Assert.Equal(stale, await scans.CompleteAsync(evidence, time, token));
                Assert.Equal(ScanCheckpointOutcome.Stale, await scans.RecordGapsAsync(run, GapCounts(), token));
                Assert.Equal(ScanStatus.Running, (await scans.GetLatestAsync(1, token))?.Status);
                return finish;
            },
        };
        RootScanResult result = await CreateRunner(fixture.Factory, new TestReader(_ => null), probe)
            .RunAsync(1, ScanType.Manual, TestTimeout);
        Assert.Equal(ScanStatus.Completed, result.Finish.Status);
    }

    [Fact]
    public async Task NarrowingAnExclusionAfterTheWalkPreventsSweepingNewlyEligibleEntries()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexRootRepository roots = new(fixture.Factory);
        SqliteScanRunRepository scans = new(fixture.Factory);
        IndexRoot root = await roots.ReplaceExclusionsAsync(1, 1, [new("one.txt", false)], StartTime);
        ScanRepositoryProbe probe = new(scans)
        {
            Complete = async (evidence, time, token) =>
            {
                await roots.ReplaceExclusionsAsync(1, root.PolicyRevision, [], time, token);
                return await scans.CompleteAsync(evidence, time, token);
            },
        };
        RootScanResult result = await CreateRunner(fixture.Factory,
                new TestReader(i => i == 0 ? new RootEnumerationRecord.PolicySkip() : null), probe)
            .RunAsync(1, ScanType.Reconciliation, TestTimeout);

        Assert.True(result.Collection.Enumeration.Exhausted);
        Assert.Equal(new ScanFinishResult(ScanStatus.Incomplete, ScanTerminalReason.PolicyChanged), result.Finish);
        Assert.Equal(1, await fixture.ScalarAsync(
            "SELECT count(*) FROM file_entries WHERE id = 1 AND is_deleted = 0 AND indexing_status = 'pending';"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GapCheckpointsAreCumulativeAndTheirTailSurvivesATerminalPolicyChange(bool changePolicy)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexRootRepository roots = new(fixture.Factory);
        SqliteScanRunRepository scans = new(fixture.Factory);
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1));
        TestClock clock = new(StartTime);
        TestReader reader = new(i => i switch
        {
            0 or 1 => Verified(root, "First.txt"),
            2 => Verified(root, "first.txt"),
            3 => new RootEnumerationRecord.Gap(RootEnumerationGap.ReparseNotFollowed),
            4 => new RootEnumerationRecord.Gap(RootEnumerationGap.PlaceholderSkipped),
            <= 65 => new RootEnumerationRecord.Gap(RootEnumerationGap.ChildDenied),
            66 => new RootEnumerationRecord.Gap(RootEnumerationGap.ChildDenied),
            67 => Verified(root, "safe"),
            _ => null,
        });
        int checkpoints = 0;
        ScanRepositoryProbe probe = new(scans)
        {
            Checkpoint = async (run, gaps, token) =>
            {
                checkpoints++;
                long before = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1, token)).IndexRevision;
                Assert.Equal(ScanCheckpointOutcome.Recorded, await scans.RecordGapsAsync(run, gaps, token));
                Assert.Equal(ScanCheckpointOutcome.Recorded, await scans.RecordGapsAsync(run, gaps, token));
                Assert.Equal(ScanCheckpointOutcome.Recorded, await scans.RecordGapsAsync(run, GapCounts(), token));
                ScanRunSnapshot active = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1, token));
                Assert.Equal(ScanStatus.Running, active.Status);
                Assert.Equal(new ScanProgress(65, 1, 64), active.Progress);
                Assert.Equal(66, reader.Reads);
                Assert.Equal(before, (await roots.GetByIdAsync(1, token))?.IndexRevision);
                return ScanCheckpointOutcome.Recorded;
            },
        };
        SqliteFileEntryRepository entries = new(fixture.Factory);
        TestScanRepository writer = new(entries.IsScanContextCurrentAsync, async (context, observation, token) =>
        {
            ScanObservationResult written = await entries.UpsertFromScanAsync(context, observation, token);
            if (changePolicy && observation.RelativePath == "safe")
            {
                await roots.ReplaceExclusionsAsync(1, root.PolicyRevision, [new("elsewhere", true)], StartTime, token);
                clock.Advance(TimeSpan.FromSeconds(1));
            }

            return written;
        });
        RootScanRunner runner = new(probe, new(new(roots, reader, clock, RootEnumerationLimits.MaximumDepth), writer, clock), clock);
        RootScanResult result = await runner.RunAsync(1, ScanType.Reconciliation, TestTimeout);
        await fixture.ReopenAsync();
        ScanRunSnapshot snapshot = Assert.IsType<ScanRunSnapshot>(await new SqliteScanRunRepository(fixture.Factory).GetLatestAsync(1));

        Assert.Equal(1, checkpoints);
        Assert.Equal(new ScanFinishResult(ScanStatus.Incomplete,
            changePolicy ? ScanTerminalReason.PolicyChanged : ScanTerminalReason.CoverageGaps), result.Finish);
        Assert.Equal(new ScanProgress(67, 2, 65), snapshot.Progress);
        Assert.Equal(new Dictionary<RootEnumerationGap, long>
        {
            [RootEnumerationGap.NormalizedPathConflict] = 1,
            [RootEnumerationGap.ReparseNotFollowed] = 1,
            [RootEnumerationGap.PlaceholderSkipped] = 1,
            [RootEnumerationGap.ChildDenied] = 62,
        }.OrderBy(pair => pair.Key), snapshot.GapCounts?.OrderBy(pair => pair.Key));
        Assert.Equal(new[] { "First.txt", "one.txt", "safe" },
            (await new SqliteFileEntryRepository(fixture.Factory).ListChildrenAsync(1, "", null, 10)).Select(entry => entry.RelativePath));
    }

    [Fact]
    public async Task CheckpointForARemovedRegistrationIsStale()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexRootRepository roots = new(fixture.Factory);
        SqliteScanRunRepository scans = new(fixture.Factory);
        ScanRepositoryProbe probe = new(scans)
        {
            Checkpoint = async (run, gaps, token) =>
            {
                Assert.True(await roots.RemoveAsync(1, token));
                return await scans.RecordGapsAsync(run, gaps, token);
            },
        };
        TestReader reader = new(i => i < 64 ? new RootEnumerationRecord.Gap(RootEnumerationGap.ChildDenied) : null);
        RootScanResult result = await CreateRunner(fixture.Factory, reader, probe)
            .RunAsync(1, ScanType.Reconciliation, TestTimeout);

        Assert.Equal(RootEnumerationFailure.ScanContextStale, result.Collection.Enumeration.Failure);
        Assert.Equal(new ScanFinishResult(null, ScanTerminalReason.RootNotFound), result.Finish);
        Assert.Null(await scans.GetLatestAsync(1));
        Assert.Equal(0, await fixture.ScalarAsync("SELECT count(*) FROM scan_run_gaps;"));
    }

    [Theory]
    [InlineData(RootEnumerationFailure.RootMissing, "root_missing")]
    [InlineData(RootEnumerationFailure.RootAccessDenied, "root_access_denied")]
    public async Task RootFailureDoesNotSweepOrPurgePreviouslyIndexedRows(RootEnumerationFailure failure, string code)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        await fixture.SeedContentAsync(1, "preservedterm");
        DateTimeOffset previousSuccess = StartTime.AddDays(-1);
        await fixture.ExecuteAsync("UPDATE index_roots SET last_scan_at = $previous WHERE id = 1;",
            ("$previous", UtcTimestamp.Format(previousSuccess)));
        object[][] entriesBefore = await fixture.ReadRowsAsync(EntryRows);

        RootScanResult result = await CreateRunner(fixture.Factory, new TestReader(_ => new RootEnumerationRecord.Fatal(failure)))
            .RunAsync(1, ScanType.Reconciliation, TestTimeout);

        Assert.Equal(ScanStatus.Failed, result.Finish.Status);
        ScanRunSnapshot snapshot = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(code, snapshot.ReasonCode);
        Assert.False(snapshot.VerifiedEnd);
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(1));
        Assert.Equal(IndexRootStatus.Error, root.Status);
        Assert.Equal(code, root.LastError);
        Assert.Equal(previousSuccess, root.LastScanAt);
        Assert.Equal(entriesBefore, await fixture.ReadRowsAsync(EntryRows));
        Assert.Equal(1, await fixture.FtsMatchesAsync("preservedterm"));
    }

    [Fact]
    public async Task ScanCannotStartWhenRootIsMissingDisabledOrAlreadyHasAnActiveRun()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);

        ScanRun active = await scans.StartAsync(1, ScanType.Initial, StartTime);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => scans.StartAsync(1, ScanType.Manual, StartTime.AddMinutes(1)));
        await fixture.ExecuteAsync("UPDATE index_roots SET enabled = 0 WHERE id = 2;");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => scans.StartAsync(2, ScanType.Initial, StartTime));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => scans.StartAsync(3, ScanType.Initial, StartTime));
        Assert.Null(await scans.GetLatestAsync(3));

        await scans.FinishAsync(active, ScanTerminalReason.Cancelled, StartTime.AddMinutes(1));
    }

    [Fact]
    public async Task InterruptedScanRecoversWithoutTombstoningAndCanBeRestarted()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        await fixture.ExecuteAsync("UPDATE index_roots SET last_scan_at = '2025-12-31T00:00:00.000Z' WHERE id = 1;");
        ScanRun interrupted = await scans.StartAsync(1, ScanType.Initial, StartTime);

        Assert.True(await scans.RecoverInterruptedAsync(1, StartTime.AddMinutes(1)));
        Assert.Equal("incomplete",
            await fixture.ScalarTextAsync("SELECT status FROM scan_runs WHERE id = $id;", interrupted.Id));
        Assert.Equal("ready", await fixture.ScalarTextAsync("SELECT status FROM index_roots WHERE id = 1;"));
        Assert.Equal("interrupted", await fixture.ScalarTextAsync("SELECT last_error FROM index_roots WHERE id = 1;"));
        Assert.Equal(2, await fixture.ScalarAsync("SELECT index_revision FROM index_roots WHERE id = 1;"));
        Assert.Equal(0, await fixture.ScalarAsync("SELECT is_deleted FROM file_entries WHERE id = 1;"));
        Assert.False(await scans.RecoverInterruptedAsync(1, StartTime.AddMinutes(2)));

        ScanRun restarted = await scans.StartAsync(1, ScanType.Reconciliation, StartTime.AddMinutes(2));
        Assert.Equal(interrupted.Generation + 1, restarted.Generation);
        await scans.FinishAsync(restarted, ScanTerminalReason.Cancelled, StartTime.AddMinutes(3));
    }

    [Fact]
    public async Task ActiveJobsDeduplicateAndAreClaimedByPriority()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long lowId = await jobs.EnqueueAsync(JobRequest("low", 10));
        long highId = await jobs.EnqueueAsync(JobRequest("high", 90));
        long duplicateId = await jobs.EnqueueAsync(JobRequest("high", 20));

        Assert.Equal(highId, duplicateId);
        Assert.Equal(2, await fixture.ScalarAsync("SELECT count(*) FROM index_jobs WHERE status = 'queued';"));

        IndexJob? first = await jobs.ClaimNextAsync("worker-a", StartTime, TimeSpan.FromMinutes(1));
        Assert.NotNull(first);
        Assert.Equal(highId, first.Id);
        Assert.Equal(1, first.Attempts);
        Assert.Equal("worker-a", first.LeaseOwner);
        Assert.Equal(StartTime.AddMinutes(1), first.LeaseUntil);

        await jobs.CompleteAsync(first.Id, "worker-a", first.Attempts, StartTime.AddSeconds(30));
        IndexJob? second = await jobs.ClaimNextAsync("worker-b", StartTime.AddMinutes(1), TimeSpan.FromMinutes(1));
        Assert.NotNull(second);
        Assert.Equal(lowId, second.Id);
    }

    [Fact]
    public async Task ConcurrentClaimsReturnEachReadyJobAtMostOnce()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long id = await jobs.EnqueueAsync(JobRequest("only-job", 50));

        Task<IndexJob?>[] claims;
        await using (SqliteConnectionLease heldWriter = await fixture.Factory.OpenWriterAsync())
        {
            claims = Enumerable.Range(0, 8)
                .Select(index => jobs.ClaimNextAsync($"worker-{index}", StartTime, TimeSpan.FromMinutes(1)))
                .ToArray();
            Assert.All(claims, claim => Assert.False(claim.IsCompleted));
        }

        IndexJob?[] results = await Task.WhenAll(claims);

        IndexJob claimed = Assert.Single(results, result => result is not null)!;
        Assert.Equal(id, claimed.Id);
        Assert.Equal(1, claimed.Attempts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpiredLeasesRecoverAndRetriesStopAtTheConfiguredAttemptLimit(bool expireFinalAttempt)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long id = await jobs.EnqueueAsync(JobRequest("retry", 50));
        IndexJob first = await ClaimJobAsync(jobs, StartTime);
        DateTimeOffset retryAt = StartTime.AddMinutes(2);
        await jobs.RetryAsync(id, Worker, first.Attempts, StartTime.AddSeconds(30), retryAt, "synthetic_code");
        Assert.Null(await jobs.ClaimNextAsync(Worker, retryAt.AddMilliseconds(-1), JobLease));
        IndexJob second = await ClaimJobAsync(jobs, retryAt);
        Assert.Equal(id, second.Id);
        Assert.Equal(2, second.Attempts);

        DateTimeOffset secondExpiry = retryAt + JobLease;
        Assert.Equal(0, await jobs.RecoverExpiredLeasesAsync(secondExpiry.AddMilliseconds(-1)));
        Assert.Equal(1, await jobs.RecoverExpiredLeasesAsync(secondExpiry));
        await AssertJobTransitionAsync(fixture, id, "queued", second.Attempts, null, "synthetic_code");
        Assert.Equal(UtcTimestamp.Format(secondExpiry),
            await fixture.ScalarTextAsync("SELECT next_attempt_at FROM index_jobs WHERE id = $id;", id));

        IndexJob final = await ClaimJobAsync(jobs, secondExpiry);
        Assert.Equal(id, final.Id);
        Assert.Equal(SqliteIndexJobRepository.MaximumAttempts, final.Attempts);
        DateTimeOffset finalExpiry = secondExpiry + JobLease;
        DateTimeOffset failedAt;
        string expectedError;
        if (expireFinalAttempt)
        {
            failedAt = finalExpiry;
            expectedError = "lease_expired";
            Assert.Equal(1, await jobs.RecoverExpiredLeasesAsync(failedAt));
        }
        else
        {
            failedAt = finalExpiry.AddSeconds(-1);
            expectedError = "synthetic_final_failure";
            await jobs.RetryAsync(id, Worker, final.Attempts, failedAt, failedAt, expectedError);
        }

        await AssertJobTransitionAsync(fixture, id, "failed", final.Attempts, failedAt, expectedError);
        Assert.Equal(0, await jobs.RecoverExpiredLeasesAsync(finalExpiry));
        Assert.Null(await jobs.ClaimNextAsync(Worker, finalExpiry, JobLease));
    }

    [Fact]
    public async Task SubmillisecondClaimsDoNotMutateJobsAndOneMillisecondIsValid()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long expiredId = await jobs.EnqueueAsync(JobRequest("expire", 10));
        Assert.Equal(expiredId, (await ClaimJobAsync(jobs, StartTime)).Id);
        long dueId = await jobs.EnqueueAsync(JobRequest("due", 50));
        DateTimeOffset storedStart = StartTime + JobLease;
        DateTimeOffset claimAt = storedStart.AddTicks(7_500);
        object[][] before = await fixture.ReadRowsAsync(JobRows);

        foreach (TimeSpan duration in new[] { TimeSpan.Zero, TimeSpan.FromTicks(5_000) })
        {
            ArgumentOutOfRangeException error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => jobs.ClaimNextAsync(Worker, claimAt, duration));
            Assert.Equal("leaseDuration", error.ParamName);
            Assert.Equal(before, await fixture.ReadRowsAsync(JobRows));
        }

        IndexJob claimed = Assert.IsType<IndexJob>(
            await jobs.ClaimNextAsync(Worker, claimAt, TimeSpan.FromMilliseconds(1)));
        Assert.Equal(dueId, claimed.Id);
        DateTimeOffset expiresAt = storedStart.AddMilliseconds(1);
        Assert.Equal(expiresAt, claimed.LeaseUntil);
        object[][] runningRows = await fixture.ReadRowsAsync(JobRows);
        InvalidOperationException expired = await Assert.ThrowsAsync<InvalidOperationException>(
            () => jobs.CompleteAsync(dueId, Worker, claimed.Attempts, expiresAt));
        Assert.Equal(InvalidLeaseMessage, expired.Message);
        Assert.Equal(runningRows, await fixture.ReadRowsAsync(JobRows));

        await jobs.CompleteAsync(dueId, Worker, claimed.Attempts, storedStart);
        await AssertJobTransitionAsync(fixture, dueId, "completed", claimed.Attempts, storedStart, null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerTransitionsRequireTheCurrentAttemptAndTimeWithinItsLease(bool retry)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long id = await jobs.EnqueueAsync(JobRequest("lease-window", 50));
        IndexJob first = await ClaimJobAsync(jobs, StartTime);
        DateTimeOffset reclaimedAt = StartTime + JobLease;
        IndexJob reclaimed = await ClaimJobAsync(jobs, reclaimedAt);
        Assert.Equal(id, reclaimed.Id);
        Assert.Equal(first.Attempts + 1, reclaimed.Attempts);
        DateTimeOffset expiresAt = reclaimedAt + JobLease;
        object[][] before = await fixture.ReadRowsAsync(JobRows);
        (string Owner, int Attempt, DateTimeOffset Time)[] rejected =
        [
            ("other-worker", reclaimed.Attempts, reclaimedAt),
            (Worker, first.Attempts, reclaimedAt),
            (Worker, reclaimed.Attempts, expiresAt),
            (Worker, reclaimed.Attempts, reclaimedAt.AddMilliseconds(-1)),
        ];

        foreach ((string owner, int attempt, DateTimeOffset time) in rejected)
        {
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => TransitionAsync(owner, attempt, time));
            Assert.Equal(InvalidLeaseMessage, error.Message);
            Assert.Equal(before, await fixture.ReadRowsAsync(JobRows));
        }

        DateTimeOffset validAt = expiresAt.AddMilliseconds(-1);
        await TransitionAsync(Worker, reclaimed.Attempts, validAt);
        await AssertJobTransitionAsync(
            fixture, id, retry ? "queued" : "completed", reclaimed.Attempts, retry ? null : validAt, null);
        if (retry)
        {
            Assert.Equal(UtcTimestamp.Format(validAt),
                await fixture.ScalarTextAsync("SELECT next_attempt_at FROM index_jobs WHERE id = $id;", id));
        }

        Task TransitionAsync(string owner, int attempt, DateTimeOffset time) => retry
            ? jobs.RetryAsync(id, owner, attempt, time, time)
            : jobs.CompleteAsync(id, owner, attempt, time);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(SqliteIndexJobRepository.MaximumAttempts)]
    public async Task RetryRejectsSchedulesBeforeFailureWithoutChangingTheLease(int attempt)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long id = await jobs.EnqueueAsync(JobRequest("backwards-retry", 50));
        IndexJob claimed = await ClaimAttemptAsync(jobs, attempt);
        DateTimeOffset failedAt = StartTime.AddMinutes(attempt - 1).AddSeconds(10);
        object[][] before = await fixture.ReadRowsAsync(JobRows);

        ArgumentOutOfRangeException error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => jobs.RetryAsync(id, Worker, claimed.Attempts, failedAt, failedAt.AddMilliseconds(-1)));

        Assert.Equal("nextAttemptAt", error.ParamName);
        Assert.Equal(before, await fixture.ReadRowsAsync(JobRows));
    }

    [Theory]
    [InlineData("file-revision", 1)]
    [InlineData("tombstone", 1)]
    [InlineData("policy-revision", 1)]
    [InlineData("file-revision", SqliteIndexJobRepository.MaximumAttempts)]
    public async Task RetryCancelsStaleWorkEvenOnTheFinalAttempt(string staleness, int attempt)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long id = await jobs.EnqueueAsync(staleness == "policy-revision"
            ? JobRequest("stale-retry", 50)
            : FileJobRequest(fileRevision: 1));
        IndexJob claimed = await ClaimAttemptAsync(jobs, attempt);
        DateTimeOffset failedAt = StartTime.AddMinutes(attempt - 1).AddSeconds(10);
        await fixture.ExecuteAsync(staleness switch
        {
            "file-revision" => "UPDATE file_entries SET revision = 2 WHERE id = 1;",
            "tombstone" => "UPDATE file_entries SET is_deleted = 1, deleted_at = $timestamp WHERE id = 1;",
            "policy-revision" => "UPDATE index_roots SET policy_revision = 2 WHERE id = 1;",
            _ => throw new ArgumentOutOfRangeException(nameof(staleness)),
        }, ("$timestamp", UtcTimestamp.Format(failedAt)));

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => jobs.RetryAsync(id, Worker, claimed.Attempts, failedAt, failedAt.AddMinutes(1), "synthetic_retry"));

        Assert.Equal("The job's root, policy, or file revision changed while it ran; the stale job was cancelled.",
            error.Message);
        await AssertJobTransitionAsync(fixture, id, "cancelled", attempt, failedAt, "synthetic_retry");
        Assert.Equal(UtcTimestamp.Format(StartTime.AddMinutes(attempt - 1)),
            await fixture.ScalarTextAsync("SELECT next_attempt_at FROM index_jobs WHERE id = $id;", id));
    }

    [Fact]
    public async Task ScanProgressAndJobSchedulesAndLeasesSurviveReopen()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        SqliteFileEntryRepository entries = new(fixture.Factory);
        DateTimeOffset previousSuccess = StartTime.AddDays(-1);
        await fixture.ExecuteAsync("UPDATE index_roots SET last_scan_at = $previous WHERE id = 1;",
            ("$previous", UtcTimestamp.Format(previousSuccess)));
        ScanRun scan = await scans.StartAsync(1, ScanType.Initial, StartTime);
        FileEntryObservation observation = Observation(@"folder\one.txt", scan.Generation) with { VolumeFileIdentity = "synthetic-id" };
        Assert.True((await entries.UpsertFromScanAsync(new(scan), observation)).FirstObservation);
        Assert.Equal(ScanCheckpointOutcome.Recorded, await scans.RecordGapsAsync(scan, GapCounts(2)));
        long retryId = await jobs.EnqueueAsync(JobRequest("scheduled-retry", 50));
        IndexJob retry = await ClaimJobAsync(jobs, StartTime);
        Assert.Equal(retryId, retry.Id);
        DateTimeOffset claimAt = StartTime.AddSeconds(10);
        await jobs.RetryAsync(retryId, Worker, retry.Attempts, claimAt, StartTime.AddMinutes(10), "synthetic_retry");
        long leasedId = await jobs.EnqueueAsync(JobRequest("leased", 50));
        IndexJob leased = await ClaimJobAsync(jobs, claimAt);
        Assert.Equal(leasedId, leased.Id);
        object[][] scansBefore = await fixture.ReadRowsAsync(ScanRows);
        object[][] jobsBefore = await fixture.ReadRowsAsync(JobRows);
        object[][] entriesBefore = await fixture.ReadRowsAsync(EntryRows);

        await fixture.ReopenAsync();

        Assert.Equal(scansBefore, await fixture.ReadRowsAsync(ScanRows));
        Assert.Equal(jobsBefore, await fixture.ReadRowsAsync(JobRows));
        Assert.Empty(fixture.UpgradeBackups());
        scans = new SqliteScanRunRepository(fixture.Factory);
        jobs = new SqliteIndexJobRepository(fixture.Factory);
        ScanRunSnapshot running = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(ScanStatus.Running, running.Status);
        Assert.Equal(scan.Id, running.Id);
        Assert.Equal(scan.CorrelationId, running.CorrelationId);
        Assert.Equal(StartTime, running.StartedAt);
        Assert.Null(running.CompletedAt);
        Assert.Equal(new ScanProgress(3, 1, 2), running.Progress);
        Assert.Equal(new KeyValuePair<RootEnumerationGap, long>(RootEnumerationGap.ChildDenied, 2),
            Assert.Single(Assert.IsAssignableFrom<IReadOnlyDictionary<RootEnumerationGap, long>>(running.GapCounts)));
        DateTimeOffset recoveredAt = claimAt + JobLease;
        Assert.True(await scans.RecoverInterruptedAsync(1, recoveredAt));
        Assert.False(await scans.RecoverInterruptedAsync(1, recoveredAt.AddSeconds(1)));
        ScanRunSnapshot recovered = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(ScanStatus.Incomplete, recovered.Status);
        Assert.Equal("interrupted", recovered.ReasonCode);
        Assert.Equal(recoveredAt, recovered.CompletedAt);
        Assert.Equal(running.Progress, recovered.Progress);
        Assert.Equal(running.GapCounts?.ToArray(), recovered.GapCounts?.ToArray());
        Assert.Equal(previousSuccess, (await new SqliteIndexRootRepository(fixture.Factory).GetByIdAsync(1))?.LastScanAt);
        Assert.Equal(entriesBefore, await fixture.ReadRowsAsync(EntryRows));
        ScanRun next = await scans.StartAsync(1, ScanType.Reconciliation, recoveredAt);
        Assert.Equal(scan.Generation + 1, next.Generation);

        IndexJob reclaimed = await ClaimJobAsync(jobs, recoveredAt, "new-worker");
        Assert.Equal(leasedId, reclaimed.Id);
        Assert.Equal(leased.Attempts + 1, reclaimed.Attempts);
        InvalidOperationException formerLease = await Assert.ThrowsAsync<InvalidOperationException>(
            () => jobs.CompleteAsync(leasedId, Worker, leased.Attempts, recoveredAt));
        Assert.Equal(InvalidLeaseMessage, formerLease.Message);
    }

    [Fact]
    public async Task FailedClaimRollsBackExpiryRecoveryAndStaleQueueCancellation()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long expiredId = await jobs.EnqueueAsync(JobRequest("expired-current", 50, rootId: 2));
        IndexJob expired = await ClaimJobAsync(jobs, StartTime);
        long staleId = await jobs.EnqueueAsync(FileJobRequest(fileRevision: 1));
        await fixture.ExecuteAsync("UPDATE file_entries SET revision = 2 WHERE id = 1;");
        object[][] before = await fixture.ReadRowsAsync(JobRows);
        DateTimeOffset now = StartTime + JobLease;
        await fixture.ExecuteAsync(
            """
            CREATE TRIGGER lfi_test_abort_claim
            BEFORE UPDATE OF status ON index_jobs
            WHEN OLD.status = 'queued' AND NEW.status = 'running'
            BEGIN
                SELECT RAISE(ABORT, 'synthetic claim failure');
            END;
            """);

        SqliteException error = await Assert.ThrowsAsync<SqliteException>(
            () => jobs.ClaimNextAsync(Worker, now, JobLease));

        Assert.Contains("synthetic claim failure", error.Message);
        Assert.Equal(before, await fixture.ReadRowsAsync(JobRows));
        await fixture.ExecuteAsync("DROP TRIGGER lfi_test_abort_claim;");

        IndexJob reclaimed = await ClaimJobAsync(jobs, now);
        Assert.Equal(expiredId, reclaimed.Id);
        Assert.Equal(expired.Attempts + 1, reclaimed.Attempts);
        await AssertJobTransitionAsync(fixture, staleId, "cancelled", 0, now, null);
    }

    [Fact]
    public async Task FailedStaleExpiryCancellationRollsBackPublicLeaseRecovery()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long currentId = await jobs.EnqueueAsync(JobRequest("expired-current", 50, rootId: 2));
        IndexJob current = await ClaimJobAsync(jobs, StartTime);
        Assert.Equal(currentId, current.Id);
        long staleId = await jobs.EnqueueAsync(FileJobRequest(fileRevision: 1));
        IndexJob stale = await ClaimJobAsync(jobs, StartTime);
        Assert.Equal(staleId, stale.Id);
        await fixture.ExecuteAsync("UPDATE file_entries SET revision = 2 WHERE id = 1;");
        object[][] before = await fixture.ReadRowsAsync(JobRows);
        DateTimeOffset now = StartTime + JobLease;
        await fixture.ExecuteAsync(
            """
            CREATE TRIGGER lfi_test_abort_stale_expiry
            BEFORE UPDATE OF status ON index_jobs
            WHEN OLD.status = 'running' AND NEW.status = 'cancelled'
            BEGIN
                SELECT RAISE(ABORT, 'synthetic expiry failure');
            END;
            """);

        SqliteException error = await Assert.ThrowsAsync<SqliteException>(() => jobs.RecoverExpiredLeasesAsync(now));

        Assert.Contains("synthetic expiry failure", error.Message);
        Assert.Equal(before, await fixture.ReadRowsAsync(JobRows));
        await fixture.ExecuteAsync("DROP TRIGGER lfi_test_abort_stale_expiry;");

        Assert.Equal(2, await jobs.RecoverExpiredLeasesAsync(now));
        await AssertJobTransitionAsync(fixture, currentId, "queued", current.Attempts, null, null);
        Assert.Equal(UtcTimestamp.Format(now),
            await fixture.ScalarTextAsync("SELECT next_attempt_at FROM index_jobs WHERE id = $id;", currentId));
        await AssertJobTransitionAsync(fixture, staleId, "cancelled", stale.Attempts, now, null);
    }

    [Fact]
    public async Task CancellationReleasesLeaseAndInvalidLeaseTransitionsFail()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long id = await jobs.EnqueueAsync(JobRequest("cancel", 50));
        IndexJob? job = await jobs.ClaimNextAsync("worker-a", StartTime, TimeSpan.FromMinutes(1));
        Assert.NotNull(job);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => jobs.CompleteAsync(id, "worker-b", job.Attempts, StartTime.AddSeconds(10)));
        await jobs.CancelAsync(id, StartTime.AddSeconds(10));

        Assert.Equal("cancelled", await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", id));
        Assert.Equal(0, await fixture.ScalarAsync(
            "SELECT count(*) FROM index_jobs WHERE id = $id AND lease_owner IS NOT NULL AND lease_until IS NOT NULL;",
            id));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => jobs.CompleteAsync(id, "worker-a", job.Attempts, StartTime.AddSeconds(20)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.CancelAsync(id, StartTime.AddSeconds(20)));
    }

    [Theory]
    [InlineData("start-scan")]
    [InlineData("record-progress")]
    [InlineData("finish-scan")]
    [InlineData("recover-scan")]
    [InlineData("enqueue")]
    [InlineData("claim")]
    [InlineData("complete")]
    [InlineData("retry")]
    [InlineData("cancel")]
    [InlineData("recover-expiry")]
    public async Task MutationWaitingForWriterLeaseHonorsCancellation(string operation)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        IScanRunRepository scans = new SqliteScanRunRepository(fixture.Factory);
        IIndexJobRepository jobs = new SqliteIndexJobRepository(fixture.Factory);
        ScanRun scan = await scans.StartAsync(1, ScanType.Initial, StartTime);
        long id = await jobs.EnqueueAsync(JobRequest("running", 50));
        IndexJob running = Assert.IsType<IndexJob>(await jobs.ClaimNextAsync(Worker, StartTime, JobLease));
        Assert.Equal(id, running.Id);
        await jobs.EnqueueAsync(JobRequest("queued", 50));
        DateTimeOffset now = StartTime.AddSeconds(10);
        DateTimeOffset expiry = StartTime + JobLease;

        await using (SqliteConnectionLease writer = await fixture.Factory.OpenWriterAsync())
        {
            object[][] rootsBefore = await fixture.ReadRowsAsync(RootRows);
            object[][] entriesBefore = await fixture.ReadRowsAsync(EntryRows);
            object[][] scansBefore = await fixture.ReadRowsAsync(ScanRows);
            object[][] jobsBefore = await fixture.ReadRowsAsync(JobRows);
            using CancellationTokenSource cancellation = new();
            CancellationToken token = cancellation.Token;
            Task mutation = operation switch
            {
                "start-scan" => scans.StartAsync(2, ScanType.Initial, now, token),
                "record-progress" => scans.RecordGapsAsync(scan, GapCounts(), token),
                "finish-scan" => scans.FinishAsync(scan, ScanTerminalReason.Cancelled, now, cancellationToken: token),
                "recover-scan" => scans.RecoverInterruptedAsync(1, now, token),
                "enqueue" => jobs.EnqueueAsync(JobRequest("new-job", 50), token),
                "claim" => jobs.ClaimNextAsync(Worker, now, JobLease, token),
                "complete" => jobs.CompleteAsync(id, Worker, running.Attempts, now, token),
                "retry" => jobs.RetryAsync(id, Worker, running.Attempts, now, now, cancellationToken: token),
                "cancel" => jobs.CancelAsync(id, now, token),
                "recover-expiry" => jobs.RecoverExpiredLeasesAsync(expiry, token),
                _ => throw new ArgumentOutOfRangeException(nameof(operation)),
            };

            Assert.False(mutation.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => mutation.WaitAsync(WriterWaitTimeout));
            Assert.Equal(rootsBefore, await fixture.ReadRowsAsync(RootRows));
            Assert.Equal(entriesBefore, await fixture.ReadRowsAsync(EntryRows));
            Assert.Equal(scansBefore, await fixture.ReadRowsAsync(ScanRows));
            Assert.Equal(jobsBefore, await fixture.ReadRowsAsync(JobRows));
        }

        Assert.Equal(1, await jobs.RecoverExpiredLeasesAsync(expiry).WaitAsync(WriterWaitTimeout));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentCancellationAndWorkerTransitionsHaveValidSerializedOutcomes(bool retry)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long id = await jobs.EnqueueAsync(JobRequest("race", 50));
        IndexJob running = await ClaimJobAsync(jobs, StartTime);
        DateTimeOffset workerAt = StartTime.AddSeconds(10);
        DateTimeOffset cancelledAt = StartTime.AddSeconds(20);
        Task cancel;
        Task worker;
        await using (SqliteConnectionLease writer = await fixture.Factory.OpenWriterAsync())
        {
            cancel = jobs.CancelAsync(id, cancelledAt);
            worker = retry
                ? jobs.RetryAsync(id, Worker, running.Attempts, workerAt, workerAt)
                : jobs.CompleteAsync(id, Worker, running.Attempts, workerAt);
            Assert.False(cancel.IsCompleted);
            Assert.False(worker.IsCompleted);
        }

        Exception?[] outcomes = await Task.WhenAll(
            Record.ExceptionAsync(() => cancel),
            Record.ExceptionAsync(() => worker)).WaitAsync(WriterWaitTimeout);
        if (!retry)
        {
            Assert.Single(outcomes, outcome => outcome is null);
        }

        if (retry || outcomes[0] is null)
        {
            Assert.Null(outcomes[0]);
            if (!retry || outcomes[1] is not null)
            {
                Assert.Equal(InvalidLeaseMessage, Assert.IsType<InvalidOperationException>(outcomes[1]).Message);
            }

            await AssertJobTransitionAsync(fixture, id, "cancelled", running.Attempts, cancelledAt, null);
        }
        else
        {
            Assert.IsType<InvalidOperationException>(outcomes[0]);
            Assert.Null(outcomes[1]);
            await AssertJobTransitionAsync(fixture, id, "completed", running.Attempts, workerAt, null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAfterWorkerTransitionRespectsJobStatus(bool retry)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long id = await jobs.EnqueueAsync(JobRequest("worker-first", 50));
        IndexJob running = await ClaimJobAsync(jobs, StartTime);
        DateTimeOffset workerAt = StartTime.AddSeconds(10);
        DateTimeOffset cancelledAt = StartTime.AddSeconds(20);

        if (retry)
        {
            await jobs.RetryAsync(id, Worker, running.Attempts, workerAt, workerAt);
            await AssertJobTransitionAsync(fixture, id, "queued", running.Attempts, null, null);

            await jobs.CancelAsync(id, cancelledAt);

            await AssertJobTransitionAsync(fixture, id, "cancelled", running.Attempts, cancelledAt, null);
        }
        else
        {
            await jobs.CompleteAsync(id, Worker, running.Attempts, workerAt);

            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => jobs.CancelAsync(id, cancelledAt));

            Assert.Equal("Only a queued or running job can be cancelled.", error.Message);
            await AssertJobTransitionAsync(fixture, id, "completed", running.Attempts, workerAt, null);
        }
    }

    [Fact]
    public async Task JobsWithChangedPolicyOrFileRevisionAreCancelledAndCannotCrossRoots()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long stalePolicyJob = await jobs.EnqueueAsync(JobRequest("stale-policy", 50));
        await fixture.ExecuteAsync("UPDATE index_roots SET policy_revision = 2 WHERE id = 1;");

        Assert.Null(await jobs.ClaimNextAsync("worker", StartTime, TimeSpan.FromMinutes(1)));
        Assert.Equal("cancelled",
            await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", stalePolicyJob));

        IndexJobRequest crossRootRequest = new(
            1,
            2,
            IndexJobType.Hash,
            "cross-root",
            50,
            StartTime,
            StartTime,
            1,
            2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.EnqueueAsync(crossRootRequest));

        await fixture.ExecuteAsync("UPDATE index_roots SET policy_revision = 1 WHERE id = 1;");
        long staleFileJob = await jobs.EnqueueAsync(new IndexJobRequest(
            1,
            1,
            IndexJobType.Extract,
            "stale-file",
            50,
            StartTime,
            StartTime,
            1,
            1));
        await fixture.ExecuteAsync("UPDATE file_entries SET revision = 2 WHERE id = 1;");
        Assert.Null(await jobs.ClaimNextAsync("worker", StartTime, TimeSpan.FromMinutes(1)));
        Assert.Equal("cancelled",
            await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", staleFileJob));
    }

    [Theory]
    [InlineData("extract", 2, "wrong-root", "queued", 787)] // SQLITE_CONSTRAINT_FOREIGNKEY
    [InlineData("reconcile", null, "no-lease", "running", 275)] // SQLITE_CONSTRAINT_CHECK
    [InlineData("reconcile", null, "same-key", "queued", 2067)] // SQLITE_CONSTRAINT_UNIQUE
    public async Task MigratedJobConstraintsRejectInvalidRows(
        string jobType, int? fileId, string dedupeKey, string status, int expectedErrorCode)
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        await jobs.EnqueueAsync(JobRequest("same-key", 50));
        object[][] before = await fixture.ReadRowsAsync(JobRows);

        SqliteException error = await Assert.ThrowsAsync<SqliteException>(() => fixture.ExecuteAsync(
            """
            INSERT INTO index_jobs (
                root_id, file_id, job_type, dedupe_key, status, created_at, started_at,
                next_attempt_at, expected_file_revision, expected_policy_revision
            )
            VALUES (
                1, $file_id, $job_type, $dedupe_key, $status, $timestamp,
                CASE WHEN $status = 'running' THEN $timestamp END, $timestamp,
                CASE WHEN $file_id IS NOT NULL THEN 1 END, 1
            );
            """,
            ("$file_id", (object?)fileId ?? DBNull.Value), ("$job_type", jobType), ("$dedupe_key", dedupeKey),
            ("$status", status), ("$timestamp", UtcTimestamp.Format(StartTime))));

        Assert.Equal(expectedErrorCode, error.SqliteExtendedErrorCode);
        Assert.Equal(before, await fixture.ReadRowsAsync(JobRows));
    }

    [Fact]
    public async Task EnqueueReplacesStaleActiveWorkAndInvalidatesItsLease()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long staleQueuedId = await jobs.EnqueueAsync(FileJobRequest(fileRevision: 1));
        await fixture.ExecuteAsync("UPDATE file_entries SET revision = 2 WHERE id = 1;");

        long currentId = await jobs.EnqueueAsync(FileJobRequest(fileRevision: 2));

        Assert.NotEqual(staleQueuedId, currentId);
        Assert.Equal("cancelled",
            await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", staleQueuedId));
        IndexJob? running = await jobs.ClaimNextAsync("worker-a", StartTime, TimeSpan.FromMinutes(1));
        Assert.NotNull(running);
        Assert.Equal(currentId, running.Id);
        Assert.Equal(2, running.ExpectedFileRevision);

        object[][] beforeRejectedReplacement = await fixture.ReadRowsAsync(JobRows);
        await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.EnqueueAsync(FileJobRequest(fileRevision: 3)));
        Assert.Equal(beforeRejectedReplacement, await fixture.ReadRowsAsync(JobRows));

        await fixture.ExecuteAsync("UPDATE file_entries SET revision = 3 WHERE id = 1;");
        long replacementId = await jobs.EnqueueAsync(FileJobRequest(fileRevision: 3));

        Assert.NotEqual(currentId, replacementId);
        Assert.Equal(0, await fixture.ScalarAsync(
            "SELECT count(*) FROM index_jobs WHERE id = $id AND (status <> 'cancelled' OR lease_owner IS NOT NULL);",
            currentId));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => jobs.CompleteAsync(currentId, "worker-a", running.Attempts, StartTime.AddSeconds(10)));
        IndexJob? replacement = await jobs.ClaimNextAsync("worker-b", StartTime.AddSeconds(10), TimeSpan.FromMinutes(1));
        Assert.NotNull(replacement);
        Assert.Equal(replacementId, replacement.Id);
        Assert.Equal(3, replacement.ExpectedFileRevision);

        long stalePolicyId = await jobs.EnqueueAsync(JobRequest("reconcile", 50, rootId: 2));
        await fixture.ExecuteAsync("UPDATE index_roots SET policy_revision = 2 WHERE id = 2;");
        long currentPolicyId = await jobs.EnqueueAsync(JobRequest("reconcile", 50, rootId: 2, policyRevision: 2));

        Assert.NotEqual(stalePolicyId, currentPolicyId);
        Assert.Equal("cancelled",
            await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", stalePolicyId));
        IndexJob? policyJob = await jobs.ClaimNextAsync("worker-c", StartTime.AddSeconds(20), TimeSpan.FromMinutes(1));
        Assert.NotNull(policyJob);
        Assert.Equal(currentPolicyId, policyJob.Id);
        Assert.Equal(2, policyJob.ExpectedPolicyRevision);
    }

    [Fact]
    public async Task CompletionCancelsWorkWhoseFileOrPolicyRevisionChangedWhileRunning()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long fileJobId = await jobs.EnqueueAsync(FileJobRequest(fileRevision: 1));
        IndexJob? fileJob = await jobs.ClaimNextAsync("worker", StartTime, TimeSpan.FromMinutes(1));
        Assert.NotNull(fileJob);
        await fixture.ExecuteAsync("UPDATE file_entries SET revision = 2 WHERE id = 1;");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => jobs.CompleteAsync(fileJobId, "worker", fileJob.Attempts, StartTime.AddSeconds(10)));
        Assert.Equal("cancelled", await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", fileJobId));

        long policyJobId = await jobs.EnqueueAsync(JobRequest("policy", 50, rootId: 2));
        IndexJob? policyJob = await jobs.ClaimNextAsync("worker", StartTime.AddSeconds(10), TimeSpan.FromMinutes(1));
        Assert.NotNull(policyJob);
        Assert.Equal(policyJobId, policyJob.Id);
        await fixture.ExecuteAsync("UPDATE index_roots SET policy_revision = 2 WHERE id = 2;");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => jobs.CompleteAsync(policyJobId, "worker", policyJob.Attempts, StartTime.AddSeconds(20)));
        Assert.Equal("cancelled",
            await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", policyJobId));
        Assert.Equal(0, await fixture.ScalarAsync(
            "SELECT count(*) FROM index_jobs WHERE lease_owner IS NOT NULL OR lease_until IS NOT NULL;"));
    }

    [Fact]
    public async Task FailedScanRetryRemainsClaimableOnErrorRootWhileFileWorkIsCancelled()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        long scanJobId = await jobs.EnqueueAsync(
            new IndexJobRequest(1, null, IndexJobType.Scan, "scan-root-1", 90, StartTime, StartTime, null, 1));
        long fileJobId = await jobs.EnqueueAsync(FileJobRequest(fileRevision: 1));
        IndexJob? scanJob = await jobs.ClaimNextAsync("worker", StartTime, TimeSpan.FromMinutes(1));
        Assert.NotNull(scanJob);
        Assert.Equal(scanJobId, scanJob.Id);

        ScanRun scan = await scans.StartAsync(1, ScanType.Initial, StartTime);
        await scans.FinishAsync(scan, ScanTerminalReason.RootMissing, StartTime.AddSeconds(10));
        await jobs.RetryAsync(
            scanJob.Id,
            "worker",
            scanJob.Attempts,
            StartTime.AddSeconds(10),
            StartTime.AddSeconds(20),
            "synthetic failure");
        Assert.Equal("error", await fixture.ScalarTextAsync("SELECT status FROM index_roots WHERE id = 1;"));

        IndexJob? retry = await jobs.ClaimNextAsync("worker", StartTime.AddSeconds(20), TimeSpan.FromMinutes(1));

        Assert.NotNull(retry);
        Assert.Equal(scanJobId, retry.Id);
        Assert.Equal(2, retry.Attempts);
        Assert.Equal("cancelled", await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", fileJobId));
    }

    [Fact]
    public async Task PausingThroughTheRootRepositoryCancelsActiveWorkUntilTheRootResumes()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteIndexJobRepository jobs = new(fixture.Factory);
        SqliteIndexRootRepository roots = new(fixture.Factory);
        long runningId = await jobs.EnqueueAsync(JobRequest("running", 90, rootId: 2));
        IndexJob? running = await jobs.ClaimNextAsync("worker", StartTime, TimeSpan.FromMinutes(1));
        Assert.NotNull(running);
        Assert.Equal(runningId, running.Id);
        long queuedId = await jobs.EnqueueAsync(JobRequest("queued", 80, rootId: 2));
        long otherRootJobId = await jobs.EnqueueAsync(JobRequest("other-root", 10));

        await roots.UpdateStateAsync(2, enabled: true, IndexRootStatus.Paused, StartTime.AddSeconds(10));

        Assert.Equal("cancelled", await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", runningId));
        Assert.Equal("cancelled", await fixture.ScalarTextAsync("SELECT status FROM index_jobs WHERE id = $id;", queuedId));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => jobs.CompleteAsync(runningId, "worker", running.Attempts, StartTime.AddSeconds(20)));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => jobs.EnqueueAsync(JobRequest("queued", 80, rootId: 2)));
        IndexJob? claimed = await jobs.ClaimNextAsync("worker", StartTime.AddSeconds(20), TimeSpan.FromMinutes(1));
        Assert.NotNull(claimed);
        Assert.Equal(otherRootJobId, claimed.Id);
        Assert.Null(await jobs.ClaimNextAsync("worker", StartTime.AddSeconds(20), TimeSpan.FromMinutes(1)));

        await roots.UpdateStateAsync(2, enabled: true, IndexRootStatus.Ready, StartTime.AddSeconds(30));
        long resumedId = await jobs.EnqueueAsync(JobRequest("queued", 80, rootId: 2));
        IndexJob? resumed = await jobs.ClaimNextAsync("worker", StartTime.AddSeconds(30), TimeSpan.FromMinutes(1));

        Assert.NotEqual(queuedId, resumedId);
        Assert.NotNull(resumed);
        Assert.Equal(resumedId, resumed.Id);
    }

    private static async Task<IndexJob> ClaimJobAsync(
        IIndexJobRepository jobs,
        DateTimeOffset now,
        string owner = Worker)
    {
        return Assert.IsType<IndexJob>(await jobs.ClaimNextAsync(owner, now, JobLease));
    }

    private static async Task<IndexJob> ClaimAttemptAsync(IIndexJobRepository jobs, int attempt)
    {
        for (int i = 0; i < attempt - 1; i++)
        {
            _ = await ClaimJobAsync(jobs, StartTime + i * JobLease);
        }

        IndexJob claimed = await ClaimJobAsync(jobs, StartTime + (attempt - 1) * JobLease);
        Assert.Equal(attempt, claimed.Attempts);
        return claimed;
    }

    private static async Task AssertJobTransitionAsync(
        DatabaseFixture fixture,
        long id,
        string status,
        int attempts,
        DateTimeOffset? completedAt,
        string? errorMessage)
    {
        object[] actual = Assert.Single(await fixture.ReadRowsAsync(
            """
            SELECT status, attempts, completed_at, error_message, lease_owner, lease_until
            FROM index_jobs WHERE id = $id;
            """,
            ("$id", id)));
        object[] expected =
        [
            status, (long)attempts, completedAt is { } time ? UtcTimestamp.Format(time) : DBNull.Value,
            (object?)errorMessage ?? DBNull.Value, DBNull.Value, DBNull.Value,
        ];
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task StartupRecoveryDefersFutureTimeAndRecoversAtTheRecordedStart()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        Assert.Equal(ScanRecoveryOutcome.NoRunningScan, await scans.TryRecoverInterruptedAsync(1, StartTime));
        ScanRun run = await scans.StartAsync(1, ScanType.Initial, StartTime);

        Assert.Equal(ScanRecoveryOutcome.DeferredClockSkew,
            await scans.TryRecoverInterruptedAsync(1, StartTime.AddMilliseconds(-1)));
        Assert.Equal(ScanStatus.Running, (await scans.GetLatestAsync(1))?.Status);
        Assert.Equal(ScanRecoveryOutcome.Recovered, await scans.TryRecoverInterruptedAsync(1, StartTime));
        ScanRunSnapshot recovered = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(run.Id, recovered.Id);
        Assert.Equal(ScanTerminalReason.Interrupted, recovered.Reason);
        Assert.Equal(StartTime, recovered.CompletedAt);
    }

    [Fact]
    public async Task StartupRecoveryRejectsMultipleRunningRowsBeforeCheckingClockSkew()
    {
        await using DatabaseFixture fixture = await DatabaseFixture.CreateAsync();
        SqliteScanRunRepository scans = new(fixture.Factory);
        await scans.StartAsync(1, ScanType.Initial, StartTime.AddDays(1));
        await fixture.ExecuteAsync(
            """
            INSERT INTO scan_runs (root_id, generation, scan_type, status, started_at)
            VALUES (1, 2, 'initial', 'running', $start);
            """, ("$start", UtcTimestamp.Format(StartTime)));

        await Assert.ThrowsAsync<InvalidDataException>(() => scans.TryRecoverInterruptedAsync(1, StartTime));
        Assert.Equal(ScanStatus.Running, (await scans.GetLatestAsync(1))?.Status);
    }

    private static FileEntryObservation Observation(string relativePath, long generation)
    {
        return new FileEntryObservation(
            relativePath, IndexEntryType.File, 3, StartTime, StartTime, StartTime, LastSeenGeneration: generation);
    }

    private static IReadOnlyDictionary<RootEnumerationGap, long> GapCounts(long count = 1) =>
        new Dictionary<RootEnumerationGap, long> { [RootEnumerationGap.ChildDenied] = count };

    private static RootScanRunner CreateRunner(
        SqliteConnectionFactory factory, IEnrolledTreeReader reader, IScanRunRepository? scans = null, TimeProvider? clock = null)
    {
        clock ??= new TestClock(StartTime);
        return new(scans ?? new SqliteScanRunRepository(factory),
            new(new(new SqliteIndexRootRepository(factory), reader, clock, RootEnumerationLimits.MaximumDepth),
                new SqliteFileEntryRepository(factory), clock), clock);
    }

    private static IndexJobRequest JobRequest(string dedupeKey, int priority, long rootId = 1, long policyRevision = 1)
    {
        return new IndexJobRequest(
            rootId,
            null,
            IndexJobType.Reconcile,
            dedupeKey,
            priority,
            StartTime,
            StartTime,
            null,
            policyRevision);
    }

    private static IndexJobRequest FileJobRequest(long fileRevision)
    {
        return new IndexJobRequest(
            1,
            1,
            IndexJobType.Extract,
            "extract-file-1",
            50,
            StartTime,
            StartTime,
            fileRevision,
            1);
    }

    internal sealed class ScanRepositoryProbe(IScanRunRepository inner) : IScanRunRepository
    {
        internal Func<long, ScanType, DateTimeOffset, CancellationToken, Task<ScanRun>>? Start { get; init; }
        internal Func<ScanCompletionEvidence, DateTimeOffset, CancellationToken, Task<ScanFinishResult>>? Complete { get; init; }
        internal Func<ScanRun, IReadOnlyDictionary<RootEnumerationGap, long>, CancellationToken, Task<ScanCheckpointOutcome>>? Checkpoint { get; init; }
        internal Func<ScanRun, ScanTerminalReason, DateTimeOffset, IReadOnlyDictionary<RootEnumerationGap, long>?,
            CancellationToken, ScanFinishEvidence?, Task<ScanFinishResult>>? Finish
        { get; init; }
        internal Func<long, DateTimeOffset, CancellationToken, Task<ScanRecoveryOutcome>>? TryRecover { get; init; }

        public Task<ScanRun> StartAsync(long rootId, ScanType scanType, DateTimeOffset startedAt, CancellationToken cancellationToken) =>
            Start is null ? inner.StartAsync(rootId, scanType, startedAt, cancellationToken)
                : Start(rootId, scanType, startedAt, cancellationToken);

        public Task<ScanCheckpointOutcome> RecordGapsAsync(
            ScanRun run, IReadOnlyDictionary<RootEnumerationGap, long> gaps, CancellationToken cancellationToken) =>
            Checkpoint is null ? inner.RecordGapsAsync(run, gaps, cancellationToken) : Checkpoint(run, gaps, cancellationToken);

        public Task<ScanFinishResult> FinishAsync(
            ScanRun run, ScanTerminalReason reason, DateTimeOffset completedAt,
            IReadOnlyDictionary<RootEnumerationGap, long>? gaps, CancellationToken cancellationToken, ScanFinishEvidence? evidence) =>
            Finish is null ? inner.FinishAsync(run, reason, completedAt, gaps, cancellationToken, evidence)
                : Finish(run, reason, completedAt, gaps, cancellationToken, evidence);

        public Task<ScanFinishResult> CompleteAsync(
            ScanCompletionEvidence evidence, DateTimeOffset completedAt, CancellationToken cancellationToken) =>
            Complete is null ? inner.CompleteAsync(evidence, completedAt, cancellationToken) : Complete(evidence, completedAt, cancellationToken);

        public Task<ScanRunSnapshot?> GetLatestAsync(long rootId, CancellationToken cancellationToken) =>
            inner.GetLatestAsync(rootId, cancellationToken);

        public Task<bool> RecoverInterruptedAsync(long rootId, DateTimeOffset recoveredAt, CancellationToken cancellationToken) =>
            inner.RecoverInterruptedAsync(rootId, recoveredAt, cancellationToken);

        public Task<ScanRecoveryOutcome> TryRecoverInterruptedAsync(
            long rootId, DateTimeOffset recoveredAt, CancellationToken cancellationToken) =>
            TryRecover is null ? inner.TryRecoverInterruptedAsync(rootId, recoveredAt, cancellationToken)
                : TryRecover(rootId, recoveredAt, cancellationToken);
    }

    internal sealed class DatabaseFixture : IAsyncDisposable
    {
        private readonly string _directory;

        private DatabaseFixture(string directory, SqliteConnectionFactory factory)
        {
            _directory = directory;
            Factory = factory;
        }

        public SqliteConnectionFactory Factory { get; private set; }

        public static async Task<DatabaseFixture> CreateAsync()
        {
            string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string directory = Path.Combine(localData, $"lfi-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory);
            DatabaseFixture fixture = new(directory, factory);
            try
            {
                await SqliteMigrationRunner.ApplyAsync(factory);
                await using SqliteConnectionLease lease = await factory.OpenWriterAsync();
                await using SqliteCommand seed = lease.Connection.CreateCommand();
                seed.CommandText =
                    """
                    INSERT INTO index_roots (id, path, path_key, display_name, enabled, status, volume_identity,
                                             directory_identity, created_at, updated_at)
                    VALUES
                        (1, 'C:\Synthetic', 'C:\SYNTHETIC', 'Synthetic root', 1, 'ready', 'volume-1',
                         'directory-1', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
                        (2, 'C:\Synthetic2', 'C:\SYNTHETIC2', 'Synthetic root 2', 1, 'ready', 'volume-1',
                         'directory-2', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
                    INSERT INTO file_entries (id, root_id, relative_path, path_key, parent_path_key, name, extension,
                                              entry_type, size_bytes, created_at_fs, modified_at_fs, last_seen_at,
                                              extraction_status, indexing_status)
                    VALUES
                        (1, 1, 'one.txt', 'ONE.TXT', '', 'one.txt', '.txt', 'file', 3,
                         '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z',
                         '2026-01-01T00:00:00.000Z', 'pending', 'pending'),
                        (2, 2, 'two.txt', 'TWO.TXT', '', 'two.txt', '.txt', 'file', 3,
                         '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z',
                         '2026-01-01T00:00:00.000Z', 'pending', 'pending');
                    """;
                await seed.ExecuteNonQueryAsync();
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public async Task ReopenAsync()
        {
            Factory.Dispose();
            Factory = await SqliteConnectionFactory.CreateAsync(_directory);
            await SqliteMigrationRunner.ApplyAsync(Factory);
        }

        public IEnumerable<string> UpgradeBackups()
        {
            return Directory.EnumerateFiles(_directory, "*.pre-upgrade-*.bak");
        }

        public async Task<object[][]> ReadRowsAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using SqliteConnectionLease lease = await Factory.OpenReaderAsync();
            await using SqliteCommand command = lease.Connection.CreateCommand();
            command.CommandText = sql;
            foreach ((string name, object value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            List<object[]> rows = [];
            await using SqliteDataReader reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                object[] row = new object[reader.FieldCount];
                _ = reader.GetValues(row);
                rows.Add(row);
            }

            return rows.ToArray();
        }

        public Task SeedContentAsync(long id, string term)
        {
            return ExecuteAsync(
                """
                UPDATE file_entries
                SET sha256 = lower(hex(zeroblob(32))), last_indexed_at = $timestamp,
                    extraction_status = 'extracted', indexing_status = 'indexed', last_error = 'synthetic'
                WHERE id = $id;
                INSERT INTO file_contents (file_id, file_revision, extracted_text, extractor, extractor_version,
                                           extracted_at, content_length)
                SELECT id, revision, $term, 'plain-text', '1', $timestamp, $length FROM file_entries WHERE id = $id;
                """,
                ("$id", id), ("$term", term), ("$length", term.Length), ("$timestamp", UtcTimestamp.Format(StartTime)));
        }

        public async Task<int> FtsMatchesAsync(string term)
        {
            return (await ReadRowsAsync(
                "SELECT rowid FROM file_contents_fts WHERE file_contents_fts MATCH $term;",
                ("$term", term))).Length;
        }

        public async Task<long> ScalarAsync(string sql, long? id = null)
        {
            await using SqliteConnectionLease lease = await Factory.OpenReaderAsync();
            await using SqliteCommand command = lease.Connection.CreateCommand();
            command.CommandText = sql;
            if (id is not null)
            {
                command.Parameters.AddWithValue("$id", id.Value);
            }

            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public async Task<string?> ScalarTextAsync(string sql, long? id = null)
        {
            await using SqliteConnectionLease lease = await Factory.OpenReaderAsync();
            await using SqliteCommand command = lease.Connection.CreateCommand();
            command.CommandText = sql;
            if (id is not null)
            {
                command.Parameters.AddWithValue("$id", id.Value);
            }

            object? value = await command.ExecuteScalarAsync();
            return value is DBNull or null ? null : Convert.ToString(value);
        }

        public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using SqliteConnectionLease lease = await Factory.OpenWriterAsync();
            await using SqliteCommand command = lease.Connection.CreateCommand();
            command.CommandText = sql;
            foreach ((string name, object value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Factory.Dispose();
            await Task.Run(() => Directory.Delete(_directory, recursive: true));
        }
    }
}
