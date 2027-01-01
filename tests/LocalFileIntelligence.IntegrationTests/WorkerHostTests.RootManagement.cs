using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using LocalFileIntelligence.WindowsService.Ipc;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.NamedPipeAuthorizationTests;
using static LocalFileIntelligence.IntegrationTests.NamedPipeEndpointTests;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsFact]
    public async Task OwnerRootEnrollmentVerifiesScopeWithoutImplicitEnablement()
    {
        string parent = CreateDirectory("parent");
        string selected = Directory.CreateDirectory(Path.Combine(parent, "Synthetic-Root")).FullName;
        string nested = Directory.CreateDirectory(Path.Combine(selected, "nested")).FullName;
        string file = Path.Combine(parent, "not-a-directory.txt");
        await File.WriteAllTextAsync(file, "synthetic");
        string storageChild = Directory.CreateDirectory(Path.Combine(Data, "nested")).FullName;
        await SeedRootControlsAsync();
        await using RootControlHost host = new(Data);
        SqliteConnectionFactory store = await host.ReadyAsync();
        RootManagementClient client = host.Client;

        foreach (string unsupported in new[] { @"C:\", @"\\synthetic\share\folder", @"\\?\C:\folder",
            parent + @"\..\parent", parent + @"\NUL", file })
        {
            Assert.Equal(IpcErrorCodes.RootPathUnsupported, (await client.EnrollAsync(new() { SelectedPath = unsupported }, host.Token)).Code);
        }

        const string junction = @"parent\junction";
        WindowsEnrolledTreeReaderTests.CreateFixtureJunction(Fixture, junction, "parent");
        try
        {
            Assert.Equal(IpcErrorCodes.RootPathUnsupported,
                (await client.EnrollAsync(new() { SelectedPath = Path.Combine(Fixture, junction) }, host.Token)).Code);
        }
        finally
        {
            Directory.Delete(Path.Combine(Fixture, junction));
        }

        Assert.Equal(IpcErrorCodes.RootVerificationFailed,
            (await client.EnrollAsync(new() { SelectedPath = Path.Combine(parent, "missing") }, host.Token)).Code);
        foreach (string overlapsStorage in new[] { Fixture, Data, storageChild })
        {
            Assert.Equal(IpcErrorCodes.RootStorageOverlap, (await client.EnrollAsync(new() { SelectedPath = overlapsStorage }, host.Token)).Code);
        }

        Assert.Empty(Success(await client.ListAsync(new(), host.Token)).Roots);
        ManagedRoot enrolled = Success(await client.EnrollAsync(new() { SelectedPath = selected + '\\' }, host.Token));
        Assert.Equal(selected, enrolled.CanonicalPath);
        Assert.False(enrolled.Enabled);
        Assert.Equal(RootStatus.Pending, enrolled.Status);
        Assert.Equal(0, await ScalarAsync<long>(store, "SELECT count(*) FROM index_jobs;"));
        ManagedRoot duplicate = Success(await client.EnrollAsync(new() { SelectedPath = selected }, host.Token));
        Assert.Equal(enrolled.RootId, duplicate.RootId);
        Assert.Equal(enrolled.PolicyRevision, duplicate.PolicyRevision);
        Assert.Equal(enrolled.IndexRevision, duplicate.IndexRevision);
        Assert.Equal(enrolled.RootId, Assert.Single(Success(await client.ListAsync(new(), host.Token)).Roots).RootId);
        Assert.Equal(IpcErrorCodes.RootDisabled, (await client.ReindexAsync(new() { RootId = enrolled.RootId }, host.Token)).Code);
        foreach (string overlap in new[] { parent, nested })
        {
            Assert.Equal(IpcErrorCodes.RootOverlap, (await client.EnrollAsync(new() { SelectedPath = overlap }, host.Token)).Code);
        }

        Directory.Move(selected, selected + "-old");
        await File.WriteAllTextAsync(selected, "synthetic directory replacement", host.Token);
        Assert.Equal(IpcErrorCodes.RootVerificationFailed,
            (await client.SetEnabledAsync(new() { RootId = enrolled.RootId, Enabled = true }, host.Token)).Code);
        File.Delete(selected);
        Directory.CreateDirectory(selected);
        Assert.Equal(IpcErrorCodes.RootOverlap, (await client.EnrollAsync(new() { SelectedPath = selected }, host.Token)).Code);
        Assert.Equal(IpcErrorCodes.RootVerificationFailed,
            (await client.SetEnabledAsync(new() { RootId = enrolled.RootId, Enabled = true }, host.Token)).Code);
        Assert.False(Assert.Single(Success(await client.ListAsync(new(), host.Token)).Roots).Enabled);

        Assert.Equal(enrolled.RootId, Success(await client.RemoveAsync(new() { RootId = enrolled.RootId }, host.Token)).RootId);
        Assert.Equal(IpcErrorCodes.RootNotFound, (await client.RemoveAsync(new() { RootId = enrolled.RootId }, host.Token)).Code);
        Assert.True(File.Exists(file));
        Assert.True(Directory.Exists(selected + "-old"));
    }

    [WindowsFact]
    public async Task VerificationFaultsDoNotMasqueradeAsCredentialDenialsOrChangeState()
    {
        await SeedRootControlsAsync();
        await using RootControlHost host = new(Data, new(Ipc: new(Roots: new(Verify: (path, _, _) =>
            throw new RootControlVerificationException(Path.GetFileName(path) switch
            {
                "unsupported-volume" or "offline-placeholder" => RootVerificationFailure.Unsupported,
                "missing-volume" or "folder-denied" => RootVerificationFailure.Unverified,
                _ => RootVerificationFailure.OwnerUnavailable,
            })))));
        SqliteConnectionFactory store = await host.ReadyAsync();
        foreach (var (leaf, expected) in new[]
        {
            ("unsupported-volume", IpcErrorCodes.RootPathUnsupported),
            ("offline-placeholder", IpcErrorCodes.RootPathUnsupported),
            ("missing-volume", IpcErrorCodes.RootVerificationFailed),
            ("folder-denied", IpcErrorCodes.RootVerificationFailed),
            ("system-context", IpcErrorCodes.ServiceUnavailable),
        })
        {
            using NamedPipeClientStream pipe = NewClient(host.Names, IpcEndpoint.Control);
            await pipe.ConnectAsync(host.Token);
            await OpenAsync(pipe, IpcEndpoint.Control, host.Token);
            Guid request = await SendAsync(pipe, ControlOperations.EnrollRoot, new EnrollRootRequest
            {
                SelectedPath = Path.Combine(Fixture, leaf),
            }, host.Token);
            var response = await ReplyAsync<ManagedRoot>(pipe, IpcEndpoint.Control, ControlOperations.EnrollRoot, request, host.Token);
            Assert.Equal(expected, Assert.IsType<IpcError>(response.Error).Code);
        }

        Assert.Empty(await new SqliteIndexRootRepository(store).ListAsync(host.Token));
        Assert.Equal(0, await ScalarAsync<long>(store, "SELECT count(*) FROM index_jobs;"));
    }

    [WindowsFact]
    public async Task ManagedRootsUseAFrameLimitedContinuationAtTheV10PinAndEnforceTheCap()
    {
        await SeedRootControlsAsync(async store =>
        {
            SqliteIndexRootRepository roots = new(store);
            string pathSuffix = string.Join('\\', Enumerable.Repeat(new string('\u4e00', 200), 80));
            for (int i = 1; i <= 32; i++)
            {
                await roots.AddAsync(new($@"C:\synthetic-{i}\{pathSuffix}", "Synthetic root", "test-volume",
                    $"test-directory-{i}", DateTimeOffset.UtcNow));
            }
        });
        await using RootControlHost host = new(Data);
        await host.ReadyAsync();

        using NamedPipeClientStream pipe = NewClient(host.Names, IpcEndpoint.Control);
        await pipe.ConnectAsync(host.Token);
        IpcProtocolVersion pin = new(1, 0);
        await OpenAsync(pipe, IpcEndpoint.Control, host.Token, pin, pin);

        long after = 0;
        List<long> ids = [];
        do
        {
            const string operation = ControlOperations.ListManagedRoots;
            Guid request = await SendAsync(pipe, operation, new ListManagedRootsRequest { Limit = 32, AfterRootId = after }, host.Token, pin);
            var reply = await ReplyAsync<ListManagedRootsResult>(pipe, IpcEndpoint.Control, operation, request, host.Token);
            Assert.Equal(pin, reply.ProtocolVersion);
            var page = Assert.IsType<ListManagedRootsResult>(reply.Result);
            Assert.InRange(page.Roots.Count, 1, 31);
            ids.AddRange(page.Roots.Select(static item => item.RootId));
            after = page.NextAfterRootId ?? 0;
            if (after > 0)
            {
                Assert.Equal(ids[^1], after);
            }
        }
        while (after > 0);

        Assert.Equal(Enumerable.Range(1, 32).Select(static id => (long)id), ids);
        Assert.Equal(IpcErrorCodes.SizeLimitExceeded,
            (await host.Client.EnrollAsync(new() { SelectedPath = CreateDirectory("at-cap") }, host.Token)).Code);
        using NamedPipeClientStream query = NewClient(host.Names, IpcEndpoint.Query);
        await query.ConnectAsync(host.Token);
        await OpenAsync(query, IpcEndpoint.Query, host.Token);
        Guid rejected = await SendAsync(query, ControlOperations.ListManagedRoots, new ListManagedRootsRequest(), host.Token);
        await AssertRejectionAsync(query, IpcEndpoint.Query, rejected, IpcErrorCodes.UnknownOperation, false, host.Token);
    }

    [WindowsFact]
    public async Task RecoveryAndWriterAdmissionReturnKnownBusyWithoutWriting()
    {
        await SeedRootControlsAsync();
        TaskCompletionSource recovering = NewRootSignal(), release = NewRootSignal();
        await using RootControlHost host = new(Data, new(Ipc: new(
            Timing: PipeServerTiming.Default with { Control = TimeSpan.FromSeconds(2) },
            Roots: new(BeforeRecovery: async token =>
            {
                recovering.SetResult();
                await release.Task.WaitAsync(token);
            }))));
        await recovering.Task.WaitAsync(host.Token);
        var selection = new EnrollRootRequest { SelectedPath = CreateDirectory("writer-pressure") };
        Assert.Equal(RootControlState.Busy, (await host.Client.ListAsync(new(), host.Token)).State);
        Assert.Equal(RootControlState.Busy, (await host.Client.EnrollAsync(selection, host.Token)).State);
        release.SetResult();
        SqliteConnectionFactory store = await host.ReadyAsync();
        await using (await store.OpenWriterAsync(host.Token))
        {
            RootControlOutcome<ManagedRoot> busy = await host.Client.EnrollAsync(selection, host.Token);
            Assert.Equal(RootControlState.Busy, busy.State);
            Assert.NotNull(busy.CorrelationId);
            Assert.Empty(Success(await host.Client.ListAsync(new(), host.Token)).Roots);
        }

        Assert.False(Success(await host.Client.EnrollAsync(selection, host.Token)).Enabled);
    }

    [WindowsFact]
    public async Task SqliteWriterContentionReturnsKnownBusyBeforeTheControlDeadline()
    {
        await SeedRootControlsAsync();
        TaskCompletionSource leaseAcquired = NewRootSignal(), enter = NewRootSignal();
        await using RootControlHost host = new(Data, new(Ipc: new(
            Timing: PipeServerTiming.Default with { Control = TimeSpan.FromSeconds(2) },
            Roots: new(WriteCheckpoint: async (stage, token) =>
            {
                if (stage == RootWriteStage.WriterAcquired && leaseAcquired.TrySetResult())
                {
                    await enter.Task.WaitAsync(token);
                }
            }))));
        SqliteConnectionFactory store = await host.ReadyAsync();
        var selection = new EnrollRootRequest { SelectedPath = CreateDirectory("sqlite-writer-pressure") };
        await using SqliteConnection external = new(new SqliteConnectionStringBuilder
        {
            DataSource = store.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        await external.OpenAsync(host.Token);
        Task<RootControlOutcome<ManagedRoot>> enrollment = host.Client.EnrollAsync(selection, host.Token);
        try
        {
            await leaseAcquired.Task.WaitAsync(host.Token);
            // Take the independent lock after factory setup so contention occurs at BEGIN IMMEDIATE.
            await using SqliteTransaction held = external.BeginTransaction(deferred: false);
            enter.SetResult();
            RootControlOutcome<ManagedRoot> busy = await enrollment;
            Assert.Equal(RootControlState.Busy, busy.State);
            Assert.NotEqual(Guid.Empty, Assert.IsType<Guid>(busy.CorrelationId));
            Assert.Empty(await new SqliteIndexRootRepository(store).ListAsync(host.Token));
            Assert.Equal(0, await ScalarAsync<long>(store, "SELECT count(*) FROM index_jobs;"));
        }
        finally
        {
            enter.TrySetResult();
        }

        Assert.False(Success(await host.Client.EnrollAsync(selection, host.Token)).Enabled);
    }

    [WindowsFact]
    public async Task WriterAdmissionReturnsKnownBusyWhenThereIsNotEnoughTimeToEnterTheTransaction()
    {
        await SeedRootControlsAsync();
        TestClock clock = new();
        int first = 1;
        await using RootControlHost host = new(Data, new(Ipc: new(Clock: clock,
            Timing: PipeServerTiming.Default with { Control = TimeSpan.FromSeconds(2) },
            Roots: new(WriteCheckpoint: (stage, _) =>
            {
                if (stage == RootWriteStage.WriterAcquired && Interlocked.Exchange(ref first, 0) == 1)
                {
                    clock.Advance(TimeSpan.FromSeconds(1));
                }

                return Task.CompletedTask;
            }))));
        await host.ReadyAsync();
        var selection = new EnrollRootRequest { SelectedPath = CreateDirectory("writer-without-headroom") };

        RootControlOutcome<ManagedRoot> busy = await host.Client.EnrollAsync(selection, host.Token);

        Assert.Equal(RootControlState.Busy, busy.State);
        Assert.NotEqual(Guid.Empty, Assert.IsType<Guid>(busy.CorrelationId));
        Assert.Empty(Success(await host.Client.ListAsync(new(), host.Token)).Roots);
        Assert.False(Success(await host.Client.EnrollAsync(selection, host.Token)).Enabled);
    }

    [WindowsFact]
    public async Task RootSettlementAdmissionPrecedesAuthorizationAndDrainsCancelledWaiters()
    {
        await SeedRootControlsAsync();
        TaskCompletionSource authorizationEntered = NewRootSignal();
        TaskCompletionSource requestCancelled = NewRootSignal();
        TaskCompletionSource releaseAuthorization = NewRootSignal();
        int reads = 0;
        await using RootControlHost host = new(Data, new(Ipc: new(
            Timing: PipeServerTiming.Default with { Control = TimeSpan.FromSeconds(2) },
            DecorateAuthorization: reader => new FixturePipeAuthorizationReader(reader.FindCredentialAsync,
                async (credential, token) =>
                {
                    if (Interlocked.Increment(ref reads) == 1)
                    {
                        using CancellationTokenRegistration registration = token.Register(() => requestCancelled.TrySetResult());
                        authorizationEntered.TrySetResult();
                        await releaseAuthorization.Task;
                        return await reader.ReadCurrentGrantsAsync(credential, CancellationToken.None);
                    }

                    return await reader.ReadCurrentGrantsAsync(credential, token);
                }))));
        await host.ReadyAsync();

        try
        {
            using (NamedPipeClientStream abandoned = NewClient(host.Names, IpcEndpoint.Control))
            {
                await abandoned.ConnectAsync(host.Token);
                await OpenAsync(abandoned, IpcEndpoint.Control, host.Token);
                await SendAsync(abandoned, ControlOperations.EnrollRoot, new EnrollRootRequest
                {
                    SelectedPath = CreateDirectory("cancelled-before-authorization"),
                }, host.Token);
                await authorizationEntered.Task.WaitAsync(host.Token);
            }

            await requestCancelled.Task.WaitAsync(host.Token);
            Stopwatch admission = Stopwatch.StartNew();
            RootControlOutcome<ListManagedRootsResult> busy = await host.Client.ListAsync(new(), host.Token);
            Assert.Equal(RootControlState.Busy, busy.State);
            Assert.True(admission.Elapsed < TimeSpan.FromSeconds(2));
        }
        finally
        {
            releaseAuthorization.TrySetResult();
        }

        RootControlOutcome<ListManagedRootsResult> settled = await host.Client.ListAsync(new(), host.Token);
        if (settled.State == RootControlState.Busy)
        {
            settled = await host.Client.ListAsync(new(), host.Token);
        }

        Assert.Empty(Success(settled).Roots);
    }

    [WindowsTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RootCleanupHonorsTheFirstDmlBoundary(bool remove, bool admitted)
    {
        string path = CreateDirectory("owned-root");
        string source = Path.Combine(path, "source.txt");
        await File.WriteAllTextAsync(source, "source remains");
        await SeedRootControlsAsync(async store => await EnrollAsync(new(store), path));
        TaskCompletionSource entered = NewRootSignal(), release = NewRootSignal();
        RootWriteStage block = admitted ? RootWriteStage.AfterDml : RootWriteStage.BeforeDml;
        TaskCompletionSource admissionArmed = NewRootSignal();
        TimeSpan controlBudget = TimeSpan.FromSeconds(2), admissionBudget = controlBudget / 2;
        int cleanupTimedOut = 0;
        // Real deadlines can expire before a slow runner reaches the checkpoint.
        TestClock clock = new()
        {
            TimerCreated = due =>
            {
                if (due == admissionBudget && Volatile.Read(ref cleanupTimedOut) != 0)
                {
                    admissionArmed.TrySetResult();
                }
            },
        };
        await using RootControlHost host = new(Data, new(Ipc: new(Clock: clock,
            Timing: PipeServerTiming.Default with { Control = controlBudget },
            Roots: new(WriteCheckpoint: async (stage, token) =>
            {
                if (stage == block)
                {
                    entered.SetResult();
                    Assert.Equal(!admitted, token.CanBeCanceled);
                    await release.Task.WaitAsync(token);
                }
            }))));
        SqliteConnectionFactory store = await host.ReadyAsync();
        await SeedRootCacheAsync(store);
        try
        {
            Task<(RootControlState State, Guid? Correlation)> control = CleanupAsync(host, remove);
            await entered.Task.WaitAsync(host.Token);
            clock.Advance(controlBudget);
            var timedOut = await control;
            Assert.Equal(RootControlState.Uncertain, timedOut.State);
            Assert.NotNull(timedOut.Correlation); // Wire CONTROL_TIMEOUT, not a local transport deadline.

            if (admitted)
            {
                Volatile.Write(ref cleanupTimedOut, 1);
                var waiting = host.Client.ListAsync(new(), host.Token);
                await admissionArmed.Task.WaitAsync(host.Token);
                clock.Advance(admissionBudget);
                Assert.Equal(RootControlState.Busy, (await waiting).State);
            }
        }
        finally
        {
            release.TrySetResult();
            // Expire the last reply's drain, or its pipe instance blocks host shutdown.
            clock.Advance(PipeServerTiming.Default.TerminalWrite);
        }

        ListManagedRootsResult settled = Success(await host.Client.ListAsync(new(), host.Token));
        if (admitted && remove)
        {
            Assert.Empty(settled.Roots);
            foreach (string table in new[] { "file_entries", "scan_runs", "index_jobs", "excluded_paths", "client_root_grants" })
            {
                Assert.Equal(0, await ScalarAsync<long>(store, $"SELECT count(*) FROM {table} WHERE root_id = 1;"));
            }
        }
        else
        {
            ManagedRoot root = Assert.Single(settled.Roots);
            Assert.Equal(!admitted, root.Enabled);
            Assert.Equal(1, await ScalarAsync<long>(store, "SELECT count(*) FROM file_entries WHERE root_id = 1;"));
            Assert.Equal(admitted ? 0 : 1, await ScalarAsync<long>(store, "SELECT count(*) FROM file_entries WHERE sha256 IS NOT NULL;"));
            Assert.Equal(admitted ? "cancelled" : "queued",
                await ScalarAsync<string>(store, "SELECT status FROM index_jobs WHERE dedupe_key = 'synthetic-future';"));
            Assert.Equal(1, await ScalarAsync<long>(store, "SELECT count(*) FROM excluded_paths WHERE root_id = 1;"));
            Assert.Equal(1, await ScalarAsync<long>(store, "SELECT count(*) FROM client_root_grants WHERE root_id = 1;"));
        }

        Assert.Equal(admitted ? 0 : 1, await SyntheticFtsCountAsync(store));
        Assert.Equal("source remains", await File.ReadAllTextAsync(source, host.Token));
    }

    [WindowsTheory]
    [InlineData("before-writer", false, RootControlState.Denied)]
    [InlineData("after-dml", false, RootControlState.Offline)]
    [InlineData("committing", false, RootControlState.Uncertain)]
    [InlineData("after-commit", true, RootControlState.Uncertain)]
    [InlineData("release-denied", true, RootControlState.Uncertain)]
    public async Task RootWritesReauthorizeAtWriterEntryAndDoNotSendDefinitiveErrorsAfterEnteringCommit(
        string fault, bool committed, RootControlState expected)
    {
        string selected = CreateDirectory("write-entry");
        await SeedRootControlsAsync();
        TaskCompletionSource entered = NewRootSignal(), release = NewRootSignal();
        SqliteConnectionFactory? live = null;
        int reads = 0;
        await using RootControlHost host = new(Data, new(Ipc: new(
            Roots: new(WriteCheckpoint: async (stage, token) =>
            {
                if (stage == RootWriteStage.BeforeWriter && fault == "before-writer")
                {
                    entered.SetResult();
                    await release.Task.WaitAsync(token);
                }
                else if (stage == RootWriteStage.AfterDml && fault == "after-dml"
                    || stage == RootWriteStage.Committing && fault == "committing"
                    || stage == RootWriteStage.AfterCommit && fault == "after-commit")
                {
                    throw new IOException("synthetic transaction fault");
                }
            }),
            DecorateAuthorization: reader => new FixturePipeAuthorizationReader(reader.FindCredentialAsync,
                async (credential, token) =>
                {
                    if (fault == "release-denied" && Interlocked.Increment(ref reads) == 2)
                    {
                        await DisableCredentialAsync(live ?? throw new InvalidOperationException("The fixture store is missing."));
                    }

                    return await reader.ReadCurrentGrantsAsync(credential, token);
                }))));
        live = await host.ReadyAsync();
        Task<RootControlOutcome<ManagedRoot>> write = host.Client.EnrollAsync(new() { SelectedPath = selected }, host.Token);
        if (fault == "before-writer")
        {
            await entered.Task.WaitAsync(host.Token);
            try
            {
                await DisableCredentialAsync(live);
            }
            finally
            {
                release.TrySetResult();
            }
        }

        Assert.Equal(expected, (await write).State);
        IndexRoot[] roots = (await new SqliteIndexRootRepository(live).ListAsync()).ToArray();
        Assert.Equal(committed ? 1 : 0, roots.Length);
        if (committed)
        {
            Assert.False(roots[0].Enabled);
        }

        static Task DisableCredentialAsync(SqliteConnectionFactory store) =>
            ExecuteAsync(store, "UPDATE mcp_clients SET enabled = 0 WHERE profile_id = $id;", ("$id", ControlProfile));
    }

    [WindowsTheory]
    [InlineData(false, IpcErrorCodes.RootDisabled)]
    [InlineData(true, IpcErrorCodes.RootNotFound)]
    public async Task CommittedRevocationWithholdsAnAdmittedQueryAndStopsStaleStartupPublication(bool remove, string rejection)
    {
        string stopped = CreateDirectory("revoked-root");
        string unaffected = CreateDirectory("other-root");
        const string kept = "untouched-source";
        await File.WriteAllTextAsync(Path.Combine(stopped, "untouched.txt"), kept);
        TaskCompletionSource grantCheck = NewRootSignal(), reply = NewRootSignal(), walking = NewRootSignal();
        TaskCompletionSource scanCancelled = NewRootSignal();
        using ManualResetEventSlim walk = new();
        await SeedRootControlsAsync(async store =>
        {
            SqliteIndexRootRepository roots = new(store);
            await EnrollAsync(roots, stopped);
            await EnrollAsync(roots, unaffected);
        });
        PipeReplyScope scope = new(PipeScopeKind.Root, [new(1)]);
        int checks = 0;
        await using RootControlHost host = new(Data, new(
            DecorateReader: inner => new ObservedReader(inner, (id, token) =>
            {
                if (id == 1)
                {
                    walking.TrySetResult();
                    try
                    {
                        walk.Wait(token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        scanCancelled.TrySetResult();
                        throw;
                    }
                }
            }),
            Ipc: new(Dispatch: new(Query: (_, _, _) => ValueTask.FromResult(SyntheticReply(scope, 1))),
                DecorateAuthorization: reader => new FixturePipeAuthorizationReader(reader.FindCredentialAsync,
                    async (credential, token) =>
                    {
                        if (credential.Kind == IpcCredentialKind.Query && Interlocked.Increment(ref checks) == 2)
                        {
                            grantCheck.SetResult();
                            await reply.Task.WaitAsync(token);
                        }

                        return await reader.ReadCurrentGrantsAsync(credential, token);
                    }))));
        try
        {
            await walking.Task.WaitAsync(host.Token);
            SqliteConnectionFactory store = await host.Store;
            await SeedRootCacheAsync(store);
            using NamedPipeClientStream query = NewClient(host.Names, IpcEndpoint.Query);
            await query.ConnectAsync(host.Token);
            await OpenAsync(query, IpcEndpoint.Query, host.Token);
            Guid id = await SendAsync(query, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), host.Token);
            await grantCheck.Task.WaitAsync(host.Token);
            Assert.Equal(RootControlState.Succeeded, (await CleanupAsync(host, remove)).State);
            await scanCancelled.Task.WaitAsync(host.Token);
            reply.SetResult();
            await AssertRejectionAsync(query, IpcEndpoint.Query, id, rejection, false, host.Token);
            await host.ReadyAsync();

            Assert.Equal(0, await SyntheticFtsCountAsync(store));
            Assert.Equal(kept, await File.ReadAllTextAsync(Path.Combine(stopped, "untouched.txt"), host.Token));
            var scans = new SqliteScanRunRepository(store);
            Assert.Equal(ScanStatus.Completed, (await scans.GetLatestAsync(2))?.Status);
            if (remove)
            {
                Assert.Null(await scans.GetLatestAsync(1));
            }
            else
            {
                Assert.Equal(ScanTerminalReason.Cancelled, (await scans.GetLatestAsync(1))?.Reason);
                Assert.Equal("cached.txt:0", await ScalarAsync<string>(store,
                    "SELECT group_concat(relative_path || ':' || is_deleted) FROM file_entries WHERE root_id = 1;"));
                IndexRoot disabled = Assert.IsType<IndexRoot>(await new SqliteIndexRootRepository(store).GetByIdAsync(1, host.Token));
                Assert.False(disabled.Enabled);
                Assert.Equal(IndexRootStatus.Pending, disabled.Status);
                Assert.Equal(0, await ScalarAsync<long>(store,
                    "SELECT count(*) FROM index_jobs WHERE root_id = 1 AND status IN ('queued', 'running');"));
                Assert.Equal("cancelled", await ScalarAsync<string>(store,
                    "SELECT status FROM index_jobs WHERE root_id = 1 AND dedupe_key = 'synthetic-future';"));
            }
        }
        finally
        {
            reply.TrySetResult();
            walk.Set();
        }
    }

    [WindowsFact]
    public async Task ReindexDuringRuntimeScanCoalescesAndRapidReenableKeepsTheNewPolicyMarker()
    {
        await SeedRootControlsAsync(async store => await EnrollAsync(new(store), CreateDirectory("runtime-toggle")));
        TaskCompletionSource<ScanRun> walking = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = NewRootSignal(), cancelled = NewRootSignal();
        Channel<RootReconciliationObservation> results = Channel.CreateUnbounded<RootReconciliationObservation>();
        TestClock clock = new(DateTimeOffset.UtcNow);
        await using RootControlHost host = new(Data, new(IndexingClock: clock, Reconciliation: new(
            BeforeWalk: async (run, token) =>
            {
                if (walking.TrySetResult(run))
                {
                    try
                    {
                        await release.Task.WaitAsync(token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        cancelled.TrySetResult();
                        await release.Task;
                        throw;
                    }
                }
            },
            Observe: observation =>
            {
                if (observation.Event == RootReconciliationEvent.Result)
                {
                    results.Writer.TryWrite(observation);
                }
            })));
        SqliteConnectionFactory store = await host.ReadyAsync();
        var id = new RootIdRequest { RootId = 1 };
        try
        {
            Assert.Equal(RootControlState.Succeeded, (await host.Client.ReindexAsync(id, host.Token)).State);
            ScanRun old = await walking.Task.WaitAsync(host.Token);
            Assert.Equal(ReindexDisposition.Queued, Success(await host.Client.ReindexAsync(id, host.Token)).Disposition);
            Assert.Equal(ReindexDisposition.Coalesced, Success(await host.Client.ReindexAsync(id, host.Token)).Disposition);
            ManagedRoot disabled = Success(await host.Client.SetEnabledAsync(new() { RootId = 1, Enabled = false }, host.Token));
            Assert.Equal(RootStatus.Pending, disabled.Status);
            await cancelled.Task.WaitAsync(host.Token);
            ManagedRoot enabled = Success(await host.Client.SetEnabledAsync(new() { RootId = 1, Enabled = true }, host.Token));
            Assert.Equal(old.ExpectedPolicyRevision + 2, enabled.PolicyRevision);
            Assert.Equal(1, await ScalarAsync<long>(store,
                "SELECT count(*) FROM index_jobs WHERE root_id = 1 AND status = 'queued' AND expected_policy_revision = $id;",
                enabled.PolicyRevision));

            release.TrySetResult();
            RootReconciliationObservation retired = await results.Reader.ReadAsync(host.Token);
            Assert.Equal(old.ExpectedPolicyRevision, retired.PolicyRevision);
            Assert.Equal(ScanStatus.Cancelled, retired.Status);
            Assert.Equal(RootMarkerDisposition.Stopped, retired.Outcome?.Disposition);
            RootReconciliationObservation current = await results.Reader.ReadAsync(host.Token);
            Assert.Equal(enabled.PolicyRevision, current.PolicyRevision);
            Assert.Equal(ScanStatus.Completed, current.Status);
            Assert.Equal(IndexRootStatus.Ready, (await new SqliteIndexRootRepository(store).GetByIdAsync(1))?.Status);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerRevocationCancelsAnInFlightPathReadBeforeItCanPublish(bool remove)
    {
        string selected = CreateDirectory("path-revocation");
        await SeedRootControlsAsync(async store => await EnrollAsync(new(store), selected));
        TaskCompletionSource entered = NewRootSignal(), cancelled = NewRootSignal(), drain = NewRootSignal();
        TaskCompletionSource<PathJobObservation> settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using RootControlHost host = new(Data, new(Watching: new(RootMarkersOnly: true),
            PathJobs: new(DecorateReader: inner => new BlockingPathReader(inner, entered, cancelled, drain.Task),
                Observe: observation =>
                {
                    if (observation is { RootId: 1, JobId: not null } && entered.Task.IsCompletedSuccessfully)
                    {
                        settled.TrySetResult(observation);
                    }
                })));
        SqliteConnectionFactory store = await host.ReadyAsync();
        const string name = "synthetic-path.txt";
        const string payload = "unchanged source";
        string source = Path.Combine(selected, name);
        SqliteFileEntryRepository files = new(store);
        FileEntry? fenced;
        try
        {
            await File.WriteAllTextAsync(source, payload, host.Token);
            IndexRoot root = Assert.IsType<IndexRoot>(await new SqliteIndexRootRepository(store).GetByIdAsync(1, host.Token));
            Assert.Equal(PathBatchOutcome.Queued, await new SqliteIndexJobRepository(store)
                .TryEnqueuePathsAsync(root.Id, root.PolicyRevision, [name.ToUpperInvariant()], DateTimeOffset.UtcNow, host.Token));
            await entered.Task.WaitAsync(host.Token);
            Assert.Equal(RootControlState.Succeeded, (await CleanupAsync(host, remove)).State);
            await cancelled.Task.WaitAsync(host.Token);
            Assert.False(settled.Task.IsCompleted);
            fenced = await files.GetByPathAsync(1, name, host.Token);
            Assert.Null(fenced?.Sha256);
            if (remove)
            {
                Assert.Null(fenced);
            }
        }
        finally
        {
            drain.TrySetResult();
        }

        Assert.Equal(PathJobOutcome.LeaseLost, (await settled.Task.WaitAsync(host.Token)).Outcome);
        Assert.Equal(fenced, await files.GetByPathAsync(1, name, host.Token));
        Assert.Equal(payload, await File.ReadAllTextAsync(source, host.Token));
    }

    [WindowsFact]
    public async Task RootChurnDoesNotEvictLiveHealthOrResurrectRemovedObservations()
    {
        await SeedRootControlsAsync(async store =>
        {
            SqliteIndexRootRepository roots = new(store);
            for (int i = 1; i <= 32; i++)
            {
                await EnrollAsync(roots, CreateDirectory($"health-{i}"), enabled: i is 1 or 2 or 32);
            }
        });
        TaskCompletionSource<IServiceHealthQueries> observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using RootControlHost host = new(Data, new(CaptureHealthQueries: observed.SetResult));
        SqliteConnectionFactory store = await host.ReadyAsync();
        WorkerHealthQueries health = Assert.IsType<WorkerHealthQueries>(await observed.Task.WaitAsync(host.Token));
        SqliteScanRunRepository scans = new(store);
        ScanRun live = await scans.StartAsync(1, ScanType.Reconciliation, DateTimeOffset.UtcNow, host.Token);
        health.RuntimeObserved(new(RootReconciliationEvent.Started, live.RootId, live.ExpectedPolicyRevision, live.CorrelationId));
        var roots = new SqliteIndexRootRepository(store);
        IndexRoot other = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(2, host.Token));
        health.RuntimeObserved(new(RootReconciliationEvent.ProbeFailed, other.Id, other.PolicyRevision,
            Outcome: new(RootMarkerDisposition.Failed, ProbeFailure: RootProbeFailure.AccessDenied)));
        for (int i = 3; i < 32; i++)
        {
            health.RuntimeObserved(new(RootReconciliationEvent.Recovered, i, 1));
        }

        ScanRun removed = await scans.StartAsync(32, ScanType.Reconciliation, DateTimeOffset.UtcNow, host.Token);
        health.RuntimeObserved(new(RootReconciliationEvent.Started, removed.RootId, removed.ExpectedPolicyRevision, removed.CorrelationId));
        Assert.Equal(32, Success(await host.Client.RemoveAsync(new() { RootId = 32 }, host.Token)).RootId);
        health.RuntimeObserved(new(RootReconciliationEvent.Uncommitted, removed.RootId, removed.ExpectedPolicyRevision,
            removed.CorrelationId, Issue: RootReconciliationIssue.WriteFailed));
        ManagedRoot replacement = Success(await host.Client.EnrollAsync(new()
        {
            SelectedPath = CreateDirectory("health-replacement"),
        }, host.Token));
        Assert.True(replacement.RootId > removed.RootId);
        Assert.True(Success(await host.Client.SetEnabledAsync(new() { RootId = replacement.RootId, Enabled = true }, host.Token)).Enabled);
        ScanRun newRun = await scans.StartAsync(replacement.RootId, ScanType.Initial, DateTimeOffset.UtcNow, host.Token);
        health.RuntimeObserved(new(RootReconciliationEvent.Started, newRun.RootId, newRun.ExpectedPolicyRevision, newRun.CorrelationId));
        var snapshot = Assert.IsType<IndexStatusResult.Success>(await health.GetIndexStatusAsync(host.Token));
        Assert.Equal(32, snapshot.Roots.Length);
        Assert.DoesNotContain(snapshot.Roots, item => item.Index.RootId == removed.RootId);
        RootIndexHealth active = Assert.Single(snapshot.Roots, item => item.Index.RootId == live.RootId);
        Assert.Equal(RunningScanState.Active, active.RunningScan);
        Assert.Equal(ScanCoverage.InProgress, active.MetadataCoverage);
        Assert.Equal(RootProbeFailure.AccessDenied, Assert.Single(snapshot.Roots, item => item.Index.RootId == other.Id).TerminalProbeFailure);
    }

    [RootRevocationPerformanceFact]
    public async Task MeasureRootRevocationOnSyntheticStore()
    {
        const int entries = 100_000, history = 17_500;
        const string payload = "syntheticunseenterm";
        foreach (bool remove in new[] { false, true })
        {
            string data = Path.Combine(Fixture, remove ? "remove-data" : "disable-data");
            string target = CreateDirectory(remove ? "remove-target" : "disable-target");
            string other = CreateDirectory(remove ? "remove-other" : "disable-other");
            using (SqliteConnectionFactory seed = await CreateMigratedAsync(data))
            {
                await SeedCredentialAsync(seed, IpcEndpoint.Control);
                SqliteIndexRootRepository roots = new(seed);
                IndexRoot root = await EnrollAsync(roots, target);
                await roots.UpdateStateAsync(root.Id, true, IndexRootStatus.Paused, DateTimeOffset.UtcNow);
                await EnrollAsync(roots, other);
            }

            WatchingProbe watches = new();
            TaskCompletionSource<TimeSpan> hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource ran = NewRootSignal();
            long writerEntered = 0;
            int afterControl = 0;
            await using RootControlHost host = new(data, new(Watching: new(DecorateFactory: watches.Decorate, RootMarkersOnly: true),
                Reconciliation: new(Observe: observation =>
                {
                    if (Volatile.Read(ref afterControl) == 1 && observation is
                        { Event: RootReconciliationEvent.Result, RootId: 2, Status: ScanStatus.Completed })
                    {
                        ran.TrySetResult();
                    }
                }),
                Ipc: new(Roots: new(WriteCheckpoint: (stage, _) =>
                {
                    if (stage == RootWriteStage.WriterAcquired)
                    {
                        writerEntered = Stopwatch.GetTimestamp();
                    }
                    else if (stage == RootWriteStage.AfterCommit)
                    {
                        hold.TrySetResult(Stopwatch.GetElapsedTime(writerEntered));
                    }

                    return Task.CompletedTask;
                }))), timeout: TimeSpan.FromMinutes(3));
            SqliteConnectionFactory store = await host.ReadyAsync();
            ObservedWatch watch = await watches.GetWatchAsync(2);
            await ExecuteAsync(store,
                """
                    WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i < $entries)
                    INSERT INTO file_entries (root_id,relative_path,path_key,parent_path_key,name,extension,entry_type,
                        created_at_fs,modified_at_fs,last_seen_at,indexing_status,extraction_status,sha256)
                    SELECT 1, 'cached-' || i, 'CACHED-' || i, '', 'cached-' || i, '', 'file',
                        $at, $at, $at, 'indexed', 'extracted', lower(hex(zeroblob(32))) FROM n;
                    INSERT INTO file_contents (file_id,file_revision,extracted_text,extractor,extractor_version,
                        extracted_at,content_length)
                    SELECT id, revision, $payload, 'plain-text', '1', $at, length($payload) FROM file_entries WHERE root_id = 1;
                    WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i < $history)
                    INSERT INTO scan_runs (root_id,generation,scan_type,status,started_at,completed_at)
                    SELECT 1, i, 'reconciliation', 'completed', $at, $at FROM n;
                    WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i < $history)
                    INSERT INTO index_jobs (root_id,job_type,dedupe_key,status,created_at,next_attempt_at,completed_at,
                        expected_policy_revision,attempts,error_message)
                    SELECT 1, 'reconcile', 'root-reconcile', 'completed', $at, $at, $at, 2, 1, 'reconcile_completed' FROM n;
                    """, ("$entries", entries), ("$history", history), ("$at", UtcTimestamp.Format(DateTimeOffset.UtcNow.AddYears(-1))),
                ("$payload", payload));
            Assert.Equal(entries, await SyntheticFtsCountAsync(store));
            var cleanup = await CleanupAsync(host, remove);
            Assert.Contains(cleanup.State, new[] { RootControlState.Succeeded, RootControlState.Uncertain });
            TimeSpan writerHold = await hold.Task.WaitAsync(host.Token);
            testOutput.WriteLine($"{(remove ? "remove" : "disable")}: {entries:N0} entries, {history:N0} jobs and scans each, " +
                $"{entries * payload.Length:N0} synthetic text bytes; writer through commit {writerHold.TotalMilliseconds:F0} ms; {cleanup.State}");
            Assert.Equal(0, await SyntheticFtsCountAsync(store));
            Assert.Equal(remove ? 0 : entries, await ScalarAsync<long>(store, "SELECT count(*) FROM file_entries WHERE root_id = 1;"));

            const string after = "after-cleanup";
            Directory.CreateDirectory(Path.Combine(other, after));
            await watch.WaitForRecordAsync(RootWatchAction.Created, after);
            Volatile.Write(ref afterControl, 1);
            Assert.Equal(RootControlState.Succeeded, (await host.Client.ReindexAsync(new() { RootId = 2 }, host.Token)).State);
            await ran.Task.WaitAsync(host.Token);
        }
    }

    private sealed class RootRevocationPerformanceFactAttribute : FactAttribute
    {
        public RootRevocationPerformanceFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("LFI_RUN_PERFORMANCE") != "1")
            {
                Skip = "The Windows root revocation measurement requires LFI_RUN_PERFORMANCE=1.";
            }
        }
    }

    private async Task SeedRootControlsAsync(Func<SqliteConnectionFactory, Task>? seed = null)
    {
        using SqliteConnectionFactory store = await CreateMigratedAsync(Data);
        await SeedCredentialAsync(store, IpcEndpoint.Control);
        await SeedCredentialAsync(store, IpcEndpoint.Query);
        if (seed is not null)
        {
            await seed(store);
        }
    }

    private static Task SeedRootCacheAsync(SqliteConnectionFactory store) =>
        ExecuteAsync(store,
            """
            DELETE FROM file_entries WHERE root_id = 1;
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension, entry_type,
                created_at_fs, modified_at_fs, last_seen_at, indexing_status, extraction_status, sha256)
            VALUES (1, 'cached.txt', 'CACHED.TXT', '', 'cached.txt', '.txt', 'file', $at, $at, $at,
                'indexed', 'extracted', lower(hex(zeroblob(32))));
            INSERT INTO file_contents (file_id, file_revision, extracted_text, extractor, extractor_version,
                extracted_at, content_length)
            SELECT id, revision, 'syntheticunseenterm', 'plain-text', '1', $at, 19 FROM file_entries WHERE root_id = 1;
            INSERT INTO index_jobs (root_id, job_type, dedupe_key, status, created_at, next_attempt_at, expected_policy_revision)
            SELECT id, 'reconcile', 'synthetic-future', 'queued', $at, '2099-01-01T00:00:00.000Z', policy_revision
            FROM index_roots WHERE id = 1;
            INSERT INTO excluded_paths (root_id, relative_path, path_key, recursive, created_at)
            VALUES (1, 'excluded', 'EXCLUDED', 1, $at);
            INSERT INTO client_root_grants (client_id, root_id, allow_metadata, allow_content, granted_at)
            SELECT id, 1, 1, 1, $at FROM mcp_clients WHERE profile_id = $query;
            """, ("$at", UtcTimestamp.Format(DateTimeOffset.UtcNow)), ("$query", QueryProfile));

    private static async Task<(RootControlState State, Guid? Correlation)> CleanupAsync(RootControlHost host, bool remove)
    {
        if (remove)
        {
            var outcome = await host.Client.RemoveAsync(new() { RootId = 1 }, host.Token);
            return (outcome.State, outcome.CorrelationId);
        }

        var disabled = await host.Client.SetEnabledAsync(new() { RootId = 1, Enabled = false }, host.Token);
        return (disabled.State, disabled.CorrelationId);
    }

    private static T Success<T>(RootControlOutcome<T> outcome) where T : class
    {
        Assert.Equal(RootControlState.Succeeded, outcome.State);
        return Assert.IsType<T>(outcome.Result);
    }

    private static TaskCompletionSource NewRootSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class RootControlHost : IAsyncDisposable
    {
        private readonly Process _self = Process.GetCurrentProcess();
        private readonly CancellationTokenSource _stop;
        private readonly StartupOutput _output;
        private readonly StringWriter _error = new(CultureInfo.InvariantCulture);
        private readonly Task<int> _running;
        private readonly TaskCompletionSource _idle = NewRootSignal();

        internal RootControlHost(string data, WorkerRunHooks? options = null, TimeSpan? timeout = null)
        {
            _stop = new(timeout ?? TestTimeout);
            options ??= new();
            Guid suffix = Guid.NewGuid();
            SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
            Names = PipeNames.For(owner.Value, suffix);
            Client = new(() => new(owner, IpcEndpoint.Control, suffix, _self.SafeHandle, ReadFixtureCapability));
            TaskCompletionSource<SqliteConnectionFactory> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _output = new(_idle.SetResult);
            Store = opened.Task.WaitAsync(Token);
            _running = RunForegroundAsync(data, _output, _error, Token, options with
            {
                BeforeMigration = (store, _) => { opened.SetResult(store); return Task.CompletedTask; },
                Ipc = (options.Ipc ?? new()) with { NameSuffix = suffix },
                Reconciliation = options.Reconciliation ?? new(Disabled: true),
            });
        }

        internal RootManagementClient Client { get; }
        internal PipeNames Names { get; }
        internal Task<SqliteConnectionFactory> Store { get; }
        internal CancellationToken Token => _stop.Token;

        internal async Task<SqliteConnectionFactory> ReadyAsync()
        {
            await _idle.Task.WaitAsync(Token);
            return await Store;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _stop.CancelAsync();
                Assert.Equal(0, await _running.WaitAsync(TestTimeout));
                Assert.Empty(_error.ToString());
            }
            finally
            {
                _self.Dispose();
                _stop.Dispose();
                _output.Dispose();
                _error.Dispose();
            }
        }
    }
}
