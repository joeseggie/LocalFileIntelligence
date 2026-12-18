using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using LocalFileIntelligence.WindowsService.Diagnostics;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using static LocalFileIntelligence.IntegrationTests.WorkerDiagnosticsTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnershipWaitRetriesOrCancelsBeforeOpeningTheDatabase(bool cancelWhileWaiting)
    {
        Directory.CreateDirectory(Data);
        string database = Path.Combine(Data, "index.db");
        using FileStream heldLock = new(Path.Combine(Data, "index.db.worker.lock"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        TestClock clock = new();
        TaskCompletionSource<Task<WorkerStorageOwner>> attempted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkerRunHooks hooks = new(OpenStorage: (path, token) =>
        {
            Task<WorkerStorageOwner> opening = SqliteConnectionFactory.CreateForWorkerAsync(path, clock, token);
            attempted.SetResult(opening);
            return opening;
        });
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(stop.Cancel);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> run = RunForegroundAsync(Data, output, error, stop.Token, hooks);
        try
        {
            Task<WorkerStorageOwner> opening = await attempted.Task.WaitAsync(TestTimeout);
            Assert.False(opening.IsCompleted);
            Assert.False(File.Exists(database));
            if (cancelWhileWaiting)
            {
                // Leave the retry timer pending so only cancellation can unblock the worker.
                stop.Cancel();
            }
            else
            {
                heldLock.Dispose();
                clock.Advance(TimeSpan.FromMilliseconds(300));
            }

            Assert.Equal(0, await run.WaitAsync(TestTimeout));
            Assert.Empty(error.ToString());
            if (cancelWhileWaiting)
            {
                Assert.Empty(output.ToString());
                Assert.False(File.Exists(database));
            }
            else
            {
                Assert.Contains("WORKER_STARTUP_PASS ", output.ToString());
                Assert.True(File.Exists(database));
                using WorkerStorageOwner next = await SqliteConnectionFactory.CreateForWorkerAsync(Data);
                Assert.Equal(1L, await ScalarAsync<long>(next.Factory, "SELECT 1 FROM sqlite_master WHERE name='schema_migrations';"));
            }
        }
        finally
        {
            stop.Cancel();
            heldLock.Dispose();
            clock.Advance(TimeSpan.FromSeconds(2));
            await run.WaitAsync(TestTimeout);
        }
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AScanWithoutATerminalCommitIsRecoveredUnlessStopping(bool cancelDuringCompletion)
    {
        using SqliteConnectionFactory factory = await CreateMigratedAsync(Data);
        SqliteIndexRootRepository roots = new(factory);
        SqliteScanRunRepository scans = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        IndexRoot first = await EnrollAsync(roots, CreateDirectory("no-terminal-commit"));
        IndexRoot next = await EnrollAsync(roots, CreateDirectory("next"));
        DateTimeOffset startedAt = UtcTimestamp.Parse(UtcTimestamp.Format(DateTimeOffset.UtcNow));
        TestClock clock = new(startedAt);
        await entries.UpsertAsync(first.Id, Observation("unseen.txt", startedAt));
        using CancellationTokenSource stop = new(TestTimeout);
        List<(long RootId, DateTimeOffset At)> recoveryCalls = [];
        ScanAndJobRepositoryTests.ScanRepositoryProbe probe = new(scans)
        {
            Complete = (evidence, now, token) =>
            {
                if (evidence.Run.RootId != first.Id)
                {
                    return scans.CompleteAsync(evidence, now, token);
                }

                clock.Advance(TimeSpan.FromMinutes(1));
                if (cancelDuringCompletion)
                {
                    stop.Cancel();
                }

                return Task.FromResult(new ScanFinishResult(null, ScanTerminalReason.ScanContextStale));
            },
            TryRecover = (rootId, when, token) =>
            {
                recoveryCalls.Add((rootId, when));
                return scans.TryRecoverInterruptedAsync(rootId, when, token);
            },
        };
        RootScanRunner runner = new(probe, new(new(roots, new WindowsEnrolledTreeReader()), entries), clock);
        StartupIndexingPass pass = new(roots, probe, new SqliteIndexJobRepository(factory), runner, clock, _ => false);

        List<(long RootId, DateTimeOffset At)> expectedRecoveryCalls = [(first.Id, startedAt), (next.Id, startedAt)];
        if (cancelDuringCompletion)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass.RunAsync(_ => { }, stop.Token));
        }
        else
        {
            StartupIndexingSummary summary = await pass.RunAsync(_ => { }, stop.Token);
            Assert.Equal(1, summary.RecoveredScans);
            Assert.Equal(2, summary.ScannedRoots);
            expectedRecoveryCalls.Add((first.Id, clock.GetUtcNow()));
        }

        Assert.Equal(expectedRecoveryCalls, recoveryCalls);
        ScanRunSnapshot firstScan = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(first.Id));
        Assert.False(firstScan.VerifiedEnd);
        Assert.False(Assert.IsType<FileEntry>(await entries.GetByPathAsync(first.Id, "unseen.txt")).IsDeleted);
        if (cancelDuringCompletion)
        {
            Assert.Equal(ScanStatus.Running, firstScan.Status);
            Assert.Null(await scans.GetLatestAsync(next.Id));
        }
        else
        {
            Assert.Equal(ScanStatus.Incomplete, firstScan.Status);
            Assert.Equal(ScanTerminalReason.Interrupted, firstScan.Reason);
            Assert.Equal(clock.GetUtcNow(), firstScan.CompletedAt);
            Assert.Equal(ScanStatus.Completed, (await scans.GetLatestAsync(next.Id))?.Status);
        }
    }

    [WindowsFact]
    public async Task ClockSkewDuringRecoveryKeepsUncommittedAttemptDetails()
    {
        using SqliteConnectionFactory factory = await CreateMigratedAsync(Data);
        SqliteIndexRootRepository roots = new(factory);
        await EnrollAsync(roots, CreateDirectory("clock-skew"));
        SqliteScanRunRepository scans = new(factory);
        TestClock clock = new(UtcTimestamp.Parse(UtcTimestamp.Format(DateTimeOffset.UtcNow)));
        ScanAndJobRepositoryTests.ScanRepositoryProbe probe = new(scans)
        {
            Complete = (_, _, _) =>
            {
                clock.Advance(TimeSpan.FromMinutes(-1));
                return Task.FromResult(new ScanFinishResult(null, ScanTerminalReason.ScanContextStale));
            },
        };
        SqliteFileEntryRepository entries = new(factory);
        RootScanRunner runner = new(probe, new(new(roots, new WindowsEnrolledTreeReader()), entries), clock);
        StartupIndexingPass pass = new(roots, probe, new SqliteIndexJobRepository(factory), runner, clock, _ => false);
        using CancellationTokenSource stop = new(TestTimeout);
        WorkerHealthQueries health = new(clock, TimeSpan.FromSeconds(3));
        health.BeginMigration();
        health.BeginRecovery(new(factory), stop.Token);

        StartupIndexingSummary summary = await pass.RunAsync(_ => { }, health, stop.Token);
        Assert.Equal(1, summary.DeferredRoots);
        health.PassCompleted();
        clock.Advance(TimeSpan.FromMinutes(2));

        IndexStatusResult.Success status = await ReadHealthAsync(health);
        Assert.Equal(IndexHealth.Degraded, status.Health);
        RootIndexHealth root = Assert.Single(status.Roots);
        Assert.True(root.Index.LatestScan?.StartedAt < status.EvaluatedAt);
        Assert.Equal(RootStartupState.ClockSkewDeferred, root.StartupState);
        Assert.Equal(RunningScanState.ClockSkew, root.RunningScan);
        Assert.Equal(ScanCoverage.Incomplete, root.MetadataCoverage);
        Assert.Equal(ScanTerminalReason.ScanContextStale, root.UncommittedReason);
        Assert.True(root.HashCoverageComplete);
    }

    [WindowsFact]
    public async Task CancellingAnActiveHashLeavesUnseenRowsAndDoesNotAdmitTheNextRoot()
    {
        string firstDirectory = CreateDirectory("first");
        File.WriteAllText(Path.Combine(firstDirectory, "first.txt"), "synthetic input");
        File.WriteAllText(Path.Combine(firstDirectory, "second.txt"), "synthetic input");
        IndexRoot first;
        IndexRoot next;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            SqliteIndexRootRepository roots = new(seed);
            first = await EnrollAsync(roots, firstDirectory);
            next = await EnrollAsync(roots, CreateDirectory("next"));
            await new SqliteFileEntryRepository(seed).UpsertAsync(first.Id, Observation("unseen.txt", DateTimeOffset.UtcNow));
        }

        TaskCompletionSource hashing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<long> visits = new();
        int hashes = 0;
        WorkerRunHooks hooks = new(DecorateReader: inner => new ObservedReader(inner, (id, _) => visits.Enqueue(id),
            decorateHash: hash => new WaitingHash(hash, async token =>
            {
                Interlocked.Increment(ref hashes);
                hashing.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("The hash gate must be cancelled.");
            })));
        using CancellationTokenSource stop = new(TestTimeout);
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, hooks);
        try
        {
            await hashing.Task.WaitAsync(TestTimeout);
            Assert.Equal(first.Id, Assert.Single(visits));
        }
        finally
        {
            stop.Cancel();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        using WorkerStorageOwner afterStop = await SqliteConnectionFactory.CreateForWorkerAsync(Data);
        SqliteScanRunRepository scans = new(afterStop.Factory);
        ScanRunSnapshot cancelled = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(first.Id));
        Assert.Equal(ScanStatus.Cancelled, cancelled.Status);
        Assert.Null(await scans.GetLatestAsync(next.Id));
        Assert.Equal(first.Id, Assert.Single(visits));
        Assert.Equal(1, hashes);
        FileEntry unseen = Assert.IsType<FileEntry>(
            await new SqliteFileEntryRepository(afterStop.Factory).GetByPathAsync(first.Id, "unseen.txt"));
        Assert.False(unseen.IsDeleted);
        Assert.Empty(error.ToString());
        JsonElement[] records = ReadDiagnostics(Data);
        JsonElement scan = Assert.Single(records, record => Code(record) == "cancelled");
        Assert.Equal(cancelled.CorrelationId, scan.GetProperty("correlation_id").GetGuid());
        Assert.Contains($"cancelled correlation_id={cancelled.CorrelationId:D} hash_coverage=incomplete", output.ToString(), StringComparison.Ordinal);
        Assert.Single(records, record => Code(record) == "WORKER_STOPPING");
    }

    [WindowsFact]
    public async Task RestartRecoversScansAndExpiredLeasesBeforeAdmittingANewGeneration()
    {
        IndexRoot active;
        IndexRoot future;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset before = now.AddMinutes(-5);
        ScanRun interrupted;
        long final;
        long retryable;
        long stale;
        long unexpired;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            SqliteIndexRootRepository roots = new(seed);
            active = await EnrollAsync(roots, CreateDirectory("interrupted"));
            future = await EnrollAsync(roots, CreateDirectory("future"));
            SqliteIndexJobRepository jobs = new(seed);
            final = await jobs.EnqueueAsync(Request(active, "final"));
            for (int attempt = 1; attempt <= SqliteIndexJobRepository.MaximumAttempts; attempt++)
            {
                IndexJob claimed = Assert.IsType<IndexJob>(
                    await jobs.ClaimNextAsync("previous-worker", before, TimeSpan.FromMinutes(1)));
                Assert.Equal(final, claimed.Id);
                if (attempt < SqliteIndexJobRepository.MaximumAttempts)
                {
                    await jobs.RetryAsync(claimed.Id, "previous-worker", claimed.Attempts, before, before);
                }
            }

            retryable = await ClaimAsync(active, "retryable", TimeSpan.FromMinutes(1));
            stale = await ClaimAsync(future, "stale", TimeSpan.FromMinutes(1));
            unexpired = await ClaimAsync(active, "unexpired", TimeSpan.FromMinutes(30));
            await roots.ReplaceExclusionsAsync(future.Id, future.PolicyRevision, [new("never.txt", false)], before);
            SqliteScanRunRepository scans = new(seed);
            await scans.StartAsync(future.Id, ScanType.Initial, now.AddDays(1));
            interrupted = await scans.StartAsync(active.Id, ScanType.Initial, before);
            SqliteFileEntryRepository entries = new(seed);
            await entries.UpsertAsync(active.Id, Observation("unseen.txt", before));
            FileEntryObservation observed = Observation("observed.txt", before, interrupted.Generation)
                with
            { VolumeFileIdentity = "synthetic-observation" };
            Assert.True((await entries.UpsertFromScanAsync(new(interrupted), observed)).FirstObservation);

            IndexJobRequest Request(IndexRoot root, string key) =>
                new(root.Id, null, IndexJobType.Reconcile, key, 0, before, before, null, root.PolicyRevision);

            async Task<long> ClaimAsync(IndexRoot root, string key, TimeSpan leaseDuration)
            {
                long id = await jobs.EnqueueAsync(Request(root, key));
                IndexJob claim = Assert.IsType<IndexJob>(await jobs.ClaimNextAsync("previous-worker", before, leaseDuration));
                Assert.Equal(id, claim.Id);
                return id;
            }
        }

        TaskCompletionSource<SqliteConnectionFactory> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<long> scanning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource passFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestClock clock = new(now);
        IServiceHealthQueries? query = null;
        using ManualResetEventSlim release = new(false);
        WorkerRunHooks hooks = new(
            BeforeMigration: (factory, _) =>
            {
                opened.SetResult(factory);
                return Task.CompletedTask;
            },
            DecorateReader: inner => new ObservedReader(inner, (id, token) =>
            {
                scanning.TrySetResult(id);
                if (!release.Wait(TestTimeout, token))
                {
                    throw new TimeoutException("The recovered scan was not released.");
                }
            }),
            CaptureHealthQueries: value => query = value,
            HealthClock: clock, Reconciliation: new(Disabled: true));

        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(() => passFinished.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, hooks);
        try
        {
            SqliteConnectionFactory factory = await opened.Task.WaitAsync(TestTimeout);
            Assert.Equal(active.Id, await scanning.Task.WaitAsync(TestTimeout));
            (string reason, long processed, bool verified) = await ReadRecoveredScanAsync(factory, interrupted.Id);
            Assert.Equal(("interrupted", 1L, false), (reason, processed, verified));
            Assert.False(Assert.IsType<FileEntry>(
                await new SqliteFileEntryRepository(factory).GetByPathAsync(active.Id, "unseen.txt")).IsDeleted);
            Assert.Equal("queued", await JobStatusAsync(factory, retryable));
            Assert.Equal("failed", await JobStatusAsync(factory, final));
            Assert.Equal("lease_expired", await ScalarAsync<string>(factory, "SELECT error_message FROM index_jobs WHERE id=$id;", final));
            Assert.Equal("cancelled", await JobStatusAsync(factory, stale));
            Assert.Equal("running", await JobStatusAsync(factory, unexpired));
            Assert.Equal("previous-worker", await ScalarAsync<string>(factory, "SELECT lease_owner FROM index_jobs WHERE id=$id;", unexpired));

            release.Set();
            await passFinished.Task.WaitAsync(TestTimeout);
            IServiceHealthQueries health = Assert.IsAssignableFrom<IServiceHealthQueries>(query);
            IndexStatusResult.Success first = await ReadHealthAsync(health);
            Assert.Equal(ServicePhase.Idle, first.Lifecycle.Phase);
            Assert.Equal(IndexHealth.Degraded, first.Health);
            Assert.Equal(RootStartupState.ClockSkewDeferred, first.Roots[1].StartupState);
            Assert.Equal(RunningScanState.ClockSkew, first.Roots[1].RunningScan);
            clock.Advance(TimeSpan.FromDays(2));
            IndexStatusResult.Success later = await ReadHealthAsync(health);
            Assert.True(later.Roots[1].Index.LatestScan?.StartedAt < later.EvaluatedAt);
            Assert.Equal(RunningScanState.ClockSkew, later.Roots[1].RunningScan);
        }
        finally
        {
            release.Set();
            stop.Cancel();
            await host.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await host);
        Assert.Empty(error.ToString());
        Assert.Contains("recovered_leases=3 scanned_roots=1 deferred_roots=1", output.ToString());
        Assert.Contains("SCAN_RECOVERY_CLOCK_SKEW", output.ToString());
        using SqliteConnectionFactory reopened = await SqliteConnectionFactory.CreateAsync(Data);
        SqliteScanRunRepository afterRestart = new(reopened);
        ScanRunSnapshot latest = Assert.IsType<ScanRunSnapshot>(await afterRestart.GetLatestAsync(active.Id));
        Assert.Equal(interrupted.Generation + 1, latest.Generation);
        Assert.Equal(ScanStatus.Completed, latest.Status);
        Assert.Equal(ScanStatus.Running, (await afterRestart.GetLatestAsync(future.Id))?.Status);
    }

    [WindowsFact]
    public async Task StopTimeoutKeepsOwnershipUntilTheTesthostActuallyExits()
    {
        IndexRoot root;
        TestClock clock = new(DateTimeOffset.UtcNow);
        string selected = CreateDirectory("crashed");
        const string unseen = "synthetic-missed.txt";
        string file = Path.Combine(selected, unseen);
        File.WriteAllText(file, "synthetic prior coverage");
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
        }

        string marker = Path.Combine(Fixture, "timeout-ready");
        TaskCompletionSource markerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using FileSystemWatcher watcher = new(Fixture, Path.GetFileName(marker));
        watcher.Created += (_, _) => markerReady.TrySetResult();
        watcher.Renamed += (_, _) => markerReady.TrySetResult();
        watcher.EnableRaisingEvents = true;

        ProcessStartInfo start = NewChildStartInfo(CreateDirectory("child-workdir"));
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(WorkerHostTests).Assembly.Location);
        start.ArgumentList.Add($"--TestCaseFilter:FullyQualifiedName={typeof(WorkerHostTests).FullName}.{nameof(WorkerCrashHelper)}");
        start.Environment["LFI_WORKER_CRASH_FIXTURE"] = Path.GetFileName(Fixture);
        start.Environment["LFI_WORKER_CRASH_UTC"] = UtcTimestamp.Format(clock.GetUtcNow());
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("The test helper did not launch.");
        using CancellationTokenSource timeout = new(ChildHelperTimeout);
        Task<string> childOutput = child.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> childError = child.StandardError.ReadToEndAsync(timeout.Token);
        Process? helper = null;
        try
        {
            Task processExit = child.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(markerReady.Task, processExit).WaitAsync(timeout.Token) == processExit)
            {
                throw new InvalidOperationException("The worker crash helper exited before its checkpoint: "
                    + await childOutput + await childError);
            }

            int pid = int.Parse(await File.ReadAllTextAsync(marker, timeout.Token), CultureInfo.InvariantCulture);
            helper = Process.GetProcessById(pid);
            File.Delete(file);
            IServiceHealthQueries? health = null;
            (int exit, string output, string error) = await RunSinglePassAsync(Data, new(CaptureHealthQueries: value => health = value));
            Assert.Equal(5, exit);
            Assert.Empty(output);
            Assert.Contains("HOST_LEASE_BUSY", error);
            AssertRedacted(error);
            await AssertHostFailureAsync(health, ServicePhase.Starting, "HOST_LEASE_BUSY");
            Assert.Equal(0, (await RunSinglePassAsync(Path.Combine(Fixture, "other-database"))).Exit);
        }
        finally
        {
            using (helper)
            {
                await TerminateChildAsync(child);
                if (helper is not null)
                {
                    await helper.WaitForExitAsync().WaitAsync(TestTimeout);
                }
            }
        }

        ScanRunSnapshot killed;
        using (WorkerStorageOwner afterCrash = await SqliteConnectionFactory.CreateForWorkerAsync(Data))
        {
            killed = Assert.IsType<ScanRunSnapshot>(await new SqliteScanRunRepository(afterCrash.Factory).GetLatestAsync(root.Id));
            Assert.Equal(ScanStatus.Running, killed.Status);
            Assert.Equal(ScanType.Reconciliation, killed.Type);
            Assert.Equal(2, killed.Generation);
            Assert.Equal(0, await ScalarAsync<long>(afterCrash.Factory,
                "SELECT count(*) FROM index_jobs WHERE dedupe_key = 'root-reconcile' AND status = 'running';"));
            Assert.False((await new SqliteFileEntryRepository(afterCrash.Factory).GetByPathAsync(root.Id, unseen))?.IsDeleted);
        }

        await using RuntimeHost restart = new(Data, clock);
        RootReconciliationObservation attached = await restart.NextAsync(RootReconciliationEvent.Result, root.Id);
        Assert.Equal(RootMarkerDisposition.Completed, attached.Outcome?.Disposition);
        SqliteConnectionFactory reopened = await restart.Storage;
        Assert.Equal(("interrupted", 0L, false), await ReadRecoveredScanAsync(reopened, killed.Id));
        Assert.True((await new SqliteFileEntryRepository(reopened).GetByPathAsync(root.Id, unseen))?.IsDeleted);
        Assert.Equal(killed.Generation + 2, (await new SqliteScanRunRepository(reopened).GetLatestAsync(root.Id))?.Generation);
    }

    [WindowsFact]
    public async Task WorkerCrashHelper()
    {
        const string prefix = "lfi-worker-";
        string? fixtureName = Environment.GetEnvironmentVariable("LFI_WORKER_CRASH_FIXTURE");
        string? utc = Environment.GetEnvironmentVariable("LFI_WORKER_CRASH_UTC");
        if (fixtureName is null || !fixtureName.StartsWith(prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(fixtureName.AsSpan(prefix.Length), "N", out _) || utc is null)
        {
            return;
        }

        string fixture = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), fixtureName);
        TaskCompletionSource<SqliteConnectionFactory> storage = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim release = new(false);
        int disposed = 0;
        IServiceHealthQueries? query = null;
        WorkerDiagnosticFallback? fallback = null;
        WorkerRunHooks hooks = new(BeforeMigration: (factory, _) =>
        {
            storage.SetResult(factory);
            return Task.CompletedTask;
        }, IndexingClock: new TestClock(UtcTimestamp.Parse(utc)),
            DecorateReader: inner => new ObservedReader(inner, (_, _) => { }, () => Interlocked.Increment(ref disposed)),
            Reconciliation: new(BeforeWalk: (_, _) =>
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromMinutes(1)))
                {
                    throw new TimeoutException("The parent did not stop the fixture.");
                }

                return Task.CompletedTask;
            }),
            ShutdownTimeout: TimeSpan.FromMilliseconds(150), DrainTimeout: TimeSpan.FromMilliseconds(150),
            CaptureHealthQueries: value => query = value,
            Diagnostics: new(CaptureFallback: value => fallback = value));
        using CancellationTokenSource stop = new(TestTimeout);
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> run = RunForegroundAsync(Path.Combine(fixture, "data"), output, error, stop.Token, hooks);
        try
        {
            SqliteConnectionFactory factory = await storage.Task.WaitAsync(TestTimeout);
            await entered.Task.WaitAsync(TestTimeout);
            await using SqliteConnectionLease held = await factory.OpenReaderAsync();
            stop.Cancel();
            Assert.Equal(9, await run.WaitAsync(TestTimeout));
            IServiceHealthQueries health = Assert.IsAssignableFrom<IServiceHealthQueries>(query);
            await AssertUnavailableAsync(health, ServicePhase.Stopping);
            Assert.Equal(new ServiceLifecycle(ServicePhase.Stopping, "HOST_STOP_TIMEOUT", ServicePhase.Stopping),
                health.GetLifecycle());
            Assert.Equal(1, Volatile.Read(ref disposed));
            Assert.DoesNotContain(fixture, error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("HOST_STOP_TIMEOUT:", Assert.Single(Lines(error.ToString())), StringComparison.Ordinal);
            WorkerDiagnosticFallback late = Assert.IsType<WorkerDiagnosticFallback>(fallback);
            await Task.Run(() => late.WriteLoss(DiagnosticLossReason.Close, 1));
            Assert.StartsWith("HOST_STOP_TIMEOUT:", Assert.Single(Lines(error.ToString())), StringComparison.Ordinal);
            string marker = Path.Combine(fixture, "timeout-ready");
            await File.WriteAllTextAsync(marker + ".tmp", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            File.Move(marker + ".tmp", marker);
            await Task.Delay(TimeSpan.FromMinutes(1));
        }
        finally
        {
            release.Set();
        }
    }

    private static Task<string> JobStatusAsync(SqliteConnectionFactory factory, long id) =>
        ScalarAsync<string>(factory, "SELECT status FROM index_jobs WHERE id=$id;", id);

    private sealed class WaitingHash(IVerifiedFileHash hash, Func<CancellationToken, ValueTask<FileHashResult>> wait) : IVerifiedFileHash
    {
        public ValueTask<FileHashResult> HashAsync(CancellationToken cancellationToken) => wait(cancellationToken);

        public void Invalidate() => hash.Invalidate();
    }

    private static async Task<(string Reason, long Processed, bool Verified)> ReadRecoveredScanAsync(
        SqliteConnectionFactory factory, long id)
    {
        await using SqliteConnectionLease lease = await factory.OpenReaderAsync();
        await using SqliteCommand command = lease.Connection.CreateCommand();
        command.CommandText = "SELECT reason_code, files_processed, verified_end FROM scan_runs WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetInt64(1), reader.GetBoolean(2));
    }

    private static ProcessStartInfo NewChildStartInfo(string workingDirectory) => new("dotnet")
    {
        UseShellExecute = false,
        WorkingDirectory = workingDirectory,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };

    // Launching a nested vstest testhost can take well over TestTimeout on a busy CI runner.
    private static readonly TimeSpan ChildHelperTimeout = TimeSpan.FromMinutes(2);

    private static async Task TerminateChildAsync(Process child)
    {
        if (!child.HasExited)
        {
            child.Kill(entireProcessTree: true);
        }

        await child.WaitForExitAsync().WaitAsync(TestTimeout);
    }
}

