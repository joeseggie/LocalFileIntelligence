using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using LocalFileIntelligence.Application.Enrollment;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using LocalFileIntelligence.WindowsService.Diagnostics;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using static LocalFileIntelligence.IntegrationTests.WorkerDiagnosticsTests;

namespace LocalFileIntelligence.IntegrationTests;

[CollectionDefinition(nameof(WorkerHostCollection), DisableParallelization = true)]
public sealed class WorkerHostCollection;

[Collection(nameof(WorkerHostCollection))]
[SupportedOSPlatform("windows")]
public sealed partial class WorkerHostTests : IDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);
    private string? _fixture;
    private string Fixture => _fixture ??= Directory.CreateDirectory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"lfi-worker-{Guid.NewGuid():N}")).FullName;

    private string Data => Path.Combine(Fixture, "data");

    [WindowsTheory]
    [InlineData("S-1-5-21-1-2-3-1001", true)]
    [InlineData("S-1-5-21-4294967295-2-3-500", true)]
    [InlineData("S-1-12-1-1-2-3-4", true)]
    [InlineData("S-1-5-21-1-2-3-501", false)]
    [InlineData("S-1-5-21-1-2-3-503", false)]
    [InlineData("S-1-5-21-1-2-3-504", false)]
    [InlineData("S-1-5-18", false)]
    [InlineData("S-1-5-19", false)]
    [InlineData("S-1-5-20", false)]
    [InlineData("S-1-5-7", false)]
    [InlineData("S-1-5-80-1-2-3-4-5", false)]
    [InlineData("S-1-5-82-1-2-3-4-5", false)]
    [InlineData("S-1-5-90-0-1", false)]
    [InlineData("S-1-5-32-544", false)]
    [InlineData("S-1-5-21-1-2-3", false)]
    [InlineData(null, false)]
    public void OnlyOwnerAccountSidShapesAreAccepted(string? sid, bool allowed) =>
        Assert.Equal(allowed, WorkerCommand.IsOwnerSid(sid));

    [WindowsFact]
    public async Task UnsupportedIdentityFailsBeforeCreatingStorage()
    {
        IServiceHealthQueries? health = null;
        (int exit, string output, string error) = await RunSinglePassAsync(Data,
            new(GetUserSid: () => "S-1-5-18", CaptureHealthQueries: value => health = value));

        Assert.Equal(4, exit);
        Assert.Empty(output);
        Assert.Contains("HOST_IDENTITY_UNSUPPORTED", error);
        AssertRedacted(error);
        Assert.False(Directory.Exists(Data));
        await AssertHostFailureAsync(health, ServicePhase.Starting, "HOST_IDENTITY_UNSUPPORTED");
    }

    [WindowsFact]
    public async Task ForegroundIndexesEnabledRootsWithoutClientsAndKeepsGoingAfterAReplacedRoot()
    {
        string replaced = CreateDirectory("replaced");
        const string selectedName = "private-synthetic-selected";
        string selected = CreateDirectory(selectedName);
        string disabled = CreateDirectory("disabled");
        string unregistered = CreateDirectory("unregistered");
        const string relativePath = @"folder\synthetic-filename.txt";
        const string contents = "The quick brown fox jumps over the lazy dog";
        Directory.CreateDirectory(Path.Combine(selected, "folder"));
        File.WriteAllText(Path.Combine(selected, relativePath), contents);
        WindowsEnrolledTreeReaderTests.PrimeHashFixture(Path.Combine(selected, relativePath));
        File.WriteAllText(Path.Combine(selected, "excluded.txt"), "excluded");
        File.WriteAllText(Path.Combine(disabled, "disabled.txt"), "disabled");
        File.WriteAllText(Path.Combine(unregistered, "unregistered.txt"), "outside");

        IndexRoot good;
        IndexRoot inactive;
        IndexRoot bad;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            SqliteIndexRootRepository roots = new(seed);
            bad = await EnrollAsync(roots, replaced);
            good = await EnrollAsync(roots, selected);
            inactive = await EnrollAsync(roots, disabled, enabled: false);
            good = await roots.ReplaceExclusionsAsync(good.Id, good.PolicyRevision,
                [new("excluded.txt", false)], DateTimeOffset.UtcNow);
        }

        Directory.Move(replaced, replaced + "-original");
        Directory.CreateDirectory(replaced);
        (int exit, string output, string error) = await RunSinglePassAsync(Data);

        Assert.Equal(0, exit);
        Assert.Empty(error);
        const string uuid = "[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}";
        Assert.Collection(output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries),
            line => Assert.Matches($"^root_replaced correlation_id={uuid} hash_coverage=incomplete$", line),
            line => Assert.Matches($"^SCAN_COMPLETED correlation_id={uuid} hash_coverage=complete$", line),
            line => Assert.Matches($"^WORKER_STARTUP_PASS correlation_id={uuid} recovered_scans=0 recovered_leases=0 scanned_roots=2 deferred_roots=0 overlapping_roots=0$", line));
        AssertRedacted(output + error, "synthetic-filename.txt", contents);

        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(Data);
        SqliteIndexRootRepository savedRoots = new(factory);
        SqliteScanRunRepository scans = new(factory);
        SqliteFileEntryRepository entries = new(factory);
        Assert.Equal(3, (await savedRoots.ListAsync()).Count);
        ScanRunSnapshot rejected = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(bad.Id));
        Assert.Equal(ScanTerminalReason.RootReplaced, rejected.Reason);
        Assert.Null(await scans.GetLatestAsync(inactive.Id));
        Assert.Empty(await entries.ListChildrenAsync(inactive.Id, string.Empty, null, 10));
        ScanRunSnapshot successful = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(good.Id));
        Assert.True(successful.Status == ScanStatus.Completed, output);
        Assert.Equal(new ScanProgress(2, 2, 0), successful.Progress);
        Assert.True(successful.VerifiedEnd);
        Assert.Equal(IndexEntryType.Directory, (await entries.GetByPathAsync(good.Id, "folder"))?.EntryType);
        FileEntry file = Assert.IsType<FileEntry>(await entries.GetByPathAsync(good.Id, relativePath));
        Assert.Equal(relativePath, file.RelativePath);
        Assert.Equal("d7a8fbb307d7809469ca9abcb0082e4f8d5651e46d3cdb762d02d0bf37c9e592", file.Sha256);
        Assert.Null(await entries.GetByPathAsync(good.Id, "excluded.txt"));

        JsonElement[] records = ReadDiagnostics(Data);
        JsonElement scanFailure = Assert.Single(records, record => Code(record) == "root_replaced");
        JsonElement scanSuccess = Assert.Single(records, record => Code(record) == "SCAN_COMPLETED");
        JsonElement summary = Assert.Single(records, record => Code(record) == "WORKER_STARTUP_PASS");
        string[] lines = Lines(output);
        Assert.Equal(ReadStdoutCorrelation(lines[0]), rejected.CorrelationId);
        Assert.Equal(ReadStdoutCorrelation(lines[1]), successful.CorrelationId);
        Assert.Equal(rejected.CorrelationId, scanFailure.GetProperty("correlation_id").GetGuid());
        Assert.Equal(successful.CorrelationId, scanSuccess.GetProperty("correlation_id").GetGuid());
        Assert.Equal(ReadStdoutCorrelation(lines[2]), summary.GetProperty("correlation_id").GetGuid());
        Assert.Equal(bad.Id, scanFailure.GetProperty("root_id").GetInt64());
        Assert.Equal(good.Id, scanSuccess.GetProperty("root_id").GetInt64());
        Assert.Equal(summary.GetProperty("correlation_id").GetGuid(), scanSuccess.GetProperty("pass_id").GetGuid());
        Assert.Equal(summary.GetProperty("worker_id").GetGuid(), scanSuccess.GetProperty("worker_id").GetGuid());
        Assert.All(records, record =>
        {
            string json = record.GetRawText();
            AssertRedacted(json, "synthetic-filename.txt", contents);
            Assert.DoesNotContain(selectedName, json, StringComparison.OrdinalIgnoreCase);
        });
    }

    [WindowsTheory]
    [InlineData("equal")]
    [InlineData("ancestor")]
    [InlineData("descendant")]
    [InlineData("prefix-sibling")]
    public async Task StartupSkipsStorageOverlapButNotPrefixSiblings(string relationship)
    {
        string data = Directory.CreateDirectory(Data).FullName;
        string selected = relationship switch
        {
            "equal" => data,
            "ancestor" => Fixture,
            "descendant" => Directory.CreateDirectory(Path.Combine(data, "inside")).FullName,
            _ => CreateDirectory("data-sibling"),
        };
        await AssertStorageOverlapAsync(data, selected, relationship != "prefix-sibling");
    }

    [ShortNameFact]
    public async Task StartupSkipsStorageOverlapThroughAShortName()
    {
        string selected = CreateDirectory("Long worker database directory");
        string shortName = Assert.IsType<string>(GetDistinctShortName(selected));
        await AssertStorageOverlapAsync(Path.Combine(Fixture, shortName), selected, overlaps: true);
    }

    private static async Task AssertStorageOverlapAsync(string data, string selected, bool overlaps)
    {
        IndexRoot root;
        using (SqliteConnectionFactory fixture = await CreateMigratedAsync(data))
        {
            root = await EnrollAsync(new(fixture), selected);
        }

        int visited = 0;
        IServiceHealthQueries? query = null;
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkerRunHooks hooks = new(
            DecorateReader: inner => new ObservedReader(inner, (_, _) => Interlocked.Increment(ref visited)),
            CaptureHealthQueries: value => query = value);
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(() => idle.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(data, output, error, stop.Token, hooks);
        try
        {
            await idle.Task.WaitAsync(TestTimeout);
            IndexStatusResult.Success status = await ReadHealthAsync(Assert.IsAssignableFrom<IServiceHealthQueries>(query));
            Assert.Equal(overlaps ? IndexHealth.Degraded : IndexHealth.Healthy, status.Health);
            RootIndexHealth row = Assert.Single(status.Roots);
            Assert.Equal(overlaps ? RootStartupState.StorageOverlap : RootStartupState.ScanFinished, row.StartupState);
            Assert.Equal(overlaps ? ScanCoverage.Unknown : ScanCoverage.Verified, row.MetadataCoverage);
        }
        finally
        {
            stop.Cancel();
            await host.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await host);
        Assert.Empty(error.ToString());
        Assert.Equal(overlaps ? 0 : 1, visited);
        Assert.Contains(overlaps ? "overlapping_roots=1" : "overlapping_roots=0", output.ToString());
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(data);
        ScanRunSnapshot? snapshot = await new SqliteScanRunRepository(factory).GetLatestAsync(root.Id);
        if (overlaps)
        {
            Assert.Contains("ROOT_STORAGE_OVERLAP", output.ToString());
            JsonElement overlap = Assert.Single(ReadDiagnostics(data), record => Code(record) == "ROOT_STORAGE_OVERLAP");
            string[] lines = Lines(output.ToString());
            Assert.Equal(ReadStdoutCorrelation(lines[0]), overlap.GetProperty("correlation_id").GetGuid());
            Assert.Equal(overlap.GetProperty("correlation_id").GetGuid(), overlap.GetProperty("pass_id").GetGuid());
            Assert.Equal(root.Id, overlap.GetProperty("root_id").GetInt64());
            Assert.Null(snapshot);
        }
        else
        {
            Assert.Equal(ScanStatus.Completed, snapshot?.Status);
        }
    }

    [WindowsFact]
    public async Task AdmissionRaceDoesNotPreventTheNextRootFromCompleting()
    {
        using SqliteConnectionFactory factory = await CreateMigratedAsync(Data);
        SqliteIndexRootRepository roots = new(factory);
        IndexRoot paused = await EnrollAsync(roots, CreateDirectory("to-pause"));
        IndexRoot healthy = await EnrollAsync(roots, CreateDirectory("healthy"));
        SqliteScanRunRepository scans = new(factory);
        ScanAndJobRepositoryTests.ScanRepositoryProbe probe = new(scans)
        {
            Start = async (id, type, now, token) =>
            {
                if (id == paused.Id)
                {
                    await roots.UpdateStateAsync(id, true, IndexRootStatus.Paused, now, token);
                }

                return await scans.StartAsync(id, type, now, token);
            },
        };
        RootScanRunner runner = new(probe, new(new(roots, new WindowsEnrolledTreeReader()), new SqliteFileEntryRepository(factory)));
        StartupIndexingPass pass = new(roots, probe, new SqliteIndexJobRepository(factory), runner, TimeProvider.System, _ => false);
        List<StartupIndexingEvent> events = [];

        using CancellationTokenSource timeout = new(TestTimeout);
        StartupIndexingSummary summary = await pass.RunAsync(events.Add, timeout.Token);

        Assert.Equal(1, summary.ScannedRoots);
        Assert.Contains(events, e => e.Code == "root_ineligible");
        Assert.Null(await scans.GetLatestAsync(paused.Id));
        Assert.Equal(ScanStatus.Completed, (await scans.GetLatestAsync(healthy.Id))?.Status);
    }

    [WindowsFact]
    public async Task StartupFailsClosedBeforeRecoveryWhenPersistedRootCountExceedsTheCap()
    {
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            await ExecuteAsync(seed,
                """
                WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n < $count)
                INSERT INTO index_roots (path, path_key, display_name, volume_identity, directory_identity,
                                         created_at, updated_at, enabled, status)
                SELECT 'C:\Synthetic' || n, 'C:\SYNTHETIC' || n, 'Synthetic', 'volume', 'directory-' || n,
                       $stamp, $stamp, 1, 'pending' FROM numbers;
                """, ("$count", IndexingConfiguration.MaximumSelectedFolders + 1), ("$stamp", UtcTimestamp.Format(DateTimeOffset.UtcNow)));
            await Assert.ThrowsAsync<InvalidDataException>(() => new SqliteIndexRootRepository(seed).ListAsync());
        }

        IServiceHealthQueries? health = null;
        (int exit, string output, string error) = await RunSinglePassAsync(Data, new(CaptureHealthQueries: value => health = value));
        Assert.Equal(8, exit);
        Assert.Empty(output);
        Assert.Contains("HOST_WORKER_FAILED", error);
        await AssertHostFailureAsync(health, ServicePhase.Recovering, "HOST_WORKER_FAILED");
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(Data);
        Assert.Equal(0L, await ScalarAsync<long>(factory, "SELECT count(*) FROM scan_runs;"));
    }

    [WindowsFact]
    public async Task EarlyStopNeverOpensStorageAndAnIdleStopReleasesIt()
    {
        using CancellationTokenSource stop = new();
        stop.Cancel();
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);

        Assert.Equal(0, await ConfigurationCommand.RunAsync(["--foreground", "--data-directory", Data], output, error, stop.Token));
        Assert.False(Directory.Exists(Data));

        (int exit, string idleOutput, string idleError) = await RunSinglePassAsync(Data);
        Assert.Equal(0, exit);
        Assert.Contains("scanned_roots=0", idleOutput);
        Assert.Empty(idleError);

        using WorkerStorageOwner next = await SqliteConnectionFactory.CreateForWorkerAsync(Data);
        Assert.Equal(11L, await ScalarAsync<long>(next.Factory, "SELECT count(*) FROM schema_migrations;"));
    }

    [WindowsFact]
    public async Task StopDuringStorageInitializationReleasesOwnershipWithoutMigrating()
    {
        using CancellationTokenSource stop = new(TestTimeout);
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        TaskCompletionSource opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkerRunHooks hooks = new(BeforeMigration: (_, token) =>
        {
            opened.SetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        });

        Task<int> run = RunForegroundAsync(Data, output, error, stop.Token, hooks);
        await opened.Task.WaitAsync(TestTimeout);
        stop.Cancel();
        Assert.Equal(0, await run.WaitAsync(TestTimeout));
        Assert.Empty(error.ToString());
        using WorkerStorageOwner next = await SqliteConnectionFactory.CreateForWorkerAsync(Data);
        Assert.Equal(0L, await ScalarAsync<long>(next.Factory, "SELECT count(*) FROM sqlite_master WHERE name='schema_migrations';"));
    }

    [WindowsFact]
    public async Task InvalidStorageAndBrokenLedgerHaveDistinctRedactedFailures()
    {
        (int invalid, _, string invalidError) = await RunSinglePassAsync("synthetic-relative-path");
        Assert.Equal(3, invalid);
        Assert.Contains("DATA_DIRECTORY_INVALID", invalidError);
        Assert.DoesNotContain("synthetic-relative-path", invalidError);

        using (SqliteConnectionFactory seed = await SqliteConnectionFactory.CreateAsync(Data))
        {
            await ExecuteAsync(seed, "CREATE TABLE synthetic_unmigrated_table(value TEXT);");
        }

        IServiceHealthQueries? health = null;
        int creates = 0;
        (int exit, string output, string error) = await RunSinglePassAsync(Data, new(CaptureHealthQueries: value => health = value,
            Ipc: new(Transport: new(Creating: (_, _) => Interlocked.Increment(ref creates)))));
        Assert.Equal(7, exit);
        Assert.Contains("MIGRATION_FAILED", error);
        Assert.Empty(output);
        Assert.Equal(0, Volatile.Read(ref creates));
        AssertNoIpcDiagnostics(Data);
        AssertRedacted(error);
        await AssertHostFailureAsync(health, ServicePhase.Migrating, "MIGRATION_FAILED");
        using WorkerStorageOwner next = await SqliteConnectionFactory.CreateForWorkerAsync(Data);
        Assert.Equal(1L, await ScalarAsync<long>(next.Factory, "SELECT count(*) FROM sqlite_master WHERE name='synthetic_unmigrated_table';"));
    }

    [WindowsFact]
    public async Task NonSqliteDatabaseIsReportedWithoutChangingItsBytes()
    {
        Directory.CreateDirectory(Data);
        string database = Path.Combine(Data, "index.db");
        const string contents = "synthetic content that is not a SQLite database";
        byte[] bytes = Encoding.UTF8.GetBytes(contents);
        await File.WriteAllBytesAsync(database, bytes);
        IServiceHealthQueries? health = null;
        (int exit, string output, string error) = await RunSinglePassAsync(Data, new(CaptureHealthQueries: value => health = value));

        Assert.Equal(3, exit);
        Assert.Empty(output);
        Assert.Contains("DATA_DIRECTORY_UNAVAILABLE", error);
        AssertRedacted(error, contents: contents);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(database));
        await AssertHostFailureAsync(health, ServicePhase.Starting, "DATA_DIRECTORY_UNAVAILABLE");
    }

    [WindowsFact]
    public async Task OwnershipRejectsHardLinkedFileBeforeOpeningSqlite()
    {
        Directory.CreateDirectory(Data);
        string sentinel = Path.Combine(Fixture, "sentinel.txt");
        File.WriteAllText(sentinel, "synthetic sentinel");
        CreateFixtureHardLink(Path.Combine(Data, "index.db.worker.lock"), sentinel);

        IServiceHealthQueries? health = null;
        (int exit, string output, string error) = await RunSinglePassAsync(Data, new(CaptureHealthQueries: value => health = value));

        Assert.Equal(6, exit);
        Assert.Contains("HOST_LEASE_UNAVAILABLE", error);
        Assert.Empty(output);
        AssertRedacted(error, "sentinel.txt");
        Assert.False(File.Exists(Path.Combine(Data, "index.db")));
        Assert.Equal("synthetic sentinel", File.ReadAllText(sentinel));
        await AssertHostFailureAsync(health, ServicePhase.Starting, "HOST_LEASE_UNAVAILABLE");
    }

    [WindowsFact]
    public async Task ExecutableRejectsAWorkingDirectoryAncestorWithoutCreatingStorage()
    {
        ProcessStartInfo start = NewChildStartInfo(Fixture);
        start.ArgumentList.Add(typeof(ConfigurationCommand).Assembly.Location);
        start.ArgumentList.Add("--foreground");
        start.ArgumentList.Add("--data-directory");
        start.ArgumentList.Add(Data);
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("The worker did not launch.");
        using CancellationTokenSource timeout = new(TestTimeout);
        Task<string> output = child.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> error = child.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await child.WaitForExitAsync(timeout.Token);
            Assert.Equal(3, child.ExitCode);
            Assert.Empty(await output);
            string diagnostic = await error;
            Assert.Contains("DATA_DIRECTORY_WORKING_DIRECTORY", diagnostic);
            Assert.Contains("Launch from a directory that does not contain", diagnostic);
            AssertRedacted(diagnostic);
            Assert.False(Directory.Exists(Data));
        }
        finally
        {
            await TerminateChildAsync(child);
        }
    }

    private string CreateDirectory(string name) => Directory.CreateDirectory(Path.Combine(Fixture, name)).FullName;

    private static async Task<SqliteConnectionFactory> CreateMigratedAsync(string directory)
    {
        SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory);
        try
        {
            await SqliteMigrationRunner.ApplyAsync(factory);
            return factory;
        }
        catch
        {
            factory.Dispose();
            throw;
        }
    }

    private static async Task<IndexRoot> EnrollAsync(SqliteIndexRootRepository roots, string path, bool enabled = true)
    {
        IndexRoot root = await new RootEnrollment(new WindowsRootDirectoryVerifier(), roots).RegisterAsync(path);
        return enabled ? Assert.IsType<IndexRoot>(
            await roots.UpdateStateAsync(root.Id, true, IndexRootStatus.Pending, DateTimeOffset.UtcNow)) : root;
    }

    private static FileEntryObservation Observation(string path, DateTimeOffset now, long generation = 0) =>
        new(path, IndexEntryType.File, 3, now, now, now, LastSeenGeneration: generation);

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

    private static async Task<T> ScalarAsync<T>(SqliteConnectionFactory factory, string sql, long? id = null)
    {
        await using SqliteConnectionLease lease = await factory.OpenReaderAsync();
        await using SqliteCommand command = lease.Connection.CreateCommand();
        command.CommandText = sql;
        if (id is { } value)
        {
            command.Parameters.AddWithValue("$id", value);
        }

        return Assert.IsType<T>(await command.ExecuteScalarAsync());
    }

    private static async Task<(int Exit, string Output, string Error)> RunSinglePassAsync(string directory, WorkerRunHooks? hooks = null)
    {
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(stop.Cancel);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        int result = await RunForegroundAsync(directory, output, error, stop.Token, hooks).WaitAsync(TestTimeout);
        return (result, output.ToString(), error.ToString());
    }

    private static Task<int> RunForegroundAsync(
        string directory, TextWriter output, TextWriter error, CancellationToken stopToken, WorkerRunHooks? hooks = null)
    {
        WorkerRunHooks settings = hooks ?? new();
        WorkerDiagnosticHooks diagnostics = settings.Diagnostics ?? new();
        if (diagnostics is { Clock: null, Budget: null })
        {
            diagnostics = diagnostics with { Budget = TimeSpan.FromSeconds(30) };
        }

        return WorkerCommand.RunForegroundAsync(directory, output, error, stopToken, settings with { Diagnostics = diagnostics });
    }

    private void AssertRedacted(string diagnostic, string? fileName = null, string? contents = null)
    {
        Assert.DoesNotContain(Fixture, diagnostic, StringComparison.OrdinalIgnoreCase);
        if (fileName is not null)
        {
            Assert.DoesNotContain(fileName, diagnostic);
        }

        if (contents is not null)
        {
            Assert.DoesNotContain(contents, diagnostic);
        }
    }

    public void Dispose()
    {
        if (_fixture is { } fixture)
        {
            Directory.Delete(fixture, recursive: true);
        }
    }

    private sealed class StartupOutput(Action? stopAfterPass = null) : StringWriter(CultureInfo.InvariantCulture)
    {
        public override Task WriteLineAsync(string? value)
        {
            WriteLine(value);
            if (value?.StartsWith("WORKER_STARTUP_PASS ", StringComparison.Ordinal) == true)
            {
                stopAfterPass?.Invoke();
            }

            return Task.CompletedTask;
        }
    }

    private sealed class ObservedReader(
        IEnrolledTreeReader reader, Action<long, CancellationToken> beforeFirstRead, Action? onDispose = null,
        Func<IVerifiedFileHash, IVerifiedFileHash>? decorateHash = null) : IEnrolledTreeReader
    {
        public IEnrolledTreeCursor Open(IndexRoot root, RootExclusionSnapshot exclusions, int maximumDepth, RootEnumerationMode mode) =>
            new ObservedCursor(reader.Open(root, exclusions, maximumDepth, mode), root.Id, beforeFirstRead, onDispose, decorateHash);

        private sealed class ObservedCursor(
            IEnrolledTreeCursor cursor, long id, Action<long, CancellationToken> firstRead, Action? onDispose,
            Func<IVerifiedFileHash, IVerifiedFileHash>? decorateHash) : IEnrolledTreeCursor
        {
            private bool _entered;

            public bool TryReadNext([NotNullWhen(true)] out RootEnumerationRecord? record, CancellationToken cancellationToken)
            {
                if (!_entered)
                {
                    _entered = true;
                    firstRead(id, cancellationToken);
                }

                if (!cursor.TryReadNext(out record, cancellationToken))
                {
                    return false;
                }

                if (decorateHash is not null && record is RootEnumerationRecord.VerifiedEntry { Hash: { } hash } file)
                {
                    record = file with { Hash = decorateHash(hash) };
                }

                return true;
            }

            public void SkipLastDirectory() => cursor.SkipLastDirectory();

            public RootEnumerationFailure? RecheckRoot(CancellationToken cancellationToken) => cursor.RecheckRoot(cancellationToken);

            public void Dispose()
            {
                cursor.Dispose();
                onDispose?.Invoke();
            }
        }
    }

    private sealed class ShortNameFactAttribute : FactAttribute
    {
        public ShortNameFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "Windows short directory names are required.";
                return;
            }

            string probe = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                $"lfi-worker-short-name-probe-{Guid.NewGuid():N}")).FullName;
            try
            {
                if (GetDistinctShortName(probe) is null)
                {
                    Skip = "No distinct 8.3 directory name is available on the fixture volume.";
                }
            }
            finally
            {
                Directory.Delete(probe);
            }
        }
    }

    private static string? GetDistinctShortName(string path)
    {
        StringBuilder buffer = new(32768);
        uint length = GetShortPathName(path, buffer, buffer.Capacity);
        if (length == 0 || length >= buffer.Capacity)
        {
            return null;
        }

        string shortName = Path.GetFileName(buffer.ToString());
        return string.Equals(shortName, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase) ? null : shortName;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetShortPathName(string longPath, StringBuilder shortPath, int bufferSize);
}
