using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Storage;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using static LocalFileIntelligence.IntegrationTests.WorkerDiagnosticsTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsFact]
    public async Task ForegroundRetiresVerifiedMissingPathsWithoutSweepingOrInventingParents()
    {
        string selected = CreateDirectory("selected");
        Directory.CreateDirectory(Path.Combine(selected, "Nested"));
        const string original = @"Nested\private-synthetic-original.txt";
        const string renamed = @"Nested\private-synthetic-renamed.txt";
        const string child = @"NewFolder\private-synthetic-child.txt";
        const string contents = "synthetic file contents for watcher";
        const string appended = " changed";
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
        }

        TestClock jobClock = new(DateTimeOffset.UtcNow.AddHours(1));
        WatchingProbe probe = new();
        WindowsEnrolledTreeReaderTests.StableFileChangeTimes snapshots = new();
        TaskCompletionSource<SqliteConnectionFactory> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ReconcileEnqueueOutcome> armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<(string? Key, PathJobObservation Result)> results = Channel.CreateUnbounded<(string?, PathJobObservation)>();
        string? inspecting = null;
        using CancellationTokenSource stop = new();
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> run = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { opened.SetResult(factory); return Task.CompletedTask; },
            // Late native notifications need to start and finish debounce without a test clock tick.
            Watching: new(DecorateFactory: probe.Decorate, DecorateScheduler: inner => ObserveScheduling(inner, armed)),
            IndexingClock: jobClock,
            Reconciliation: new(Disabled: true),
            PathJobs: new(DecorateReader: _ => new ObservingPathReader(
                new WindowsVerifiedPathReader(WindowsDirectoryCursor.QueryNamedPage, readBasic: snapshots.Read),
                key => Volatile.Write(ref inspecting, key)),
                Observe: result => results.Writer.TryWrite((Interlocked.Exchange(ref inspecting, null), result)))));
        try
        {
            ObservedWatch watch = await probe.GetWatchAsync(root.Id);
            Assert.Equal(ReconcileEnqueueOutcome.Queued, await armed.Task.WaitAsync(TestTimeout));
            SqliteConnectionFactory factory = await opened.Task.WaitAsync(TestTimeout);
            SqliteFileEntryRepository files = new(factory);

            await File.WriteAllTextAsync(Path.Combine(selected, original), contents);
            snapshots.Capture(Path.Combine(selected, original));
            await watch.WaitForRecordAsync(RootWatchAction.Created, original);
            await ExpectAsync(original, PathJobOutcome.HashVerified);
            FileEntry first = Assert.IsType<FileEntry>(await files.GetByPathAsync(root.Id, original));
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(contents))), first.Sha256);

            watch.Inject(RootWatchNotification.ForRecords(new RootWatchRecord[] { new(RootWatchAction.Changed, original) }));
            await ExpectAsync(original, PathJobOutcome.HashCurrent);
            Assert.Equal(first, await files.GetByPathAsync(root.Id, original));

            await File.AppendAllTextAsync(Path.Combine(selected, original), appended);
            snapshots.Capture(Path.Combine(selected, original));
            await watch.WaitForRecordAsync(RootWatchAction.Changed, original);
            await ExpectAsync(original, PathJobOutcome.HashVerified);
            FileEntry edited = Assert.IsType<FileEntry>(await files.GetByPathAsync(root.Id, original));
            Assert.Equal(first.Id, edited.Id);
            Assert.Equal(first.Revision + 1, edited.Revision);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(contents + appended))), edited.Sha256);

            await SeedUnseenContentAsync(factory, root.Id, original, jobClock.GetUtcNow());
            Assert.Equal(1, await SyntheticFtsCountAsync(factory));
            File.Move(Path.Combine(selected, original), Path.Combine(selected, renamed));
            snapshots.Capture(Path.Combine(selected, renamed));
            await watch.WaitForRecordAsync(RootWatchAction.RenameOld, original);
            await watch.WaitForRecordAsync(RootWatchAction.RenameNew, renamed);
            await ExpectAsync(original, PathJobOutcome.PathTombstoned);
            await ExpectAsync(renamed, PathJobOutcome.HashVerified);
            FileEntry moved = Assert.IsType<FileEntry>(await files.GetByPathAsync(root.Id, renamed));
            FileEntry retired = Assert.IsType<FileEntry>(await files.GetByPathAsync(root.Id, original));
            Assert.True(retired.IsDeleted);
            Assert.Null(retired.Sha256);
            Assert.Equal(edited.Revision + 1, retired.Revision);
            Assert.Equal(edited.Sha256, moved.Sha256);
            Assert.NotEqual(retired.Id, moved.Id);
            Assert.Equal(0, await SyntheticFtsCountAsync(factory));

            await SeedUnseenContentAsync(factory, root.Id, renamed, jobClock.GetUtcNow());
            string saveAs = Path.Combine(selected, "synthetic-save.tmp");
            const string savedText = "synthetic replacement bytes";
            await File.WriteAllTextAsync(saveAs, savedText);
            File.Move(saveAs, Path.Combine(selected, renamed), overwrite: true);
            snapshots.Capture(Path.Combine(selected, renamed));
            watch.Inject(RootWatchNotification.ForRecords(new RootWatchRecord[] { new(RootWatchAction.Changed, renamed) }));
            await ExpectAsync(renamed, PathJobOutcome.HashVerified);
            FileEntry saved = Assert.IsType<FileEntry>(await files.GetByPathAsync(root.Id, renamed));
            Assert.Equal(moved.Id, saved.Id);
            Assert.Equal(moved.Revision + 1, saved.Revision);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(savedText))), saved.Sha256);
            Assert.Equal(0, await SyntheticFtsCountAsync(factory));

            await SeedUnseenContentAsync(factory, root.Id, renamed, jobClock.GetUtcNow());
            FileEntry withContent = Assert.IsType<FileEntry>(await files.GetByPathAsync(root.Id, renamed));
            watch.Inject(RootWatchNotification.ForRecords(new RootWatchRecord[] { new(RootWatchAction.Changed, renamed) }));
            await ExpectAsync(renamed, PathJobOutcome.HashCurrent);
            Assert.Equal(withContent, await files.GetByPathAsync(root.Id, renamed));
            Assert.Equal(1, await SyntheticFtsCountAsync(factory));
            File.Delete(Path.Combine(selected, renamed));
            await watch.WaitForRecordAsync(RootWatchAction.Deleted, renamed);
            await ExpectAsync(renamed, PathJobOutcome.PathTombstoned);
            Assert.True((await files.GetByPathAsync(root.Id, renamed))?.IsDeleted);
            Assert.Empty(await files.ListChildrenAsync(root.Id, "Nested", null, 10));
            Assert.Equal(0, await SyntheticFtsCountAsync(factory));
            await FtsAssertions.AssertFtsIntegrityAsync(factory);

            Directory.CreateDirectory(Path.Combine(selected, "NewFolder"));
            await File.WriteAllTextAsync(Path.Combine(selected, child), contents);
            await watch.WaitForRecordAsync(RootWatchAction.Created, child);
            await ExpectAsync(child, PathJobOutcome.RootRecheckRequired);
            Assert.Null(await files.GetByPathAsync(root.Id, child));
            Assert.Null(await files.GetByPathAsync(root.Id, "NewFolder"));
            Assert.Equal(1, await ScalarAsync<long>(factory, "SELECT count(*) FROM scan_runs;"));
            Assert.Equal(1, await ScalarAsync<long>(factory,
                "SELECT count(*) FROM index_jobs WHERE dedupe_key = 'root-reconcile' AND status = 'queued';"));

            async Task ExpectAsync(string relativePath, PathJobOutcome expected)
            {
                using CancellationTokenSource deadline = new(TestTimeout);
                while (true)
                {
                    (string? key, PathJobObservation result) = await results.Reader.ReadAsync(deadline.Token);
                    Assert.Equal(root.Id, result.RootId);
                    if (!string.Equals(key, relativePath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (result.Outcome == expected)
                    {
                        return;
                    }

                    // Late duplicate native writes may add a no-op replay.
                    Assert.Equal(PathJobOutcome.HashCurrent, result.Outcome);
                }
            }
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await run);
        Assert.Empty(error.ToString());
        JsonElement[] events = ReadDiagnostics(Data).Where(record => Code(record) == "PATH_JOB_RESULT").ToArray();
        Assert.Contains(events, record => record.GetProperty("job_result").GetString() == "hash_verified");
        Assert.Contains(events, record => record.GetProperty("job_result").GetString() == "path_tombstoned");
        Assert.Contains(events, record => record.GetProperty("job_result").GetString() == "root_recheck_required");
        Assert.All(events, record =>
        {
            AssertRedacted(record.GetRawText(), Path.GetFileName(original), contents);
            Assert.DoesNotContain(Path.GetFileName(child), record.GetRawText(), StringComparison.OrdinalIgnoreCase);
        });

        // The path jobs did not invent the new subtree; a scan can discover it.
        (int exit, _, string restartError) = await RunSinglePassAsync(Data);
        Assert.Equal(0, exit);
        Assert.Empty(restartError);
        using SqliteConnectionFactory reopened = await SqliteConnectionFactory.CreateAsync(Data);
        SqliteFileEntryRepository inventory = new(reopened);
        Assert.True((await inventory.GetByPathAsync(root.Id, original))?.IsDeleted);
        Assert.True((await inventory.GetByPathAsync(root.Id, renamed))?.IsDeleted);
        Assert.Equal(Encoding.UTF8.GetByteCount(contents), (await inventory.GetByPathAsync(root.Id, child))?.SizeBytes);
    }

    [WindowsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForegroundRecursiveDeleteRetiresParentAndSettlesRetainedChildHints(bool parentFirst)
    {
        IndexRoot root = await EnrollEmptyRuntimeRootAsync();
        const string directory = "A";
        const string nested = @"A\B";
        const string leaf = @"A\B\leaf.txt";
        const string sibling = "sibling.txt";
        Directory.CreateDirectory(Path.Combine(root.Path, nested));
        string removedPath = Path.Combine(root.Path, leaf);
        string keptPath = Path.Combine(root.Path, sibling);
        File.WriteAllText(removedPath, "synthetic removed");
        File.WriteAllText(keptPath, "synthetic kept");
        WindowsEnrolledTreeReaderTests.PrimeHashFixture(removedPath);
        WindowsEnrolledTreeReaderTests.StableFileChangeTimes snapshots = new(removedPath);
        TestClock clock = new(DateTimeOffset.UtcNow);
        WatchingProbe watch = new() { RejectArm = true };
        TaskCompletionSource<SqliteConnectionFactory> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Action> wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<PathJobObservation> results = Channel.CreateUnbounded<PathJobObservation>();
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> run = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { opened.SetResult(factory); return Task.CompletedTask; },
            Watching: new(DecorateFactory: watch.Decorate), IndexingClock: clock,
            DecorateReader: _ => new WindowsEnrolledTreeReader(WindowsDirectoryCursor.QueryPage, readBasicInfo: snapshots.Read),
            Reconciliation: new(Disabled: true, CaptureWake: wake.SetResult),
            PathJobs: new(Observe: observation => results.Writer.TryWrite(observation))));
        try
        {
            Action signal = await wake.Task.WaitAsync(TestTimeout);
            SqliteConnectionFactory factory = await opened.Task.WaitAsync(TestTimeout);
            SqliteFileEntryRepository entries = new(factory);
            SqliteIndexJobRepository jobs = new(factory, clock);
            await SeedUnseenContentAsync(factory, root.Id, leaf, clock.GetUtcNow());
            File.Delete(removedPath);
            Directory.Delete(Path.Combine(root.Path, nested));
            Directory.Delete(Path.Combine(root.Path, directory));

            if (!parentFirst)
            {
                await HintAsync(leaf, PathJobOutcome.RootRecheckRequired);
                Assert.Equal(1, await SyntheticFtsCountAsync(factory));
                Assert.False((await entries.GetByPathAsync(root.Id, leaf))?.IsDeleted);
            }

            await HintAsync(directory, PathJobOutcome.PathTombstoned);
            FileEntry tombstone = Assert.IsType<FileEntry>(await entries.GetByPathAsync(root.Id, leaf));
            Assert.True(tombstone.IsDeleted);
            Assert.Equal(0, await SyntheticFtsCountAsync(factory));
            await HintAsync(nested, PathJobOutcome.PathAbsent);
            await HintAsync(leaf, PathJobOutcome.PathAbsent);
            Assert.Equal(tombstone, await entries.GetByPathAsync(root.Id, leaf));
            Assert.Equal(sibling, Assert.Single(await entries.ListChildrenAsync(root.Id, "", null, 10)).RelativePath);
            Assert.Equal("synthetic kept", File.ReadAllText(keptPath));
            Assert.Equal(parentFirst ? 0 : 1, await ScalarAsync<long>(factory,
                "SELECT count(*) FROM index_jobs WHERE dedupe_key = 'root-reconcile' AND status = 'queued';"));

            async Task HintAsync(string relativePath, PathJobOutcome expected)
            {
                Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(root.Id, root.PolicyRevision,
                    [relativePath.ToUpperInvariant()], clock.GetUtcNow(), default));
                signal();
                PathJobObservation result = await results.Reader.ReadAsync(stop.Token);
                Assert.Equal(root.Id, result.RootId);
                Assert.Equal(expected, result.Outcome);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await run.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await run);
        Assert.Empty(error.ToString());
    }

    [WindowsFact]
    public async Task ForegroundHashesAfterTheNtfsQuietWindowAndKeepsTheDigestOnReplay()
    {
        string selected = CreateDirectory("selected");
        const string name = "synthetic-quiet.bin";
        string path = Path.Combine(selected, name);
        byte[] contents = [3, 1, 4, 1, 5];
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
        }

        WatchingProbe probe = new();
        TaskCompletionSource<SqliteConnectionFactory> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<(PathJobObservation Job, DateTimeOffset At)> results = Channel.CreateUnbounded<(PathJobObservation, DateTimeOffset)>();
        TaskCompletionSource caughtUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stop = new();
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> run = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { opened.SetResult(factory); return Task.CompletedTask; },
            Watching: new(DecorateFactory: probe.Decorate),
            Reconciliation: new(Observe: observation =>
            {
                if (observation is { Event: RootReconciliationEvent.Result, Status: ScanStatus.Completed })
                {
                    caughtUp.TrySetResult();
                }
            }),
            PathJobs: new(Observe: result => results.Writer.TryWrite((result, DateTimeOffset.UtcNow)))));
        try
        {
            ObservedWatch watch = await probe.GetWatchAsync(root.Id);
            await caughtUp.Task.WaitAsync(TestTimeout);
            SqliteFileEntryRepository files = new(await opened.Task.WaitAsync(TestTimeout));
            await File.WriteAllBytesAsync(path, contents);
            WindowsEnrolledTreeReaderTests.PrimeHashFixture(path);
            await watch.WaitForRecordAsync(RootWatchAction.Created, name);

            PathJobObservation verified;
            DateTimeOffset verifiedAt;
            using (CancellationTokenSource deadline = new(TestTimeout))
            {
                do
                {
                    (verified, verifiedAt) = await results.Reader.ReadAsync(deadline.Token);
                    Assert.Equal(root.Id, verified.RootId);
                    Assert.Contains(verified.Outcome, new[] { PathJobOutcome.HashRecent, PathJobOutcome.HashVerified });
                }
                while (verified.Outcome != PathJobOutcome.HashVerified);
            }

            FileEntry first = Assert.IsType<FileEntry>(await files.GetByPathAsync(root.Id, name));
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(contents)), first.Sha256);
            DateTimeOffset changedAt = DateTimeOffset.FromFileTime(Assert.IsType<long>(first.NtfsChangeTimeTicks));
            Assert.True(verifiedAt - changedAt >= TimeSpan.FromSeconds(5));
            Assert.True(verifiedAt - first.ModifiedAtFs >= TimeSpan.FromSeconds(5));

            DateTimeOffset replayRequestedAt = DateTimeOffset.UtcNow;
            watch.Inject(RootWatchNotification.ForRecords(new RootWatchRecord[] { new(RootWatchAction.Changed, name) }));
            using CancellationTokenSource replayDeadline = new(TestTimeout);
            PathJobObservation replay;
            DateTimeOffset replayedAt;
            do
            {
                (replay, replayedAt) = await results.Reader.ReadAsync(replayDeadline.Token);
                Assert.Equal(root.Id, replay.RootId);
                Assert.Equal(PathJobOutcome.HashCurrent, replay.Outcome);
            }
            while (replayedAt < replayRequestedAt);

            Assert.NotEqual(verified.JobId, replay.JobId);
            Assert.Equal(first, await files.GetByPathAsync(root.Id, name));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await run);
        Assert.Empty(error.ToString());
    }

    [WindowsFact]
    public async Task ForegroundProcessesWatchHintsAndPeriodicReconciliationTogether()
    {
        IndexRoot root = await EnrollEmptyRuntimeRootAsync();
        const string name = "synthetic-watch-and-periodic.bin";
        string path = Path.Combine(root.Path, name);
        byte[] contents = [3, 1, 4, 1, 5];
        TestClock clock = new(DateTimeOffset.UtcNow.AddHours(1));
        WatchingProbe probe = new();
        TaskCompletionSource<PathJobObservation> verified = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using RuntimeHost host = new(Data, clock, new(DecorateFactory: probe.Decorate),
            pathJobs: new(Observe: job =>
            {
                if (job.Outcome == PathJobOutcome.HashVerified)
                {
                    verified.TrySetResult(job);
                }
            }));
        ObservedWatch watch = await probe.GetWatchAsync(root.Id);
        Assert.Equal(RootMarkerDisposition.Completed, (await host.NextAsync(RootReconciliationEvent.Result)).Outcome?.Disposition);
        SqliteConnectionFactory factory = await host.Storage;
        SqliteScanRunRepository scans = new(factory);
        SqliteIndexJobRepository jobs = new(factory, clock);
        SqliteFileEntryRepository files = new(factory);
        ScanRunSnapshot first = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));

        await File.WriteAllBytesAsync(path, contents);
        WindowsEnrolledTreeReaderTests.PrimeHashFixture(path);
        await watch.WaitForRecordAsync(RootWatchAction.Created, name);
        PathJobObservation rechecked = await verified.Task.WaitAsync(TestTimeout);
        Assert.Equal(root.Id, rechecked.RootId);
        Assert.Equal(PathJobDisposition.Completed, rechecked.Disposition);
        string digest = Convert.ToHexStringLower(SHA256.HashData(contents));
        Assert.Equal(digest, (await files.GetByPathAsync(root.Id, name))?.Sha256);
        Assert.Null(Assert.Single(await jobs.ReadRootWorkAsync([root.Id], default)).Marker);

        RootReconciliationObservation periodic = await host.AdvanceAndReadAsync(TimeSpan.FromMinutes(30), RootReconciliationEvent.Result);
        Assert.Equal(RootMarkerDisposition.Completed, periodic.Outcome?.Disposition);
        ScanRunSnapshot latest = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
        Assert.Equal(first.Generation + 1, latest.Generation);
        Assert.Equal(periodic.CorrelationId, latest.CorrelationId);
        FileEntry persisted = Assert.IsType<FileEntry>(await files.GetByPathAsync(root.Id, name));
        Assert.Equal(latest.Generation, persisted.LastSeenGeneration);
        Assert.Equal(digest, persisted.Sha256);
    }

    [WindowsFact]
    public async Task ForegroundHashSharingRetrySurvivesRestartAndWaitsUntilDue()
    {
        string selected = CreateDirectory("selected");
        const string name = "synthetic-busy.bin", key = "SYNTHETIC-BUSY.BIN";
        string path = Path.Combine(selected, name);
        byte[] contents = [3, 1, 4, 1, 5];
        await File.WriteAllBytesAsync(path, contents);
        WindowsEnrolledTreeReaderTests.PrimeHashFixture(path);
        WindowsEnrolledTreeReaderTests.StableFileChangeTimes snapshots = new(path);
        Channel<byte> polls = Channel.CreateUnbounded<byte>();
        Channel<PathJobObservation> results = Channel.CreateUnbounded<PathJobObservation>();
        int restarted = 0, opens = 0;
        TestClock clock = new(DateTimeOffset.UtcNow.AddHours(1))
        {
            TimerCreated = due =>
            {
                if (Volatile.Read(ref restarted) != 0 && due == TimeSpan.FromSeconds(5))
                {
                    polls.Writer.TryWrite(0);
                }
            },
        };

        using FileStream held = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
            SqliteIndexJobRepository jobs = new(seed, clock);
            Assert.Equal(PathBatchOutcome.Queued, await jobs.TryEnqueuePathsAsync(
                root.Id, root.PolicyRevision, [key], clock.GetUtcNow(), default));
        }

        long jobId = 0;
        DateTimeOffset retryDue = clock.GetUtcNow().AddSeconds(30);
        await RunUntilAsync(async factory =>
        {
            PathJobObservation first = await results.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
            Assert.Equal(root.Id, first.RootId);
            Assert.Equal(PathJobOutcome.HashBusy, first.Outcome);
            Assert.Equal(PathJobDisposition.RetryScheduled, first.Disposition);
            jobId = Assert.IsType<long>(first.JobId);
            Assert.Null((await new SqliteFileEntryRepository(factory).GetByPathAsync(root.Id, name))?.Sha256);
        });

        const string PendingRetry =
            """
            SELECT next_attempt_at FROM index_jobs AS j
            JOIN path_recheck_jobs AS p ON p.job_id = j.id
            WHERE j.id = $id AND j.status = 'queued' AND j.attempts = 1 AND j.error_message = 'hash_busy'
                AND p.path_key = 'SYNTHETIC-BUSY.BIN' AND p.pacing_only = 0;
            """;
        using (SqliteConnectionFactory reopened = await SqliteConnectionFactory.CreateAsync(Data))
        {
            Assert.Equal(UtcTimestamp.Format(retryDue), await ScalarAsync<string>(reopened, PendingRetry, jobId));
        }

        Volatile.Write(ref restarted, 1);
        await RunUntilAsync(async factory =>
        {
            await polls.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
            clock.Advance(retryDue - clock.GetUtcNow() - TimeSpan.FromMilliseconds(1));
            await polls.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
            Assert.Equal(0, Volatile.Read(ref opens));
            Assert.Equal(UtcTimestamp.Format(retryDue), await ScalarAsync<string>(factory, PendingRetry, jobId));
            FileEntry before = Assert.IsType<FileEntry>(await new SqliteFileEntryRepository(factory).GetByPathAsync(root.Id, name));
            Assert.Null(before.Sha256);

            held.Dispose();
            clock.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(new PathJobObservation(jobId, root.Id, PathJobOutcome.HashVerified, PathJobDisposition.Completed),
                await results.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout));
            FileEntry after = Assert.IsType<FileEntry>(await new SqliteFileEntryRepository(factory).GetByPathAsync(root.Id, name));
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(contents)), after.Sha256);
            Assert.Equal(1, Volatile.Read(ref opens));
            Assert.Equal(2, await ScalarAsync<long>(factory, "SELECT attempts FROM index_jobs WHERE id = $id;", jobId));
        });

        async Task RunUntilAsync(Func<SqliteConnectionFactory, Task> check)
        {
            TaskCompletionSource<SqliteConnectionFactory> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource stop = new();
            using StartupOutput output = new();
            using StringWriter error = new(CultureInfo.InvariantCulture);
            Task<int> run = RunForegroundAsync(Data, output, error, stop.Token, new(
                BeforeMigration: (factory, _) => { opened.SetResult(factory); return Task.CompletedTask; },
                DecorateReader: _ => new WindowsEnrolledTreeReader(WindowsDirectoryCursor.QueryPage, readBasicInfo: snapshots.Read),
                Watching: new(RootMarkersOnly: true),
                IndexingClock: clock,
                Reconciliation: new(Disabled: true),
                PathJobs: new(DecorateReader: _ => new ObservingPathReader(
                    new WindowsVerifiedPathReader(WindowsDirectoryCursor.QueryNamedPage, readBasic: snapshots.Read), pathKey =>
                    {
                        if (pathKey == key && Volatile.Read(ref restarted) != 0)
                        {
                            Interlocked.Increment(ref opens);
                        }
                    }), Observe: result => results.Writer.TryWrite(result))));
            try
            {
                await check(await opened.Task.WaitAsync(TestTimeout));
            }
            finally
            {
                await stop.CancelAsync();
                await run.WaitAsync(TestTimeout);
            }

            Assert.Equal(0, await run);
            Assert.Empty(error.ToString());
        }
    }

    [WindowsFact]
    public async Task StartupRecoveryPromotesTheFinalExpiredPathsSuccessorAndKeepsTheRootMarker()
    {
        string selected = CreateDirectory("selected");
        const string name = "synthetic-recovered.txt";
        string path = Path.Combine(selected, name);
        await File.WriteAllTextAsync(path, "synthetic");
        WindowsEnrolledTreeReaderTests.StableFileChangeTimes snapshots = new(path);
        string key = name.ToUpperInvariant();
        IndexRoot root;
        long oldJob;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
            TestClock clock = new(DateTimeOffset.UtcNow.AddMinutes(-5));
            SqliteIndexJobRepository jobs = new(seed, clock);
            await jobs.TryEnqueueAsync(root.Id, root.PolicyRevision, clock.GetUtcNow(), default);
            await jobs.TryEnqueuePathsAsync(root.Id, root.PolicyRevision, [key], clock.GetUtcNow(), default);
            TimeSpan leaseTime = TimeSpan.FromMinutes(1);
            PathRecheckLease lease = Assert.IsType<PathRecheckLease>(await jobs.ClaimPathAsync("first", leaseTime, [], default));
            oldJob = lease.Id;
            clock.Advance(leaseTime);
            Assert.Equal(2, (await jobs.ClaimPathAsync("second", leaseTime, [], default))?.Attempt);
            clock.Advance(leaseTime);
            Assert.Equal(3, (await jobs.ClaimPathAsync("third", leaseTime, [], default))?.Attempt);
            await jobs.TryEnqueuePathsAsync(root.Id, root.PolicyRevision, [key], clock.GetUtcNow(), default);
        }

        TaskCompletionSource<PathJobObservation> settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SqliteConnectionFactory> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestClock jobClock = new(DateTimeOffset.UtcNow)
        {
            TimerCreated = due =>
            {
                if (due == TimeSpan.FromSeconds(5))
                {
                    idle.TrySetResult();
                }
            },
        };
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> run = RunForegroundAsync(Data, output, error, stop.Token,
            new(BeforeMigration: (factory, _) => { opened.SetResult(factory); return Task.CompletedTask; },
                DecorateReader: _ => new WindowsEnrolledTreeReader(WindowsDirectoryCursor.QueryPage, readBasicInfo: snapshots.Read),
                Watching: new(DecorateFactory: new WatchingProbe { RejectArm = true }.Decorate),
                IndexingClock: jobClock,
                Reconciliation: new(Disabled: true),
                PathJobs: new(DecorateReader: _ => new WindowsVerifiedPathReader(WindowsDirectoryCursor.QueryNamedPage, readBasic: snapshots.Read),
                    Observe: result => settled.TrySetResult(result))));
        try
        {
            await idle.Task.WaitAsync(TestTimeout);
            Assert.False(settled.Task.IsCompleted);
            string due = await ScalarAsync<string>(await opened.Task.WaitAsync(TestTimeout),
                """
                SELECT j.next_attempt_at FROM index_jobs AS j JOIN path_recheck_jobs AS p ON p.job_id = j.id
                WHERE j.status = 'queued';
                """);
            jobClock.Advance(UtcTimestamp.Parse(due) - jobClock.GetUtcNow());
            PathJobObservation successor = await settled.Task.WaitAsync(TestTimeout);
            Assert.Equal(root.Id, successor.RootId);
            Assert.NotEqual(oldJob, successor.JobId);
            Assert.Equal(PathJobOutcome.HashCurrent, successor.Outcome);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await run);
        Assert.Empty(error.ToString());
        Assert.Contains("recovered_leases=1", output.ToString());
        using SqliteConnectionFactory reopened = await SqliteConnectionFactory.CreateAsync(Data);
        FileEntry entry = Assert.IsType<FileEntry>(await new SqliteFileEntryRepository(reopened).GetByPathAsync(root.Id, name));
        Assert.Equal(1, entry.Revision);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData("synthetic"u8)), entry.Sha256);
        Assert.Equal("lease_expired", await ScalarAsync<string>(reopened, "SELECT error_message FROM index_jobs WHERE id = $id;", oldJob));
        Assert.Equal(0, await ScalarAsync<long>(reopened, "SELECT count(*) FROM path_recheck_jobs;"));
        Assert.Equal(1, await ScalarAsync<long>(reopened,
            "SELECT count(*) FROM index_jobs WHERE dedupe_key = 'root-reconcile' AND status = 'queued';"));
    }

    [WindowsFact]
    public async Task WatchFaultCancelsAnUnfaultedJobAndDrainsBothBeforeReleasingStorage()
    {
        string selected = CreateDirectory("selected");
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
        }

        TaskCompletionSource<Action> refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ReconcileEnqueueOutcome> armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int failWatch = 0;
        WatchingProbe probe = new()
        {
            Recheck = _ => Volatile.Read(ref failWatch) == 0 ? null
                : throw new InvalidOperationException("Synthetic watch fault.")
        };
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> run = RunForegroundAsync(Data, output, error, stop.Token, new(
            Watching: new(DecorateFactory: probe.Decorate, CaptureRefresh: refresh.SetResult,
                DecorateScheduler: inner => ObserveScheduling(inner, armed)),
            PathJobs: new(DecorateReader: inner => new BlockingPathReader(inner, entered, cancelled, drain.Task)),
            IndexingClock: new TestClock(DateTimeOffset.UtcNow.AddHours(1)), Reconciliation: new(Disabled: true)));
        try
        {
            ObservedWatch watch = await probe.GetWatchAsync(root.Id);
            Assert.Equal(ReconcileEnqueueOutcome.Queued, await armed.Task.WaitAsync(TestTimeout));
            Action requestRefresh = await refresh.Task.WaitAsync(TestTimeout);
            const string name = "private-synthetic-file.txt";
            await File.WriteAllTextAsync(Path.Combine(selected, name), "private-synthetic-content");
            await watch.WaitForRecordAsync(RootWatchAction.Created, name);
            await entered.Task.WaitAsync(TestTimeout);

            Volatile.Write(ref failWatch, 1);
            requestRefresh();
            await Task.WhenAll(cancelled.Task, watch.Drained.Task).WaitAsync(TestTimeout);
            WorkerStorageOpenException busy = await Assert.ThrowsAsync<WorkerStorageOpenException>(async () =>
            {
                using WorkerStorageOwner _ = await SqliteConnectionFactory.CreateForWorkerAsync(Data);
            });
            Assert.Equal(WorkerStorageFailure.LeaseBusy, busy.Failure);
        }
        finally
        {
            drain.TrySetResult();
            stop.Cancel();
            await run.WaitAsync(TestTimeout);
        }

        Assert.Equal(8, await run);
        Assert.Contains("HOST_WORKER_FAILED", error.ToString());
        AssertRedacted(error.ToString(), "private-synthetic-file.txt", "private-synthetic-content");
        Assert.DoesNotContain("Synthetic watch fault.", error.ToString(), StringComparison.OrdinalIgnoreCase);
        using WorkerStorageOwner next = await SqliteConnectionFactory.CreateForWorkerAsync(Data);
        Assert.Equal(1, await ScalarAsync<long>(next.Factory,
            """
            SELECT count(*) FROM index_jobs j JOIN path_recheck_jobs p ON p.job_id = j.id
            WHERE j.status = 'queued' AND j.attempts = 0;
            """));
        Assert.Equal(0, await ScalarAsync<long>(next.Factory, "SELECT count(*) FROM file_entries;"));
    }

    private sealed class ObservingPathReader(IVerifiedPathReader inner, Action<string> inspect,
        Func<IndexRoot, PathJobOutcome?>? probe = null) : IVerifiedPathReader
    {
        public VerifiedRootProbe ProbeRoot(IndexRoot root, CancellationToken token) =>
            probe?.Invoke(root) is { } failure ? new(failure) : inner.ProbeRoot(root, token);
        public VerifiedPathLookup Open(IndexRoot root, RootExclusionSnapshot exclusions, string pathKey, CancellationToken token,
            IndexedPathEndpoint? indexed = null)
        {
            inspect(pathKey);
            return inner.Open(root, exclusions, pathKey, token, indexed);
        }
    }

    private sealed class BlockingPathReader(IVerifiedPathReader inner, TaskCompletionSource entered,
        TaskCompletionSource cancelled, Task drain) : IVerifiedPathReader
    {
        public VerifiedRootProbe ProbeRoot(IndexRoot root, CancellationToken token) => inner.ProbeRoot(root, token);
        public VerifiedPathLookup Open(IndexRoot root, RootExclusionSnapshot exclusions, string pathKey, CancellationToken token,
            IndexedPathEndpoint? indexed = null)
        {
            VerifiedPathLookup lookup = inner.Open(root, exclusions, pathKey, token, indexed);
            return lookup is VerifiedPathLookup.Opened opened
                ? new VerifiedPathLookup.Opened(new BlockingFile(opened.File, entered, cancelled, drain))
                : lookup;
        }

        private sealed class BlockingFile(IVerifiedPathFile inner, TaskCompletionSource entered, TaskCompletionSource cancelled,
            Task drain) : IVerifiedPathFile
        {
            public VerifiedPathObservation Observation => inner.Observation;
            public PathJobOutcome? Recheck(CancellationToken token) => inner.Recheck(token);
            public void Dispose() => inner.Dispose();
            public async ValueTask<VerifiedPathHash> HashAsync(CancellationToken token)
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                finally
                {
                    cancelled.TrySetResult();
                    await drain.WaitAsync(TestTimeout);
                }

                throw new InvalidOperationException("The synthetic hash must be cancelled.");
            }
        }
    }
}