public sealed class WorkerCompletionTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task CancelledExecutionIsCleanOnlyWhenStopping(bool tokenRequested, bool lifetimeStopping)
    {
        CancellationToken stopToken = new(tokenRequested);
        CancellationToken applicationStopping = new(lifetimeStopping);
        Task executing = Task.FromCanceled(new CancellationToken(canceled: true));

        WorkerFailure? failure = await WorkerCommand.ObserveWorkerCompletionAsync(executing,
            TimeSpan.Zero, stopToken, applicationStopping);

        Assert.Equal(tokenRequested || lifetimeStopping ? null : WorkerFailure.WorkerFailed, failure);
    }

    [Fact]
    public async Task CompletedAndFaultedWorkersHaveDistinctOutcomes()
    {
        Assert.Null(await WorkerCommand.ObserveWorkerCompletionAsync(Task.CompletedTask, TimeSpan.Zero, default, default));
        Task faulted = Task.FromException(new TimeoutException("Synthetic worker fault."));
        Assert.Equal(WorkerFailure.WorkerFailed,
            await WorkerCommand.ObserveWorkerCompletionAsync(faulted, TimeSpan.Zero, default, default));
    }

    [Fact]
    public async Task PendingExecutionReturnsStopTimeout()
    {
        Task executing = new TaskCompletionSource().Task;
        Assert.Equal(WorkerFailure.StopTimeout,
            await WorkerCommand.ObserveWorkerCompletionAsync(executing, TimeSpan.Zero, default, default));
    }
}
