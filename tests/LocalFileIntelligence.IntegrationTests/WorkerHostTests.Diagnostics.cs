using System.Globalization;
using System.Text.Json;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Indexer;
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
    [WindowsFact]
    public async Task RetryRejectedByNewerPolicyIsInformationalAfterTheScanCommits()
    {
        IndexRoot root = await EnrollEmptyRuntimeRootAsync();
        bool failWalk = false;
        TestClock clock = new(DateTimeOffset.UtcNow);
        WatchingProbe watch = new() { RejectArm = true };
        await using RuntimeHost host = new(Data, clock, new(DecorateFactory: watch.Decorate),
            decorateReader: inner => new SelectTreeReader(inner, () => Volatile.Read(ref failWalk)
                ? new RootEnumerationRecord.Fatal(RootEnumerationFailure.VolumeUnavailable) : null));
        await host.Started.WaitAsync(TestTimeout);
        SqliteConnectionFactory factory = await host.Storage;
        // Make a newer policy visible after the failed scan commits but before its retry is admitted.
        await ExecuteAsync(factory,
            """
            CREATE TRIGGER supersede_synthetic_retry AFTER UPDATE OF status ON scan_runs
            WHEN OLD.scan_type = 'reconciliation' AND NEW.reason_code = 'volume_unavailable'
            BEGIN
                UPDATE index_roots SET policy_revision = policy_revision + 1, index_revision = index_revision + 1
                WHERE id = NEW.root_id;
            END;
            """);
        Volatile.Write(ref failWalk, true);

        RootReconciliationObservation rejected = await host.AdvanceAndReadAsync(TimeSpan.FromMinutes(30),
            RootReconciliationEvent.OutcomeUnrecorded);
        Assert.Equal(RootReconciliationIssue.SettlementRejected, rejected.Issue);
        ScanRunSnapshot scan = Assert.IsType<ScanRunSnapshot>(await new SqliteScanRunRepository(factory).GetLatestAsync(root.Id));
        Assert.Equal(rejected.CorrelationId, scan.CorrelationId);
        Assert.Equal(ScanStatus.Failed, scan.Status);
        Assert.Equal(ScanTerminalReason.VolumeUnavailable, scan.Reason);
        Assert.Equal(root.PolicyRevision + 1, (await new SqliteIndexRootRepository(factory).GetByIdAsync(root.Id))?.PolicyRevision);
        await host.StopAsync();

        AssertUncommittedDiagnostic(rejected, "outcome_unrecorded", "settlement_rejected", "info");
    }

    private void AssertUncommittedDiagnostic(RootReconciliationObservation observation, string stage, string reason,
        string level, string? privateText = null)
    {
        JsonElement record = Assert.Single(ReadDiagnostics(Data), record => Code(record) == "ROOT_RECONCILE_UNCOMMITTED");
        Assert.Equal(observation.CorrelationId, record.GetProperty("correlation_id").GetGuid());
        Assert.Equal(observation.RootId, record.GetProperty("root_id").GetInt64());
        Assert.Equal(stage, record.GetProperty("reconcile_stage").GetString());
        Assert.Equal(reason, record.GetProperty("reconcile_reason").GetString());
        Assert.Equal(level, record.GetProperty("level").GetString());
        Assert.False(record.TryGetProperty("pass_id", out _));
        Assert.False(record.TryGetProperty("reconcile_disposition", out _));
        AssertRedacted(record.GetRawText(), contents: privateText);
    }

    [WindowsFact]
    public async Task IdleDiagnosticsAreReadableAndSummariesSurviveCooperativeRestarts()
    {
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(() => idle.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token);
        JsonElement first;
        try
        {
            await idle.Task.WaitAsync(TestTimeout);
            first = Assert.Single(ReadDiagnostics(Data), record => Code(record) == "WORKER_STARTUP_PASS");
            Guid correlation = ReadStdoutCorrelation(output.ToString());
            Assert.Equal(correlation, first.GetProperty("correlation_id").GetGuid());
            Assert.Equal(correlation, first.GetProperty("pass_id").GetGuid());
            Assert.Equal(0, first.GetProperty("scanned_roots").GetInt32());
        }
        finally
        {
            stop.Cancel();
            await host.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await host);
        Assert.Empty(error.ToString());
        for (int i = 0; i < 2; i++)
        {
            (int exit, string stdout, string stderr) = await RunSinglePassAsync(Data);
            Assert.Equal(0, exit);
            Assert.Empty(stderr);
            Guid correlation = ReadStdoutCorrelation(stdout);
            JsonElement summary = Assert.Single(ReadDiagnostics(Data), record =>
                Code(record) == "WORKER_STARTUP_PASS" && record.GetProperty("correlation_id").GetGuid() == correlation);
            Assert.NotEqual(first.GetProperty("worker_id").GetGuid(), summary.GetProperty("worker_id").GetGuid());
        }

        Assert.Equal(3, ReadDiagnostics(Data).Count(record => Code(record) == "WORKER_STOPPING"));
    }

    [WindowsFact]
    public async Task MalformedDiagnosticHeaderDoesNotPreventAWorkerStart()
    {
        Directory.CreateDirectory(Data);
        File.WriteAllBytes(DiagnosticSlotPath(Data, 0), [.. """{"\uDC00":1}"""u8, (byte)'\n']);

        (int exit, string stdout, string stderr) = await RunSinglePassAsync(Data);

        Assert.Equal(0, exit);
        Assert.Contains("scanned_roots=0", stdout, StringComparison.Ordinal);
        Assert.Empty(stderr);
        JsonElement[] records = ReadDiagnostics(Data);
        Assert.Single(records, record => Code(record) == "DIAGNOSTICS_ROTATED");
        Assert.Single(records, record => Code(record) == "WORKER_STOPPING");
    }

    [WindowsFact]
    public async Task ConsecutiveMigrationFailuresRemainVisibleWithDistinctWorkerIds()
    {
        using (SqliteConnectionFactory seed = await SqliteConnectionFactory.CreateAsync(Data))
        {
            await ExecuteAsync(seed, "CREATE TABLE synthetic_unmigrated_table(value TEXT);");
        }

        for (int i = 0; i < 2; i++)
        {
            (int exit, string stdout, string stderr) = await RunSinglePassAsync(Data);
            Assert.Equal(7, exit);
            Assert.Empty(stdout);
            Assert.StartsWith("MIGRATION_FAILED:", Assert.Single(Lines(stderr)), StringComparison.Ordinal);
            AssertRedacted(stderr);
        }

        JsonElement[] failures = ReadDiagnostics(Data).Where(record => Code(record) == "MIGRATION_FAILED").ToArray();
        Assert.Equal(2, failures.Length);
        Assert.NotEqual(failures[0].GetProperty("worker_id").GetGuid(), failures[1].GetProperty("worker_id").GetGuid());
        Assert.All(failures, record =>
        {
            Assert.Equal("migrating", record.GetProperty("phase").GetString());
            Assert.Equal("error", record.GetProperty("level").GetString());
            AssertRedacted(record.GetRawText(), "synthetic_unmigrated_table");
        });
    }

    [WindowsTheory]
    [InlineData("open", "")]
    [InlineData("migration_hook", "access")]
    [InlineData("reader", "sqlite")]
    public async Task PathBearingWorkerExceptionsAreReducedToAllowlistedDetails(string stage, string category)
    {
        const string filename = "private-exception-name.txt";
        string message = Path.Combine(Fixture, filename);
        WorkerRunHooks hooks = stage switch
        {
            "open" => new(OpenStorage: (_, _) => Task.FromException<WorkerStorageOwner>(new IOException(message))),
            "migration_hook" => new(BeforeMigration: (_, _) => Task.FromException(new UnauthorizedAccessException(message))),
            _ => new(DecorateReader: _ => throw new SqliteException(message, 10, 266)),
        };

        (int exit, string stdout, string stderr) = await RunSinglePassAsync(Data, hooks);
        Assert.Equal(8, exit);
        Assert.Empty(stdout);
        Assert.StartsWith("HOST_WORKER_FAILED:", Assert.Single(Lines(stderr)), StringComparison.Ordinal);
        AssertRedacted(stderr, filename);
        if (stage == "open")
        {
            Assert.False(Directory.Exists(Data));
        }
        else
        {
            JsonElement[] records = ReadDiagnostics(Data);
            JsonElement failure = Assert.Single(records, record => Code(record) == "HOST_WORKER_FAILED");
            Assert.Equal(category, failure.GetProperty("failure_category").GetString());
            if (stage == "reader")
            {
                Assert.Equal(266, failure.GetProperty("sqlite_extended_error").GetInt32());
            }

            Assert.All(records, record => AssertRedacted(record.GetRawText(), filename));
        }
    }

    [WindowsFact]
    public async Task BusySlotCanRecoverDuringTheFinalWriteWithoutAffectingWorkerExit()
    {
        Directory.CreateDirectory(Data);
        string path = DiagnosticSlotPath(Data, 0);
        File.WriteAllBytes(path, []);
        using FileStream held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(() => idle.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token);
        try
        {
            await idle.Task.WaitAsync(TestTimeout);
            Assert.Contains("reason=slot_busy lost_records=1", Assert.Single(Lines(error.ToString())), StringComparison.Ordinal);
        }
        finally
        {
            held.Dispose();
            stop.Cancel();
            await host.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await host);
        Assert.Contains("scanned_roots=0", output.ToString(), StringComparison.Ordinal);
        JsonElement final = Assert.Single(ReadDiagnostics(Data), record => Code(record) == "WORKER_STOPPING");
        Assert.Equal(4, final.GetProperty("lost_records").GetInt64());
        Assert.Collection(Lines(error.ToString()),
            line => Assert.StartsWith("DIAGNOSTICS_WRITE_FAILED ", line, StringComparison.Ordinal),
            line => Assert.Contains("reason=slot_busy lost_records=4", line, StringComparison.Ordinal));
    }

    [WindowsFact]
    public async Task RepeatedSlotOpenBudgetExpiryBacksOffUntilTheFinalAttempt()
    {
        Directory.CreateDirectory(Data);
        File.WriteAllBytes(DiagnosticSlotPath(Data, 0), []);
        TestClock clock = new();
        TimeSpan budget = TimeSpan.FromMilliseconds(20);
        int opened = 0;
        WorkerRunHooks hooks = new(Diagnostics: new(Clock: clock, Budget: budget, DecorateSlot: slot =>
        {
            if (++opened <= 2)
            {
                clock.Advance(budget);
            }

            return slot;
        }));

        (int exit, string stdout, string stderr) = await RunSinglePassAsync(Data, hooks);

        Assert.Equal(0, exit);
        Assert.Contains("scanned_roots=0", stdout, StringComparison.Ordinal);
        Assert.Equal(new[] { "DIAGNOSTICS_SEGMENT", "WORKER_STOPPING" }, ReadDiagnostics(Data).Select(Code));
        JsonElement final = Assert.Single(ReadDiagnostics(Data), record => Code(record) == "WORKER_STOPPING");
        Assert.Equal(4, final.GetProperty("lost_records").GetInt64());
        Assert.Collection(Lines(stderr),
            line => Assert.Contains("reason=budget lost_records=1", line, StringComparison.Ordinal),
            line =>
            {
                Assert.StartsWith("DIAGNOSTICS_WRITE_RECOVERED ", line, StringComparison.Ordinal);
                Assert.Contains("reason=budget lost_records=4", line, StringComparison.Ordinal);
            });
    }

    [WindowsFact]
    public async Task SlowSuccessfulWritesDoNotDropTheSummaryOrPreventCooperativeStop()
    {
        TestClock clock = new();
        TimeSpan budget = TimeSpan.FromMilliseconds(20);
        TimeSpan delay = TimeSpan.FromMilliseconds(60);
        WorkerRunHooks hooks = new(ShutdownTimeout: budget, DrainTimeout: TimeSpan.FromSeconds(5),
            Diagnostics: new(Clock: clock, Budget: budget, DecorateSlot: slot => new ObservedDiagnosticSlot(slot, BeforeWrite)));

        (int exit, string stdout, string stderr) = await RunSinglePassAsync(Data, hooks);

        Assert.Equal(0, exit);
        Assert.Contains("WORKER_STARTUP_PASS", stdout, StringComparison.Ordinal);
        Assert.Empty(stderr);
        Assert.Equal(new[] { "WORKER_RECOVERY_COMPLETED", "WORKER_STARTUP_PASS", "WORKER_STOPPING" },
            ReadDiagnostics(Data).TakeLast(3).Select(Code));

        void BeforeWrite(ReadOnlySpan<byte> record)
        {
            if (record.IndexOf("WORKER_RECOVERY_COMPLETED"u8) >= 0 || record.IndexOf("WORKER_STOPPING"u8) >= 0)
            {
                clock.Advance(delay);
                Thread.Sleep(delay);
            }
        }
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsafeSlotDisablesWritesWithoutTouchingOtherSlotsOrTargets(bool hardLink)
    {
        Directory.CreateDirectory(Data);
        byte[] otherSlot = new byte[WorkerDiagnostics.SlotBytes + 1];
        File.WriteAllBytes(DiagnosticSlotPath(Data, 0), otherSlot);
        string target = Path.Combine(Fixture, "not-diagnostics.txt");
        File.WriteAllText(target, "synthetic target");
        string unsafeSlot = DiagnosticSlotPath(Data, 2);
        if (hardLink)
        {
            CreateFixtureHardLink(unsafeSlot, target);
        }
        else
        {
            Directory.CreateDirectory(unsafeSlot);
        }

        (int exit, string stdout, string stderr) = await RunSinglePassAsync(Data);
        Assert.Equal(0, exit);
        Assert.Contains("WORKER_STARTUP_PASS", stdout, StringComparison.Ordinal);
        Assert.Contains("reason=slot_unsafe", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("DIAGNOSTICS_WRITE_RECOVERED", stderr, StringComparison.Ordinal);
        Assert.Equal(otherSlot, File.ReadAllBytes(DiagnosticSlotPath(Data, 0)));
        Assert.Equal("synthetic target", File.ReadAllText(target));
        Assert.False(File.Exists(DiagnosticSlotPath(Data, 1)));
        Assert.False(File.Exists(DiagnosticSlotPath(Data, 3)));
        AssertRedacted(stderr, "not-diagnostics.txt");
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedStopWriteOrCloseStillReleasesOwnership(bool failClose)
    {
        WorkerRunHooks hooks = new(Diagnostics: new(DecorateSlot: slot => new ObservedDiagnosticSlot(slot,
            beforeWrite: failClose ? null : BeforeWrite, afterClose: failClose ? Fail : null)));
        (int exit, string stdout, string stderr) = await RunSinglePassAsync(Data, hooks);
        Assert.Equal(0, exit);
        Assert.Contains("WORKER_STARTUP_PASS", stdout, StringComparison.Ordinal);
        Assert.Contains(failClose ? "reason=close lost_records=0" : "reason=io lost_records=1",
            Assert.Single(Lines(stderr)), StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic slot fault", stderr, StringComparison.Ordinal);
        using WorkerStorageOwner next = await SqliteConnectionFactory.CreateForWorkerAsync(Data);

        static void BeforeWrite(ReadOnlySpan<byte> record)
        {
            if (record.IndexOf("WORKER_STOPPING"u8) >= 0)
            {
                Fail();
            }
        }

        static void Fail() => throw new IOException("synthetic slot fault");
    }

    private static string DiagnosticSlotPath(string data, int slot) =>
        Path.Combine(data, FormattableString.Invariant($"worker-diagnostics-{slot}.jsonl"));

    private static JsonElement[] ReadDiagnostics(string data) =>
        Enumerable.Range(0, WorkerStorageOwner.DiagnosticSlotCount)
            .Select(index => DiagnosticSlotPath(data, index))
            .Where(File.Exists)
            .SelectMany(path =>
            {
                using FileStream file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using MemoryStream bytes = new();
                file.CopyTo(bytes);
                return Parse(bytes.ToArray());
            }).ToArray();

    private static Guid ReadStdoutCorrelation(string line) => Guid.Parse(line.Split(' ')[1]["correlation_id=".Length..]);

    private static string[] Lines(string output) => output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    private delegate void BeforeDiagnosticWrite(ReadOnlySpan<byte> record);

    private sealed class ObservedDiagnosticSlot(
        IDiagnosticSlot inner, BeforeDiagnosticWrite? beforeWrite, Action? afterClose = null) : IDiagnosticSlot
    {
        public long Length => inner.Length;
        public int Read(Span<byte> destination, long offset) => inner.Read(destination, offset);
        public void SetLength(long length) => inner.SetLength(length);

        public void Write(ReadOnlySpan<byte> record, long offset)
        {
            beforeWrite?.Invoke(record);
            inner.Write(record, offset);
        }

        public void Dispose()
        {
            inner.Dispose();
            afterClose?.Invoke();
        }
    }
}
