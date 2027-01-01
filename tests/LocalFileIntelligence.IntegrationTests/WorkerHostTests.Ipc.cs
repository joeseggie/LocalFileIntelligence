using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using LocalFileIntelligence.WindowsService.Ipc;
using static LocalFileIntelligence.IntegrationTests.NamedPipeAuthorizationTests;
using static LocalFileIntelligence.IntegrationTests.NamedPipeEndpointTests;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using static LocalFileIntelligence.IntegrationTests.WorkerDiagnosticsTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsFact]
    public async Task DashboardReportsCommittedProgressAndTheWorkerIndexesAfterRefreshCloses()
    {
        const string operation = ControlOperations.GetDashboardStatus;
        const string leaf = "private-synthetic-dashboard-file.txt";
        const string contents = "private-synthetic-dashboard-contents";
        string selected = CreateDirectory("private-synthetic-dashboard-root");
        string initialFile = Path.Combine(selected, leaf);
        await File.WriteAllTextAsync(initialFile, contents);
        WindowsEnrolledTreeReaderTests.PrimeHashFixture(initialFile);
        WindowsEnrolledTreeReaderTests.StableFileChangeTimes changeTimes = new(initialFile);
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        using Process self = Process.GetCurrentProcess();
        Guid instance = Guid.NewGuid();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        TaskCompletionSource<SqliteConnectionFactory> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource beforeDiscovery = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim discover = new();
        TaskCompletionSource metadataCommitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finishHash = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource dashboardEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseDashboard = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ReconcileEnqueueOutcome> armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource fileVerified = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WatchingProbe watchProbe = new();
        TestClock clock = new(DateTimeOffset.UtcNow.AddHours(1));
        int blockNextRead = 0;
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { opened.SetResult(factory); return Task.CompletedTask; },
            DecorateReader: _ => new ObservedReader(
                new WindowsEnrolledTreeReader(WindowsDirectoryCursor.QueryPage, readBasicInfo: changeTimes.Read),
                (_, token) =>
                {
                    beforeDiscovery.TrySetResult();
                    Assert.True(discover.Wait(TestTimeout, token));
                },
                decorateHash: hash => new WaitingHash(hash, async token =>
                {
                    metadataCommitted.TrySetResult();
                    await finishHash.Task.WaitAsync(token);
                    return await hash.HashAsync(token);
                })),
            IndexingClock: clock,
            Reconciliation: new(Disabled: true),
            Watching: new(DecorateFactory: watchProbe.Decorate, DecorateScheduler: inner => ObserveScheduling(inner, armed)),
            PathJobs: new(DecorateReader: _ => new WindowsVerifiedPathReader(WindowsDirectoryCursor.QueryNamedPage, readBasic: changeTimes.Read),
                Observe: observation =>
                {
                    if (observation is { Outcome: PathJobOutcome.HashVerified, Disposition: PathJobDisposition.Completed })
                    {
                        fileVerified.TrySetResult();
                    }
                }),
            HealthReadCheckpoint: _ =>
            {
                if (Interlocked.Exchange(ref blockNextRead, 0) == 0)
                {
                    return ValueTask.CompletedTask;
                }

                dashboardEntered.TrySetResult();
                return new(releaseDashboard.Task);
            },
            Ipc: new(NameSuffix: instance)));
        DashboardStatusReader reader = new(() => new(owner, IpcEndpoint.Control, instance, self.SafeHandle, ReadFixtureCapability));
        try
        {
            await beforeDiscovery.Task.WaitAsync(stop.Token);
            DashboardReadOutcome starting = await reader.ReadAsync(stop.Token);
            Assert.Equal(DashboardReadState.Ready, starting.State);
            Assert.Equal(DashboardServicePhase.Indexing, starting.Phase);
            var empty = Assert.IsType<DashboardSnapshot>(starting.Snapshot);
            Assert.Equal(0, empty.Totals.Inventory.Files);
            Assert.Equal(0, Assert.IsType<DashboardScanSummary>(Assert.Single(empty.Roots).LatestScan).FilesProcessed);
            discover.Set();

            await metadataCommitted.Task.WaitAsync(stop.Token);
            var inProgress = Assert.IsType<DashboardSnapshot>((await reader.ReadAsync(stop.Token)).Snapshot);
            Assert.Equal(DashboardScanCoverage.InProgress, Assert.Single(inProgress.Roots).LatestScan?.Coverage);
            SqliteConnectionFactory factory = await opened.Task.WaitAsync(stop.Token);
            var scan = Assert.IsType<ScanRunSnapshot>(await new SqliteScanRunRepository(factory).GetLatestAsync(root.Id, stop.Token));
            const string lastPath = "private-synthetic-dashboard-scan-path";
            const string lastError = "private-synthetic-dashboard-scan-error";
            await ExecuteAsync(factory, "UPDATE scan_runs SET last_relative_path = $path, error_message = $error WHERE id = $id;",
                ("$path", lastPath), ("$error", lastError), ("$id", scan.Id));
            using (NamedPipeClientStream raw = NewClient(PipeNames.For(owner.Value, instance), IpcEndpoint.Control))
            {
                await raw.ConnectAsync(stop.Token);
                await OpenAsync(raw, IpcEndpoint.Control, stop.Token);
                Guid id = await SendAsync(raw, operation, new GetDashboardStatusRequest(), stop.Token);
                byte[] frame = Assert.IsType<byte[]>(await IpcFrames.ReadAsync(raw, stop.Token, () => stop.Token));
                string json = Encoding.UTF8.GetString(frame);
                foreach (string marker in new[] { selected, Path.GetFileName(selected), leaf, contents, lastPath, lastError,
                    Assert.IsType<Guid>(scan.CorrelationId).ToString("D"), Handshake(IpcEndpoint.Control).Capability })
                {
                    Assert.DoesNotContain(marker, json, StringComparison.OrdinalIgnoreCase);
                }

                var response = IpcJson.ReadResponse<GetDashboardStatusResult>(frame, IpcEndpoint.Control, operation, id);
                var current = Assert.IsType<DashboardSnapshot>(Assert.IsType<GetDashboardStatusResult>(response.Result).Snapshot);
                Assert.Equal(1, current.Totals.Inventory.Files);
                DashboardRootSummary projected = Assert.Single(current.Roots);
                Assert.Equal(root.Id, projected.RootId);
                var committed = Assert.IsType<DashboardScanSummary>(projected.LatestScan);
                Assert.Equal(DashboardScanStatus.Running, committed.Status);
                Assert.Equal(DashboardRunningState.Active, committed.RunningState);
                Assert.Equal(1, committed.FilesDiscovered);
                Assert.Equal(1, committed.FilesProcessed);
                Assert.Equal(0, committed.FilesFailed);
            }

            finishHash.SetResult();
            ObservedWatch watch = await watchProbe.GetWatchAsync(root.Id);
            Assert.Equal(ReconcileEnqueueOutcome.Queued, await armed.Task.WaitAsync(stop.Token));
            DashboardReadOutcome ready = await reader.ReadAsync(stop.Token);
            Assert.Equal(DashboardServicePhase.Idle, ready.Phase);
            var settled = Assert.IsType<DashboardSnapshot>(ready.Snapshot);
            Assert.Equal(DashboardScanStatus.Completed, Assert.Single(settled.Roots).LatestScan?.Status);

            await using (DashboardRefreshController controller = new(reader.ReadAsync, new TestClock(), PostInline, new(), new()))
            {
                Volatile.Write(ref blockNextRead, 1);
                controller.SetVisible(true);
                await dashboardEntered.Task.WaitAsync(stop.Token);
                await controller.DisposeAsync().AsTask().WaitAsync(stop.Token);
                Assert.Null(controller.State.Snapshot);
                Assert.False(controller.State.IsRefreshing);
            }

            releaseDashboard.SetResult();
            Assert.False(host.IsCompleted);
            const string added = "private-synthetic-dashboard-later.txt";
            string newFile = Path.Combine(selected, added);
            await File.WriteAllTextAsync(newFile, "synthetic addition", stop.Token);
            changeTimes.Capture(newFile);
            await watch.WaitForRecordAsync(RootWatchAction.Created, added);
            await fileVerified.Task.WaitAsync(stop.Token);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            DashboardReadOutcome later = await reader.ReadAsync(stop.Token);
            var refreshed = Assert.IsType<DashboardSnapshot>(later.Snapshot);
            Assert.Equal(2, refreshed.Totals.Inventory.Files);
            Assert.Equal(0, refreshed.Totals.Inventory.Directories);
            Assert.True(refreshed.EvaluatedAt > settled.EvaluatedAt);
            Assert.Equal(Assert.Single(settled.Roots).LatestScan?.Generation, Assert.Single(refreshed.Roots).LatestScan?.Generation);
            Assert.False(host.IsCompleted);
        }
        finally
        {
            await stop.CancelAsync();
            discover.Set();
            finishHash.TrySetResult();
            releaseDashboard.TrySetResult();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        Assert.Empty(error.ToString());
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerReadsCheckControlCredentialAgainAtReleaseAndPauseRemainsUnwired(bool activity)
    {
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        Guid instance = Guid.NewGuid();
        PipeNames names = PipeNames.For(WindowsServiceTokenFactsReader.ReadPrimaryUserSid(), instance);
        TaskCompletionSource<SqliteConnectionFactory> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releasing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource revoked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(idle.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { opened.SetResult(factory); return Task.CompletedTask; },
            Ipc: new(NameSuffix: instance, DecorateAuthorization: inner => new FixturePipeAuthorizationReader(inner.FindCredentialAsync,
                async (credential, token) =>
                {
                    if (Interlocked.Increment(ref checks) == 2)
                    {
                        releasing.SetResult();
                        await revoked.Task.WaitAsync(token);
                    }

                    return await inner.ReadCurrentGrantsAsync(credential, token);
                }))));
        try
        {
            await idle.Task.WaitAsync(stop.Token);
            SqliteConnectionFactory factory = await opened.Task.WaitAsync(stop.Token);
            using (NamedPipeClientStream client = NewClient(names, IpcEndpoint.Control))
            {
                await client.ConnectAsync(stop.Token);
                await OpenAsync(client, IpcEndpoint.Control, stop.Token);
                Guid id = activity
                    ? await SendAsync(client, ControlOperations.GetOwnerActivity, new GetOwnerActivityRequest
                    {
                        View = OwnerActivityView.Scans,
                        Filter = OwnerActivityFilter.All,
                    }, stop.Token)
                    : await SendAsync(client, ControlOperations.GetDashboardStatus, new GetDashboardStatusRequest(), stop.Token);
                await releasing.Task.WaitAsync(stop.Token);
                await ExecuteAsync(factory, "UPDATE mcp_clients SET enabled = 0 WHERE profile_id = $id;", ("$id", ControlProfile));
                revoked.SetResult();
                IpcError denied = await ErrorAsync(client, IpcEndpoint.Control, id, stop.Token);
                Assert.Equal(IpcErrorCodes.AccessDenied, denied.Code);
            }

            await ExecuteAsync(factory, "UPDATE mcp_clients SET enabled = 1 WHERE profile_id = $id;", ("$id", ControlProfile));
            await AssertErrorAsync(ControlOperations.RemoveRoot, new RootIdRequest { RootId = 1 }, IpcErrorCodes.RootNotFound);
            await AssertErrorAsync(ControlOperations.SetRootPaused, new SetRootPausedRequest { RootId = 1, Paused = true }, IpcErrorCodes.ServiceUnavailable);
        }
        finally
        {
            await stop.CancelAsync();
            revoked.TrySetResult();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        Assert.Empty(error.ToString());

        async Task AssertErrorAsync<T>(string operation, T request, string expectedCode) where T : class
        {
            using NamedPipeClientStream client = NewClient(names, IpcEndpoint.Control);
            await client.ConnectAsync(stop.Token);
            await OpenAsync(client, IpcEndpoint.Control, stop.Token);
            Guid id = await SendAsync(client, operation, request, stop.Token);
            IpcError failure = await ErrorAsync(client, IpcEndpoint.Control, id, stop.Token);
            Assert.Equal(expectedCode, failure.Code);
            Assert.False(failure.Retryable);
        }
    }

    [WindowsFact]
    public async Task DashboardTreatsAHostStopDuringItsReadAsTransient()
    {
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        using Process self = Process.GetCurrentProcess();
        Guid instance = Guid.NewGuid();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        TaskCompletionSource captured = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<DashboardState> observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource test = new(TestTimeout);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        using StartupOutput output = new(idle.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            Ipc: new(NameSuffix: instance),
            HealthReadCheckpoint: _ =>
            {
                captured.TrySetResult();
                return new(release.Task);
            }));
        DashboardStatusReader reader = new(() => new(owner, IpcEndpoint.Control, instance, self.SafeHandle, ReadFixtureCapability));
        await using DashboardRefreshController controller = new(reader.ReadAsync, new TestClock(), PostInline, new(), new());
        controller.StateChanged += state =>
        {
            if (!state.IsRefreshing)
            {
                observed.TrySetResult(state);
            }
        };
        try
        {
            await idle.Task.WaitAsync(test.Token);
            controller.SetVisible(true);
            await captured.Task.WaitAsync(test.Token);
            await stop.CancelAsync();
            DashboardState state = await observed.Task.WaitAsync(test.Token);
            Assert.Contains(state.Outcome.State, new[] { DashboardReadState.Stopping, DashboardReadState.ServiceNotReachable });
            Assert.True(state.Outcome.IsTransient);
            Assert.Null(state.Snapshot);
            Assert.Null(state.PauseReason);
        }
        finally
        {
            release.TrySetResult();
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        Assert.Null(controller.State.Snapshot);
        Assert.Empty(error.ToString());
    }

    private static bool PostInline(Action action)
    {
        action();
        return true;
    }

    private static ValueTask<OpenSessionRequest> ReadFixtureCapability(IpcEndpoint endpoint, CancellationToken _) =>
        ValueTask.FromResult(Handshake(endpoint));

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
    public async Task IpcAuthorizationFaultsAreConnectionScopedDuringAnActiveScan()
    {
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            await EnrollAsync(new(seed), CreateDirectory("synthetic-selected"));
            await SeedCredentialAsync(seed, IpcEndpoint.Query);
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        Guid suffix = Guid.NewGuid();
        PipeNames names = PipeNames.For(WindowsServiceTokenFactsReader.ReadPrimaryUserSid(), suffix);
        TaskCompletionSource scanning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim releaseScan = new();
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        int finds = 0, grantReads = 0;
        Channel<PipeObservation> failures = Channel.CreateUnbounded<PipeObservation>();
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            DecorateReader: inner => new ObservedReader(inner, (_, token) =>
            {
                scanning.TrySetResult();
                releaseScan.Wait(token);
            }),
            Ipc: new(NameSuffix: suffix, Dispatch: new(
                Query: static (_, _, _) => ValueTask.FromResult(QueryResult()),
                Control: static (_, _, _) => ValueTask.FromResult<PipeReply>(
                    new PipeReply.Result<ListManagedRootsResult>(new() { Roots = [], NextAfterRootId = null }))),
                DecorateAuthorization: reader => new FixturePipeAuthorizationReader(
                    find: (profile, token) => Interlocked.Increment(ref finds) == 1
                        ? throw new IOException("private-synthetic-authentication-store-fault") : reader.FindCredentialAsync(profile, token),
                    read: (credential, token) => Interlocked.Increment(ref grantReads) == 2
                        ? throw new OperationCanceledException("private-synthetic-release-store-fault")
                        : reader.ReadCurrentGrantsAsync(credential, token)),
                Observe: value => failures.Writer.TryWrite(value))));
        try
        {
            await scanning.Task.WaitAsync(stop.Token);
            using (NamedPipeClientStream handshake = NewClient(names, IpcEndpoint.Query))
            {
                await handshake.ConnectAsync(stop.Token);
                Guid id = await SendAsync(handshake, QueryOperations.OpenSession, Handshake(), stop.Token);
                await StoreFailedAsync(handshake, id);
            }

            using (NamedPipeClientStream release = NewClient(names, IpcEndpoint.Query))
            {
                await release.ConnectAsync(stop.Token);
                await OpenAsync(release, IpcEndpoint.Query, stop.Token);
                Guid id = await SendAsync(release, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), stop.Token);
                await StoreFailedAsync(release, id);
            }

            using CancellationTokenSource concurrent = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            concurrent.CancelAfter(TimeSpan.FromSeconds(8));
            await Task.WhenAll(QueryAsync(concurrent.Token), ControlAsync(concurrent.Token));
            Assert.False(host.IsCompleted);
        }
        finally
        {
            await stop.CancelAsync();
            releaseScan.Set();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        Assert.Empty(error.ToString());
        JsonElement diagnostic = Assert.Single(ReadDiagnostics(Data), entry =>
            Code(entry) == "IPC_REQUEST_FAILED" && entry.GetProperty("ipc_reason").GetString() == "authorization_store_failed");
        Assert.DoesNotContain("private-synthetic", diagnostic.GetRawText());

        async Task StoreFailedAsync(NamedPipeClientStream stream, Guid id)
        {
            IpcError reply = await AssertRejectionAsync(stream, IpcEndpoint.Query, id, IpcErrorCodes.ServiceUnavailable, false, stop.Token);
            PipeObservation failure = await failures.Reader.ReadAsync(stop.Token);
            Assert.Equal(PipeReason.AuthorizationStoreFailed, failure.Reason);
            Assert.Equal(reply.CorrelationId, failure.CorrelationId);
        }

        async Task QueryAsync(CancellationToken token)
        {
            using NamedPipeClientStream client = NewClient(names, IpcEndpoint.Query);
            await client.ConnectAsync(token);
            await OpenAsync(client, IpcEndpoint.Query, token);
            Guid id = await SendAsync(client, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), token);
            Assert.NotNull((await ReplyAsync<ListIndexRootsResult>(client, IpcEndpoint.Query, QueryOperations.ListIndexRoots, id, token)).Result);
        }

        async Task ControlAsync(CancellationToken token)
        {
            using NamedPipeClientStream client = NewClient(names, IpcEndpoint.Control);
            await client.ConnectAsync(token);
            await OpenAsync(client, IpcEndpoint.Control, token);
            Guid id = await SendAsync(client, ControlOperations.ListManagedRoots, new ListManagedRootsRequest(), token);
            Assert.NotNull((await ReplyAsync<ListManagedRootsResult>(
                client, IpcEndpoint.Control, ControlOperations.ListManagedRoots, id, token)).Result);
        }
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
            Assert.Equal("authentication_failed", record.GetProperty("ipc_reason").GetString());
            Assert.Equal(correlation, record.GetProperty("correlation_id").GetGuid());
        }
    }

    [WindowsTheory]
    [InlineData("grant-removed", IpcErrorCodes.RootNotFound)]
    [InlineData("content-downgraded", IpcErrorCodes.AccessDenied)]
    [InlineData("rotated-and-removed", IpcErrorCodes.AccessDenied)]
    [InlineData("unrelated-grant-added", null)]
    public async Task IpcReleaseRechecksLiveSqliteStateWithoutBlockingAnotherClient(string change, string? code)
    {
        OpenSessionRequest independent = new()
        {
            ProfileId = "synthetic-independent-query",
            Capability = "CAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
        };
        long root, unrelated, clientId;
        const string addGrant = """
            INSERT INTO client_root_grants (client_id, root_id, allow_metadata, allow_content, granted_at)
            VALUES ($client, $root, 1, 1, '2026-01-01T00:00:00.000Z');
            """;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            SqliteIndexRootRepository roots = new(seed);
            root = (await EnrollAsync(roots, CreateDirectory("synthetic-main"))).Id;
            unrelated = (await EnrollAsync(roots, CreateDirectory("synthetic-unrelated"))).Id;
            await SeedCredentialAsync(seed, IpcEndpoint.Query);
            await InsertCredentialAsync(seed, independent, "query", default);
            SqliteIpcAuthorizationReader reader = new(seed);
            clientId = Assert.IsType<IpcCredential>(await reader.FindCredentialAsync(QueryProfile, default)).Id;
            long secondClient = Assert.IsType<IpcCredential>(await reader.FindCredentialAsync(independent.ProfileId, default)).Id;
            await ExecuteAsync(seed, addGrant, ("$client", clientId), ("$root", root));
            await ExecuteAsync(seed, addGrant, ("$client", secondClient), ("$root", root));
        }

        PipeReplyScope scope = new(PipeScopeKind.Root, [new(root, Content: true)]);
        TaskCompletionSource<SqliteConnectionFactory> liveStore = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource proceed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) =>
            {
                liveStore.SetResult(factory);
                return Task.CompletedTask;
            },
            Ipc: new(NameSuffix: Guid.NewGuid(), Transport: new(Bound: bound.SetResult),
                Dispatch: new(Query: (_, _, _) => ValueTask.FromResult(SyntheticReply(scope, root))),
                DecorateAuthorization: reader => new FixturePipeAuthorizationReader(reader.FindCredentialAsync,
                    async (credential, token) =>
                    {
                        if (credential.Id == clientId && Interlocked.Increment(ref checks) == 2)
                        {
                            paused.TrySetResult();
                            await proceed.Task.WaitAsync(token);
                        }

                        return await reader.ReadCurrentGrantsAsync(credential, token);
                    }))));
        try
        {
            PipeNames names = await bound.Task.WaitAsync(stop.Token);
            SqliteConnectionFactory factory = await liveStore.Task.WaitAsync(stop.Token);
            using NamedPipeClientStream withheld = NewClient(names, IpcEndpoint.Query);
            await withheld.ConnectAsync(stop.Token);
            await OpenAsync(withheld, IpcEndpoint.Query, stop.Token);
            Guid withheldId = await SendAsync(withheld, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), stop.Token);
            await paused.Task.WaitAsync(stop.Token);

            string sql = change switch
            {
                "grant-removed" => "DELETE FROM client_root_grants WHERE client_id = $client AND root_id = $root;",
                "content-downgraded" => "UPDATE client_root_grants SET allow_content = 0 WHERE client_id = $client AND root_id = $root;",
                "rotated-and-removed" => """
                    UPDATE mcp_clients SET capability_sha256 = randomblob(32) WHERE id = $client;
                    DELETE FROM client_root_grants WHERE client_id = $client AND root_id = $root;
                    """,
                _ => addGrant,
            };
            await ExecuteAsync(factory, sql, ("$client", clientId), ("$root", code is null ? unrelated : root));

            using NamedPipeClientStream unaffected = NewClient(names, IpcEndpoint.Query);
            await unaffected.ConnectAsync(stop.Token);
            Guid open = await SendAsync(unaffected, QueryOperations.OpenSession, independent, stop.Token);
            Assert.NotNull((await ReplyAsync<OpenSessionResult>(unaffected, IpcEndpoint.Query, QueryOperations.OpenSession, open, stop.Token)).Result);
            Guid request = await SendAsync(unaffected, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), stop.Token);
            await AssertRootAsync(unaffected, request);

            proceed.TrySetResult();
            if (code is null)
            {
                await AssertRootAsync(withheld, withheldId);
            }
            else
            {
                await AssertRejectionAsync(withheld, IpcEndpoint.Query, withheldId, code, false, stop.Token);
            }
        }
        finally
        {
            await stop.CancelAsync();
            proceed.TrySetResult();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        Assert.Empty(error.ToString());

        async Task AssertRootAsync(Stream pipe, Guid id)
        {
            var reply = await ReplyAsync<ListIndexRootsResult>(pipe, IpcEndpoint.Query, QueryOperations.ListIndexRoots, id, stop.Token);
            Assert.Equal(root, Assert.Single(Assert.IsType<ListIndexRootsResult>(reply.Result).Roots).RootId);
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

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IpcStopDisconnectsActiveAndIdleClientsWhileTheHandlerDrains(bool indexingFailure)
    {
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            await SeedCredentialAsync(seed, IpcEndpoint.Query);
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        Guid suffix = Guid.NewGuid();
        PipeNames names = PipeNames.For(WindowsServiceTokenFactsReader.ReadPrimaryUserSid(), suffix);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim failIndexing = new();
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        int exit;
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(DrainTimeout: TestTimeout,
            IndexingClock: indexingFailure ? new FailedStartupClock(failIndexing) : null,
            Ipc: new(NameSuffix: suffix, Dispatch: new(Query: WaitForDrainAsync))));
        try
        {
            using NamedPipeClientStream idle = NewClient(names, IpcEndpoint.Control);
            await idle.ConnectAsync(stop.Token);
            await OpenAsync(idle, IpcEndpoint.Control, stop.Token);
            using NamedPipeClientStream client = NewClient(names, IpcEndpoint.Query);
            await client.ConnectAsync(stop.Token);
            await OpenAsync(client, IpcEndpoint.Query, stop.Token);
            Guid request = await SendAsync(client, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), stop.Token);
            using NamedPipeClientStream partial = NewClient(names, IpcEndpoint.Query);
            await partial.ConnectAsync(stop.Token);
            await partial.WriteAsync(new byte[] { 16 }, stop.Token);
            await entered.Task.WaitAsync(stop.Token);
            if (indexingFailure)
            {
                failIndexing.Set();
            }
            else
            {
                stop.Cancel();
            }

            using CancellationTokenSource disconnect = new(TimeSpan.FromSeconds(5));
            IpcError stopping = await ErrorAsync(client, IpcEndpoint.Query, request, disconnect.Token);
            Assert.Equal(IpcErrorCodes.ServiceUnavailable, stopping.Code);
            Assert.True(stopping.Retryable);
            Assert.NotEqual(request, stopping.CorrelationId);
            await cancelled.Task.WaitAsync(disconnect.Token);
            await Task.WhenAll(AssertClosedAsync(client, disconnect.Token), AssertClosedAsync(idle, disconnect.Token),
                AssertClosedAsync(partial, disconnect.Token));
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
            failIndexing.Set();
            release.TrySetResult();
            if (!indexingFailure)
            {
                stop.Cancel();
            }

            exit = await host.WaitAsync(TestTimeout);
        }

        Assert.Equal(indexingFailure ? 8 : 0, exit);
        if (indexingFailure)
        {
            Assert.Contains("HOST_WORKER_FAILED", error.ToString());
            Assert.DoesNotContain("private-synthetic-startup-fault", error.ToString());
        }
        else
        {
            Assert.Empty(error.ToString());
            Assert.DoesNotContain(ReadDiagnostics(Data), record => Code(record) == "HOST_WORKER_FAILED");
        }

        Assert.DoesNotContain(ReadDiagnostics(Data), record => Code(record) == "HOST_STOP_TIMEOUT");
        using WorkerStorageOwner next = await SqliteConnectionFactory.CreateForWorkerAsync(Data);
        await AssertNoPipePairAsync(names);

        async ValueTask<PipeReply> WaitForDrainAsync(PipeRequestContext _, IpcRequest __, CancellationToken token)
        {
            using CancellationTokenRegistration registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
            return QueryResult();
        }
    }

    [WindowsFact]
    public async Task IpcStopLeavesOnlyAnIssuedMutationWithUnknownOutcome()
    {
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        using Process self = Process.GetCurrentProcess();
        Guid instance = Guid.NewGuid();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        TaskCompletionSource readEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource writeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource test = new(TestTimeout);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            Ipc: new(NameSuffix: instance, Dispatch: new(Control: WaitForStopAsync, ManagedRoots: WaitForStopAsync))));
        try
        {
            await using NamedPipeClient read = new(owner, IpcEndpoint.Control, instance, self.SafeHandle, GetControlCapability);
            await using NamedPipeClient write = new(owner, IpcEndpoint.Control, instance, self.SafeHandle, GetControlCapability);
            await Task.WhenAll(read.ConnectAsync(test.Token), write.ConnectAsync(test.Token));
            Assert.NotNull((await read.OpenControlSessionAsync(test.Token)).Result);
            Assert.NotNull((await write.OpenControlSessionAsync(test.Token)).Result);
            var listing = read.SendAsync<ListManagedRootsRequest, ListManagedRootsResult>(
                ControlOperations.ListManagedRoots, new(), test.Token);
            var mutation = write.SendAsync<RootIdRequest, RemoveRootResult>(ControlOperations.RemoveRoot, new() { RootId = 1 }, test.Token);
            await Task.WhenAll(readEntered.Task, writeEntered.Task).WaitAsync(test.Token);
            await stop.CancelAsync();
            IpcClientException readFailure = await Assert.ThrowsAsync<IpcClientException>(() => listing);
            IpcClientException writeFailure = await Assert.ThrowsAsync<IpcClientException>(() => mutation);
            Assert.Equal(IpcClientFailureKind.Disconnected, readFailure.Kind);
            Assert.Equal(IpcClientFailureKind.Disconnected, writeFailure.Kind);
            Assert.False(readFailure.OutcomeUnknown);
            Assert.True(writeFailure.OutcomeUnknown);
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        Assert.Empty(error.ToString());

        static ValueTask<OpenSessionRequest> GetControlCapability(IpcEndpoint endpoint, CancellationToken _) =>
            ValueTask.FromResult(Handshake(endpoint));

        async ValueTask<PipeReply> WaitForStopAsync(PipeRequestContext _, IpcRequest request, CancellationToken token)
        {
            (request.Operation == ControlOperations.ListManagedRoots ? readEntered : writeEntered).TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("The synthetic handler did not observe stop.");
        }
    }

    [WindowsFact]
    public async Task ForegroundWorkerServesTwoIndependentAuthenticatedClientsConcurrently()
    {
        OpenSessionRequest independent = new()
        {
            ProfileId = "synthetic-second-query",
            Capability = "CAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
        };
        long firstId, secondId;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            await SeedCredentialAsync(seed, IpcEndpoint.Query);
            await InsertCredentialAsync(seed, independent, "query", default);
            SqliteIpcAuthorizationReader reader = new(seed);
            firstId = Assert.IsType<IpcCredential>(await reader.FindCredentialAsync(QueryProfile, default)).Id;
            secondId = Assert.IsType<IpcCredential>(await reader.FindCredentialAsync(independent.ProfileId, default)).Id;
        }

        using Process self = Process.GetCurrentProcess();
        Guid instance = Guid.NewGuid();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            Ipc: new(NameSuffix: instance, Dispatch: new(Query: QueryAsync))));
        try
        {
            await using NamedPipeClient first = new(owner, IpcEndpoint.Query, instance, self.SafeHandle,
                static (endpoint, _) => ValueTask.FromResult(Handshake(endpoint)));
            await using NamedPipeClient second = new(owner, IpcEndpoint.Query, instance, self.SafeHandle,
                (_, _) => ValueTask.FromResult(independent));
            await Task.WhenAll(first.ConnectAsync(stop.Token), second.ConnectAsync(stop.Token));
            var sessions = await Task.WhenAll(first.OpenQuerySessionAsync(stop.Token), second.OpenQuerySessionAsync(stop.Token));
            Assert.NotEqual(Assert.IsType<OpenSessionResult>(sessions[0].Result).SessionId,
                Assert.IsType<OpenSessionResult>(sessions[1].Result).SessionId);

            var held = SearchAsync(first);
            await entered.Task.WaitAsync(stop.Token);
            var other = await SearchAsync(second);
            Assert.Equal(secondId, Assert.IsType<SearchFilesResult>(other.Result).IndexRevision);
            Assert.False(held.IsCompleted);
            release.TrySetResult();
            var completed = await held;
            Assert.Equal(firstId, Assert.IsType<SearchFilesResult>(completed.Result).IndexRevision);
            Assert.NotEqual(other.RequestId, completed.RequestId);
        }
        finally
        {
            release.TrySetResult();
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        Assert.Empty(error.ToString());

        Task<IpcResponse<SearchFilesResult>> SearchAsync(NamedPipeClient client) =>
            client.SendAsync<SearchFilesRequest, SearchFilesResult>(QueryOperations.SearchFiles, new() { Query = "synthetic" }, stop.Token);

        async ValueTask<PipeReply> QueryAsync(PipeRequestContext context, IpcRequest _, CancellationToken token)
        {
            if (context.ClientId == firstId)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }

            return new PipeReply.Result<SearchFilesResult>(new()
            {
                Entries = [],
                IndexRevision = context.ClientId,
                NextOffset = null,
                Partial = false,
            })
            { Scope = new(PipeScopeKind.Aggregate, []) };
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

    private sealed class FailedStartupClock(ManualResetEventSlim? release = null) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            if (release is not null && !release.Wait(TestTimeout))
            {
                throw new TimeoutException("The synthetic indexing failure was not released.");
            }

            throw new InvalidOperationException("private-synthetic-startup-fault");
        }
    }
}
