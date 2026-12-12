using System.Globalization;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using LocalFileIntelligence.WindowsService.Ipc;
using static LocalFileIntelligence.IntegrationTests.NamedPipeEndpointTests;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using static LocalFileIntelligence.IntegrationTests.WorkerDiagnosticsTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsFact]
    public async Task ForegroundIpcUsesExplicitInstance()
    {
        string ownerSid = WindowsServiceTokenFactsReader.ReadPrimaryUserSid();
        Guid instance = Guid.NewGuid(), workerId = Guid.Empty;
        PipeNames expected = PipeNames.For(ownerSid, instance);
        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = ConfigurationCommand.RunAsync(
            ["--foreground", "--data-directory", Data, "--ipc-instance", instance.ToString("D")],
            output, error, stop.Token, new(Diagnostics: new(Budget: TestTimeout, CaptureFallback: value => workerId = value.WorkerId),
                Ipc: new(Transport: new(Bound: bound.SetResult))));
        try
        {
            PipeNames actual = await bound.Task.WaitAsync(stop.Token);
            Assert.Equal(expected, actual);
            Assert.NotEqual(PipeNames.For(ownerSid, workerId), actual);
            Assert.NotEqual(PipeNames.For(ownerSid, null), actual);

            SecurityIdentifier owner = new(ownerSid);
            await using NamedPipeClient query = new(owner, IpcEndpoint.Query, instance);
            await using NamedPipeClient control = new(owner, IpcEndpoint.Control, instance);
            await Task.WhenAll(query.ConnectAsync(stop.Token), control.ConnectAsync(stop.Token));
            IpcClientException denied = await Assert.ThrowsAsync<IpcClientException>(() => query.OpenQuerySessionAsync(stop.Token));
            Assert.Equal(IpcClientFailureKind.ServerVerificationUnavailable, denied.Kind);
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        Assert.Empty(error.ToString());
        await AssertNoPipePairAsync(expected);
    }

    [WindowsFact]
    public async Task IpcBindsBeforeTheStartupPassFinishesWithExplicitOwnerAndProtectedDacl()
    {
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            await EnrollAsync(new(seed), CreateDirectory("selected"));
        }

        string sid = WindowsServiceTokenFactsReader.ReadPrimaryUserSid();
        Guid suffix = Guid.NewGuid();
        PipeNames names = PipeNames.For(sid, suffix);
        TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim release = new();
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            DecorateReader: inner => new ObservedReader(inner, (_, token) =>
            {
                reading.TrySetResult();
                if (!release.Wait(TestTimeout, token))
                {
                    throw new TimeoutException("The startup scan fixture was not released.");
                }
            }), Ipc: new(NameSuffix: suffix)));
        const string profile = "private-synthetic-pipe-profile";
        const string capability = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        List<Guid> correlations = [];
        try
        {
            await reading.Task.WaitAsync(stop.Token);
            foreach (IpcEndpoint endpoint in new[] { IpcEndpoint.Query, IpcEndpoint.Control })
            {
                using NamedPipeClientStream client = NewClient(names, endpoint);
                await client.ConnectAsync(stop.Token);
                PipeSecurity security = PipesAclExtensions.GetAccessControl(client);
                Assert.Equal(new SecurityIdentifier(sid), security.GetOwner(typeof(SecurityIdentifier)));
                Assert.True(security.AreAccessRulesProtected);
                Dictionary<string, PipeAccessRule> rules = security.GetAccessRules(includeExplicit: true, includeInherited: true,
                    typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToDictionary(rule => rule.IdentityReference.Value);
                Assert.Equal(2, rules.Count);
                Assert.All(rules.Values, rule =>
                {
                    Assert.False(rule.IsInherited);
                    Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
                });
                Assert.Equal(PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize | PipeAccessRights.CreateNewInstance,
                    rules[sid].PipeAccessRights);
                Assert.Equal(PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, rules["S-1-5-18"].PipeAccessRights);
                AssertPool(client, endpoint == IpcEndpoint.Query ? 4u : 2u);

                Guid id = await SendAsync(client, endpoint == IpcEndpoint.Query ? QueryOperations.OpenSession : ControlOperations.OpenSession,
                    new OpenSessionRequest { ProfileId = profile, Capability = capability }, stop.Token);
                IpcError denied = await ErrorAsync(client, endpoint, id, stop.Token);
                Assert.Equal(IpcErrorCodes.AccessDenied, denied.Code);
                Assert.False(denied.Retryable);
                correlations.Add(denied.CorrelationId);
            }

            Assert.DoesNotContain("WORKER_STARTUP_PASS", output.ToString());
        }
        finally
        {
            stop.Cancel();
            release.Set();
            await host.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await host);
        Assert.Empty(error.ToString());
        JsonElement[] denials = ReadDiagnostics(Data).Where(record => Code(record) == "IPC_REQUEST_FAILED").ToArray();
        Assert.Collection(denials, query => AssertDenial(query, "query", correlations[0]),
            control => AssertDenial(control, "control", correlations[1]));
        Assert.All(denials, record => AssertRedacted(record.GetRawText(), profile, capability));

        static void AssertDenial(JsonElement record, string endpoint, Guid correlation)
        {
            Assert.Equal("info", record.GetProperty("level").GetString());
            Assert.Equal(endpoint, record.GetProperty("endpoint").GetString());
            Assert.Equal("authentication_unavailable", record.GetProperty("ipc_reason").GetString());
            Assert.Equal(correlation, record.GetProperty("correlation_id").GetGuid());
        }
    }

    [WindowsTheory]
    [InlineData(IpcEndpoint.Query, true)]
    [InlineData(IpcEndpoint.Control, false)]
    public async Task IpcNameCollisionDoesNotStopIndexingOrLeakAPartialPair(IpcEndpoint occupied, bool recover)
    {
        string selected = CreateDirectory("selected");
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
        }

        Guid suffix = Guid.NewGuid();
        PipeNames names = PipeNames.For(WindowsServiceTokenFactsReader.ReadPrimaryUserSid(), suffix);
        using NamedPipeServerStream existing = new(occupied == IpcEndpoint.Query ? names.Query : names.Control, PipeDirection.InOut,
            occupied == IpcEndpoint.Query ? 4 : 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using CancellationTokenSource stop = new(TestTimeout);
        using CancellationTokenSource listener = new(TestTimeout);
        Task attached = existing.WaitForConnectionAsync(listener.Token);
        Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();
        TestClock clock = new() { TimerCreated = due => timers.Writer.TryWrite(due) };
        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource available = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SqliteConnectionFactory> storage = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Action> wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<PathJobObservation> job = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WindowsEnrolledTreeReaderTests.StableFileChangeTimes snapshots = new();
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { storage.SetResult(factory); return Task.CompletedTask; },
            Watching: new(RootMarkersOnly: true), Reconciliation: new(Disabled: true, CaptureWake: wake.SetResult),
            PathJobs: new(DecorateReader: _ => new WindowsVerifiedPathReader(WindowsDirectoryCursor.QueryNamedPage, readBasic: snapshots.Read),
                Observe: value => job.TrySetResult(value)),
            Ipc: new(NameSuffix: suffix, Clock: clock, Transport: new(Bound: bound.SetResult), Observe: observation =>
            {
                if (observation.Event == PipeEvent.Available)
                {
                    available.TrySetResult();
                }
            })));
        try
        {
            foreach (TimeSpan delay in new[] { PipeServerTiming.Default.FirstRetry, PipeServerTiming.Default.SecondRetry,
                PipeServerTiming.Default.ThirdRetry, PipeServerTiming.Default.SlowProbe })
            {
                Assert.Equal(delay, await timers.Reader.ReadAsync(stop.Token));
                if (delay != PipeServerTiming.Default.SlowProbe)
                {
                    clock.Advance(delay);
                }
            }

            Assert.False(attached.IsCompleted);
            Assert.False(bound.Task.IsCompleted);
            await AssertPipeNotBoundAsync(names, occupied == IpcEndpoint.Query ? IpcEndpoint.Control : IpcEndpoint.Query, stop.Token);
            Action signal = await wake.Task.WaitAsync(stop.Token);
            SqliteConnectionFactory factory = await storage.Task.WaitAsync(stop.Token);
            const string leaf = "synthetic-ipc-outage.txt";
            string path = Path.Combine(selected, leaf);
            await File.WriteAllTextAsync(path, "synthetic recheck while IPC is unavailable", stop.Token);
            snapshots.Capture(path);
            Assert.Equal(PathBatchOutcome.Queued, await new SqliteIndexJobRepository(factory).TryEnqueuePathsAsync(
                root.Id, root.PolicyRevision, [leaf.ToUpperInvariant()], DateTimeOffset.UtcNow, stop.Token));
            signal();
            PathJobObservation committed = await job.Task.WaitAsync(stop.Token);
            Assert.Equal(root.Id, committed.RootId);
            Assert.Equal(PathJobDisposition.Completed, committed.Disposition);
            Assert.Contains(committed.Outcome, new[] { PathJobOutcome.HashRecent, PathJobOutcome.HashVerified });
            Assert.NotNull(await new SqliteFileEntryRepository(factory).GetByPathAsync(root.Id, leaf, stop.Token));
            Assert.False(host.IsCompleted);

            if (recover)
            {
                await StopFixtureListenerAsync();
                existing.Dispose();
                clock.Advance(PipeServerTiming.Default.SlowProbe);
                Assert.Equal(names, await bound.Task.WaitAsync(stop.Token));
                await available.Task.WaitAsync(stop.Token);
                using NamedPipeClientStream query = NewClient(names, IpcEndpoint.Query);
                using NamedPipeClientStream control = NewClient(names, IpcEndpoint.Control);
                await query.ConnectAsync(stop.Token);
                await control.ConnectAsync(stop.Token);
                AssertPool(query, 4);
                AssertPool(control, 2);
            }
        }
        finally
        {
            stop.Cancel();
            await StopFixtureListenerAsync();
            await host.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await host);
        Assert.Empty(error.ToString());
        JsonElement[] records = ReadDiagnostics(Data);
        Assert.DoesNotContain(records, record => Code(record) == "HOST_WORKER_FAILED");
        JsonElement[] errors = records.Where(record => Code(record) == "IPC_ENDPOINT_UNAVAILABLE").ToArray();
        Assert.Collection(errors, first =>
        {
            Assert.Equal("first_instance_denied", first.GetProperty("ipc_reason").GetString());
            Assert.Equal(5, first.GetProperty("win32_error").GetInt32());
        }, last => Assert.Equal("fast_retries_exhausted", last.GetProperty("ipc_reason").GetString()));
        Assert.Equal(recover ? 1 : 0, records.Count(record => Code(record) == "IPC_ENDPOINT_AVAILABLE"));

        async Task StopFixtureListenerAsync()
        {
            await listener.CancelAsync();
            try
            {
                await attached.WaitAsync(TestTimeout);
            }
            catch (OperationCanceledException) when (listener.IsCancellationRequested)
            {
            }
        }
    }

    [WindowsFact]
    public async Task ForegroundIpcOwnerMismatchFailsBeforeOpeningStorage()
    {
        IServiceHealthQueries? health = null;
        int creates = 0;
        (int exit, string output, string error) = await RunSinglePassAsync(Data, new(
            ExpectedUserSid: MismatchedOwnerSid, CaptureHealthQueries: value => health = value,
            Ipc: new(Transport: new(Creating: (_, _) => Interlocked.Increment(ref creates)))));
        Assert.Equal(4, exit);
        Assert.Empty(output);
        Assert.Contains("HOST_IDENTITY_UNSUPPORTED", error);
        AssertRedacted(error);
        Assert.False(Directory.Exists(Data));
        Assert.Equal(0, Volatile.Read(ref creates));
        await AssertHostFailureAsync(health, ServicePhase.Starting, "HOST_IDENTITY_UNSUPPORTED");
    }

    [WindowsFact]
    public async Task InstalledIpcOwnerMismatchFailsBeforeOpeningStorage()
    {
        string data = Directory.CreateDirectory(Data).FullName;
        ServiceTokenFactsFixture facts = new() { LocalAppData = Fixture };
        int serviceStatus = 0;
        int creates = 0;
        using CancellationTokenSource stop = new(TestTimeout);
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        int exit = await WorkerCommand.RunServiceAsync(ServiceArguments(data, ServiceTokenFactsFixture.OwnerSid),
            output, error, stop.Token, new(ExpectedUserSid: UnexpectedForegroundIdentity,
                Installed: new(IsServiceContext: () => true, IdentityReader: facts, StorageFixtureSid: MismatchedOwnerSid(),
                    SetServiceExitCode: code => serviceStatus = code),
                Ipc: new(Transport: new(Creating: (_, _) => Interlocked.Increment(ref creates)))))
            .WaitAsync(TestTimeout);

        Assert.Equal(4, exit);
        Assert.Equal(5, serviceStatus);
        Assert.Empty(output.ToString());
        Assert.Contains("HOST_OWNER_MISMATCH", error.ToString());
        Assert.False(File.Exists(Path.Combine(data, "index.db")));
        Assert.False(File.Exists(Path.Combine(data, "index.db.worker.lock")));
        Assert.Empty(ReadDiagnostics(data));
        Assert.Equal(0, Volatile.Read(ref creates));
    }

    [WindowsFact]
    public async Task IpcCancellationDuringPartialBindReleasesThePairAndExitsNormally()
    {
        Guid suffix = Guid.NewGuid();
        PipeNames names = PipeNames.For(WindowsServiceTokenFactsReader.ReadPrimaryUserSid(), suffix);
        using CancellationTokenSource stop = new(TestTimeout);
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        int creates = 0;
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(Ipc: new(NameSuffix: suffix,
            Transport: new(Creating: (endpoint, _) =>
            {
                Interlocked.Increment(ref creates);
                if (endpoint == IpcEndpoint.Control)
                {
                    stop.Cancel();
                }
            }))));
        Assert.Equal(0, await host.WaitAsync(TestTimeout));
        Assert.Equal(5, Volatile.Read(ref creates));
        Assert.Empty(error.ToString());
        Assert.DoesNotContain(ReadDiagnostics(Data), record => Code(record) is "IPC_ENDPOINT_UNAVAILABLE" or "HOST_WORKER_FAILED");
        await AssertNoPipePairAsync(names);
    }

    [WindowsFact]
    public async Task IpcStopDisconnectsActiveAndIdleClientsWhileTheHandlerDrains()
    {
        Guid suffix = Guid.NewGuid();
        PipeNames names = PipeNames.For(WindowsServiceTokenFactsReader.ReadPrimaryUserSid(), suffix);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        int exit;
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(DrainTimeout: TestTimeout,
            Ipc: new(NameSuffix: suffix, Dispatch: new(Authenticate: VerifyFixtureAsync, Query: WaitForDrainAsync))));
        try
        {
            using NamedPipeClientStream idle = NewClient(names, IpcEndpoint.Control);
            await idle.ConnectAsync(stop.Token);
            await OpenAsync(idle, IpcEndpoint.Control, stop.Token);
            using NamedPipeClientStream client = NewClient(names, IpcEndpoint.Query);
            await client.ConnectAsync(stop.Token);
            await OpenAsync(client, IpcEndpoint.Query, stop.Token);
            await SendAsync(client, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), stop.Token);
            await entered.Task.WaitAsync(stop.Token);
            stop.Cancel();
            await cancelled.Task.WaitAsync(TestTimeout);
            using CancellationTokenSource disconnect = new(TimeSpan.FromSeconds(5));
            await Task.WhenAll(AssertClosedAsync(client, disconnect.Token), AssertClosedAsync(idle, disconnect.Token));
            Assert.False(host.IsCompleted);
            Assert.Throws<IOException>(() =>
            {
                using FileStream exclusive = new(Path.Combine(Data, "index.db.worker.lock"), FileMode.Open,
                    FileAccess.ReadWrite, FileShare.None);
            });
            Assert.DoesNotContain(ReadDiagnostics(Data), record => Code(record) == "WORKER_STOPPING");
        }
        finally
        {
            stop.Cancel();
            release.TrySetResult();
            exit = await host.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(0, exit);
        Assert.Empty(error.ToString());
        Assert.DoesNotContain(ReadDiagnostics(Data), record => Code(record) is "HOST_WORKER_FAILED" or "HOST_STOP_TIMEOUT");
        using WorkerStorageOwner next = await SqliteConnectionFactory.CreateForWorkerAsync(Data);
        await AssertNoPipePairAsync(names);

        async ValueTask<PipeReply> WaitForDrainAsync(PipeSession _, IpcRequest __, CancellationToken token)
        {
            using CancellationTokenRegistration registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
            return new PipeReply.Result<ListIndexRootsResult>(new() { Roots = [] });
        }
    }

    [WindowsFact]
    public async Task IpcDrainsWhenStartupRecoveryFails()
    {
        Guid suffix = Guid.NewGuid();
        PipeNames names = PipeNames.For(WindowsServiceTokenFactsReader.ReadPrimaryUserSid(), suffix);
        bool bound = false;
        (int exit, _, string error) = await RunSinglePassAsync(Data, new(IndexingClock: new FailedStartupClock(),
            Ipc: new(NameSuffix: suffix, Transport: new(Bound: _ => bound = true))));
        Assert.Equal(8, exit);
        Assert.True(bound);
        Assert.Contains("HOST_WORKER_FAILED", error);
        Assert.DoesNotContain("private-synthetic-startup-fault", error);
        await AssertNoPipePairAsync(names);
        using WorkerStorageOwner next = await SqliteConnectionFactory.CreateForWorkerAsync(Data);
    }

    private static string MismatchedOwnerSid() =>
        WindowsServiceTokenFactsReader.ReadPrimaryUserSid() == ServiceTokenFactsFixture.OwnerSid
            ? ServiceTokenFactsFixture.DomainSid + "-1002"
            : ServiceTokenFactsFixture.OwnerSid;

    private static void AssertNoIpcDiagnostics(string data) =>
        Assert.DoesNotContain(ReadDiagnostics(data), record => Code(record).StartsWith("IPC_", StringComparison.Ordinal));

    private static async Task AssertPipeNotBoundAsync(PipeNames names, IpcEndpoint endpoint, CancellationToken token)
    {
        using NamedPipeClientStream missing = NewClient(names, endpoint);
        await Assert.ThrowsAsync<TimeoutException>(() => missing.ConnectAsync(100, token));
    }

    private static async Task AssertNoPipePairAsync(PipeNames names)
    {
        using CancellationTokenSource check = new(TestTimeout);
        await AssertPipeNotBoundAsync(names, IpcEndpoint.Query, check.Token);
        await AssertPipeNotBoundAsync(names, IpcEndpoint.Control, check.Token);
    }

    private sealed class FailedStartupClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("private-synthetic-startup-fault");
    }
}
