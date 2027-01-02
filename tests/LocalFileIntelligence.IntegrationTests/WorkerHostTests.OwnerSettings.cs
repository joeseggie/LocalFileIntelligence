using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Desktop.Settings;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using static LocalFileIntelligence.IntegrationTests.NamedPipeEndpointTests;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsFact]
    public async Task OwnerEditsPersistThroughForegroundPipesEvenBeforeARegistrationIsEnabled()
    {
        string selected = CreateDirectory("synthetic-exclusions");
        string another = CreateDirectory("synthetic-second-registration");
        Directory.CreateDirectory(Path.Combine(selected, "Cache"));
        Directory.CreateDirectory(Path.Combine(selected, "Mixed", "Folder"));
        IndexRoot root;
        IndexRoot second;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected, enabled: false);
            second = await EnrollAsync(new(seed), another, enabled: false);
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        using Process self = Process.GetCurrentProcess();
        Guid instance = Guid.NewGuid();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        using CancellationTokenSource stop = new(TestTimeout);
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using StartupOutput output = new(() => idle.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(Ipc: new(NameSuffix: instance)));
        OwnerSettingsClient client = new(() => new(owner, IpcEndpoint.Control, instance, self.SafeHandle, ReadFixtureCapability));
        try
        {
            await idle.Task.WaitAsync(stop.Token);
            var listed = Assert.IsType<ListManagedRootsResult>((await client.ListRootsAsync(0, stop.Token)).Value);
            Assert.Collection(listed.Roots,
                first => { Assert.Equal(root.Id, first.RootId); Assert.False(first.Enabled); },
                last => Assert.Equal(second.Id, last.RootId));
            using (var paging = NewClient(PipeNames.For(owner.Value, instance), IpcEndpoint.Control))
            {
                IpcProtocolVersion pin = new(1, 0);
                await paging.ConnectAsync(stop.Token);
                await OpenAsync(paging, IpcEndpoint.Control, stop.Token, pin, pin);
                Guid requestId = await SendAsync(paging, ControlOperations.ListManagedRoots, new ListManagedRootsRequest { Limit = 1 }, stop.Token, pin);
                var response = await ReplyAsync<ListManagedRootsResult>(paging, IpcEndpoint.Control, ControlOperations.ListManagedRoots,
                    requestId, stop.Token);
                Assert.Equal(pin, response.ProtocolVersion);
                var page = Assert.IsType<ListManagedRootsResult>(response.Result);
                Assert.Equal(root.Id, Assert.Single(page.Roots).RootId);
                Assert.Equal(root.Id, page.NextAfterRootId);
                var continuation = Assert.IsType<ListManagedRootsResult>((await client.ListRootsAsync(root.Id, stop.Token)).Value);
                Assert.Equal(second.Id, Assert.Single(continuation.Roots).RootId);
                Assert.Null(continuation.NextAfterRootId);
            }

            var initial = Assert.IsType<LocalSettingsSnapshot>((await client.ReadAsync(stop.Token)).Value);
            Assert.Equal(30, initial.IntervalMinutes);
            LocalSettingsSnapshot saved = Assert.IsType<LocalSettingsSnapshot>((await client.SaveAsync(new()
            {
                IntervalMinutes = 75,
                ExpectedRevision = initial.Revision,
            }, stop.Token)).Value);
            Assert.Equal(75, saved.IntervalMinutes);
            Assert.NotEqual(initial.Revision, saved.Revision);

            var changed = Assert.IsType<ReplaceRootExclusionsResult>((await SaveAsync(root.PolicyRevision,
                [new() { RelativePath = "mixed/folder", Recursive = true }])).Value);
            Assert.Equal(ExclusionReconciliation.Deferred, changed.Reconciliation);
            Assert.Equal(@"Mixed\Folder", Assert.Single(changed.Snapshot.Rules).RelativePath);
            RootExclusionsSnapshot loaded;
            await using (SettingsController controller = new(client, new()))
            {
                await controller.LoadExclusionsAsync(root.Id, token: stop.Token);
                Assert.Equal(changed.Snapshot.PolicyRevision, controller.State.SavedPolicy?.PolicyRevision);
                Assert.Equal(@"Mixed\Folder", Assert.Single(controller.State.DraftRules).RelativePath);

                controller.SetExclusionDraft([SettingsController.NewFolderRule("cache"), .. controller.State.DraftRules]);
                await controller.SaveExclusionsAsync(false, stop.Token);
                Assert.Equal(ExclusionReconciliation.Deferred, controller.State.Reconciliation);
                Assert.Equal(["Cache", @"Mixed\Folder"], controller.State.DraftRules.Select(static rule => rule.RelativePath));

                await controller.SaveExclusionsAsync(false, stop.Token);
                Assert.Equal(ExclusionReconciliation.Unchanged, controller.State.Reconciliation);
                Assert.Equal(["Cache", @"Mixed\Folder"], controller.State.DraftRules.Select(static rule => rule.RelativePath));

                await controller.LoadExclusionsAsync(root.Id, token: stop.Token);
                loaded = Assert.IsType<RootExclusionsSnapshot>(controller.State.SavedPolicy);
                Assert.Equal(changed.Snapshot.PolicyRevision + 1, loaded.PolicyRevision);
                Assert.Equal(["Cache", @"Mixed\Folder"], controller.State.DraftRules.Select(static rule => rule.RelativePath));
            }

            const string missing = "private-synthetic-not-present.txt";
            var unverified = await SaveAsync(loaded.PolicyRevision, [.. loaded.Rules, new() { RelativePath = missing, Recursive = false }]);
            Assert.Equal(OwnerSettingsStatus.RuleUnverified, unverified.Status);
            var detail = Assert.IsType<ExclusionRuleError>(unverified.Error?.ExclusionRule);
            Assert.Equal((loaded.Rules.Count, ExclusionRuleFailure.Missing), (detail.Index, detail.Reason));
            Assert.DoesNotContain(missing, unverified.Error?.Message);

            Directory.Move(selected, selected + "-old");
            Directory.CreateDirectory(selected);
            File.WriteAllText(Path.Combine(selected, "replacement.txt"), "synthetic");
            Assert.Equal(OwnerSettingsStatus.BindingUnverified,
                (await SaveAsync(loaded.PolicyRevision, [.. loaded.Rules, new() { RelativePath = "replacement.txt", Recursive = false }])).Status);
            Assert.Equal(OwnerSettingsStatus.InvalidMessage, (await SaveAsync(loaded.PolicyRevision, [])).Status);
            var cleared = Assert.IsType<ReplaceRootExclusionsResult>((await SaveAsync(loaded.PolicyRevision, [], confirm: true)).Value);
            Assert.Equal(ExclusionReconciliation.Deferred, cleared.Reconciliation);
            Assert.Empty(cleared.Snapshot.Rules);
            Assert.False(host.IsCompleted);
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
        Assert.Empty(error.ToString());
        using SqliteConnectionFactory reopened = await CreateMigratedAsync(Data);
        Assert.Equal(75, (await new SqliteLocalSettingsRepository(reopened).ReadAsync(default)).Settings?.IntervalMinutes);
        OwnerPolicyRead current = await new SqliteIndexRootRepository(reopened).ReadOwnerPolicyAsync(root.Id, default);
        Assert.False(Assert.IsType<IndexRoot>(current.Root).Enabled);
        Assert.Empty(Assert.IsType<RootExclusionRules>(current.Rules).Rules);

        Task<OwnerSettingsOutcome<ReplaceRootExclusionsResult>> SaveAsync(long revision, IReadOnlyList<ExclusionRule> rules,
            bool confirm = false) => client.ReplaceExclusionsAsync(new()
            {
                RootId = root.Id,
                ExpectedPolicyRevision = revision,
                Rules = rules,
                ConfirmScopeExpansion = confirm,
            }, stop.Token);
    }

    [WindowsFact]
    public async Task OwnerPolicyStorageFaultReportsARedactedCorrelatedFailure()
    {
        const string privateDetail = "private-synthetic-exclusion-storage-fault";
        string selected = CreateDirectory("synthetic-exclusion-storage");
        Directory.CreateDirectory(Path.Combine(selected, "Cache"));
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected, enabled: false);
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
            await ExecuteAsync(seed,
                $"""
                CREATE TRIGGER synthetic_reject_exclusion BEFORE INSERT ON excluded_paths
                BEGIN SELECT RAISE(ABORT, '{privateDetail}'); END;
                """);
        }

        using Process self = Process.GetCurrentProcess();
        Guid instance = Guid.NewGuid();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        using CancellationTokenSource stop = new(TestTimeout);
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using StartupOutput output = new(() => idle.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(Ipc: new(NameSuffix: instance)));
        OwnerSettingsClient client = new(() => new(owner, IpcEndpoint.Control, instance, self.SafeHandle, ReadFixtureCapability));
        IpcError failure;
        try
        {
            await idle.Task.WaitAsync(stop.Token);
            var attempted = await client.ReplaceExclusionsAsync(new()
            {
                RootId = root.Id,
                ExpectedPolicyRevision = root.PolicyRevision,
                Rules = [new() { RelativePath = "Cache", Recursive = true }],
            }, stop.Token);
            Assert.Equal(OwnerSettingsStatus.Unavailable, attempted.Status);
            failure = Assert.IsType<IpcError>(attempted.Error);
            Assert.Equal(IpcErrorCodes.ServiceUnavailable, failure.Code);
            Assert.False(failure.Retryable);
            Assert.DoesNotContain(privateDetail, failure.Message);

            var reloaded = Assert.IsType<RootExclusionsSnapshot>((await client.ReadExclusionsAsync(root.Id, stop.Token)).Value);
            Assert.Equal(root.PolicyRevision, reloaded.PolicyRevision);
            Assert.Empty(reloaded.Rules);
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
        Assert.Empty(error.ToString());
        var diagnostic = Assert.Single(ReadDiagnostics(Data), entry => WorkerDiagnosticsTests.Code(entry) == "IPC_REQUEST_FAILED"
            && entry.GetProperty("correlation_id").GetGuid() == failure.CorrelationId);
        Assert.Equal("settings_storage_failed", diagnostic.GetProperty("ipc_reason").GetString());
        Assert.DoesNotContain(privateDetail, diagnostic.GetRawText());
    }

    [WindowsFact]
    public async Task AnEnabledRegistrationOverlappingStorageOnlyAllowsConfirmedRemoval()
    {
        string selected = Directory.CreateDirectory(Data).FullName;
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            SqliteIndexRootRepository roots = new(seed);
            root = await EnrollAsync(roots, selected);
            root = await roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, [new("old.txt", false)], root.UpdatedAt);
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        using Process self = Process.GetCurrentProcess();
        Guid instance = Guid.NewGuid();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        using CancellationTokenSource stop = new(TestTimeout);
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using StartupOutput output = new(() => idle.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(Ipc: new(NameSuffix: instance)));
        OwnerSettingsClient client = new(() => new(owner, IpcEndpoint.Control, instance, self.SafeHandle, ReadFixtureCapability));
        try
        {
            await idle.Task.WaitAsync(stop.Token);
            var stored = Assert.IsType<RootExclusionsSnapshot>((await client.ReadExclusionsAsync(root.Id, stop.Token)).Value);
            Assert.Equal(OwnerSettingsStatus.StorageOverlap, (await ReplaceAsync(
                [.. stored.Rules, new() { RelativePath = "unverified.txt", Recursive = false }])).Status);
            Assert.Equal(OwnerSettingsStatus.InvalidMessage, (await ReplaceAsync([])).Status);
            var removed = Assert.IsType<ReplaceRootExclusionsResult>((await ReplaceAsync([], confirm: true)).Value);
            Assert.Empty(removed.Snapshot.Rules);
            Assert.Equal(ExclusionReconciliation.Deferred, removed.Reconciliation);
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
        Assert.Empty(error.ToString());
        using SqliteConnectionFactory reopened = await CreateMigratedAsync(Data);
        Assert.Equal(0, await ScalarAsync<long>(reopened, "SELECT count(*) FROM index_jobs;"));
        Assert.True(Assert.IsType<IndexRoot>(await new SqliteIndexRootRepository(reopened).GetByIdAsync(root.Id)).Enabled);

        Task<OwnerSettingsOutcome<ReplaceRootExclusionsResult>> ReplaceAsync(IReadOnlyList<ExclusionRule> rules, bool confirm = false) =>
            client.ReplaceExclusionsAsync(new()
            {
                RootId = root.Id,
                ExpectedPolicyRevision = root.PolicyRevision,
                Rules = rules,
                ConfirmScopeExpansion = confirm,
            }, stop.Token);
    }

    [WindowsFact]
    public async Task EditAdmittedDuringStartupReconcilesAfterTheOldScanLosesItsPolicy()
    {
        string selected = CreateDirectory("synthetic-startup-settings");
        Directory.CreateDirectory(Path.Combine(selected, "Opaque"));
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        TaskCompletionSource startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<RootReconciliationObservation> reconciled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim releaseStartup = new();
        int walks = 0;
        Guid instance = Guid.NewGuid();
        using Process self = Process.GetCurrentProcess();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            DecorateReader: inner => new ObservedReader(inner, (_, token) =>
            {
                if (Interlocked.Increment(ref walks) == 1)
                {
                    startup.SetResult();
                    Assert.True(releaseStartup.Wait(TestTimeout, token));
                }
            }),
            Reconciliation: new(Observe: observation =>
            {
                if (observation is { Event: RootReconciliationEvent.Result, Status: ScanStatus.Completed })
                {
                    reconciled.TrySetResult(observation);
                }
            }),
            Ipc: new(NameSuffix: instance)));
        OwnerSettingsClient client = new(() => new(owner, IpcEndpoint.Control, instance, self.SafeHandle, ReadFixtureCapability));
        try
        {
            await startup.Task.WaitAsync(stop.Token);
            var edit = Assert.IsType<ReplaceRootExclusionsResult>((await client.ReplaceExclusionsAsync(new()
            {
                RootId = root.Id,
                ExpectedPolicyRevision = root.PolicyRevision,
                Rules = [new() { RelativePath = "opaque", Recursive = true }],
            }, stop.Token)).Value);
            Assert.Equal(ExclusionReconciliation.Queued, edit.Reconciliation);
            releaseStartup.Set();
            var completed = await reconciled.Task.WaitAsync(stop.Token);
            Assert.Equal(edit.Snapshot.PolicyRevision, completed.PolicyRevision);
        }
        finally
        {
            releaseStartup.Set();
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
        Assert.Empty(error.ToString());
    }

    [WindowsTheory]
    [InlineData("before", false)]
    [InlineData("deadline-before", false)]
    [InlineData("cancel-after", false)]
    [InlineData("after", false)]
    [InlineData("deadline", false)]
    [InlineData("before", true)]
    [InlineData("deadline-before", true)]
    [InlineData("cancel-after", true)]
    [InlineData("after", true)]
    [InlineData("deadline", true)]
    public async Task SettingsMutationIsFencedByRevocationAndDeadlines(string checkpoint, bool exclusions)
    {
        IndexRoot? root = null;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            if (exclusions)
            {
                string selected = CreateDirectory("synthetic-exclusion-fence");
                Directory.CreateDirectory(Path.Combine(selected, "Cache"));
                root = await EnrollAsync(new(seed), selected, enabled: false);
            }
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }
        bool before = checkpoint is "before" or "deadline-before";
        int handshakes = 0;
        int reads = 0;
        TaskCompletionSource<SqliteConnectionFactory> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool deadline = checkpoint is "deadline" or "deadline-before";
        TestClock clock = new();
        PipeServerTiming timing = deadline
            ? PipeServerTiming.Default with { Control = TimeSpan.FromSeconds(3) }
            : PipeServerTiming.Default;
        Guid instance = Guid.NewGuid();
        using Process self = Process.GetCurrentProcess();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        using CancellationTokenSource stop = new(TestTimeout);
        using CancellationTokenSource request = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using StartupOutput output = new(() => idle.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { opened.SetResult(factory); return Task.CompletedTask; },
            Ipc: new(NameSuffix: instance, Timing: timing, Clock: deadline ? clock : null,
                DecorateAuthorization: inner => new FixturePipeAuthorizationReader(
                find: (profile, token) =>
                {
                    Interlocked.Increment(ref handshakes);
                    return inner.FindCredentialAsync(profile, token);
                },
                read: async (credential, token) =>
                {
                    if (Interlocked.Increment(ref reads) == (before ? 1 : 2))
                    {
                        if (before)
                        {
                            var admitted = await inner.ReadCurrentGrantsAsync(credential, token);
                            held.SetResult();
                            await release.Task.WaitAsync(token);
                            return admitted;
                        }
                        held.SetResult();
                        await release.Task.WaitAsync(token);
                    }
                    return await inner.ReadCurrentGrantsAsync(credential, token);
                }))));
        OwnerSettingsClient client = new(() => new(owner, IpcEndpoint.Control, instance, self.SafeHandle, ReadFixtureCapability));
        try
        {
            await idle.Task.WaitAsync(stop.Token);
            var pending = MutateAsync();
            await held.Task.WaitAsync(stop.Token);
            SqliteConnectionFactory factory = await opened.Task.WaitAsync(stop.Token);
            if (checkpoint == "cancel-after")
            {
                await request.CancelAsync();
            }
            else if (checkpoint is "before" or "after")
            {
                await ExecuteAsync(factory, "UPDATE mcp_clients SET credential_generation = credential_generation + 1;");
                release.TrySetResult();
            }
            else if (deadline)
            {
                clock.Advance(timing.Control);
            }
            var (status, failure) = await pending.WaitAsync(stop.Token);
            Assert.Equal(checkpoint == "before" ? OwnerSettingsStatus.Denied : OwnerSettingsStatus.OutcomeUnknown, status);
            Assert.Equal(1, Volatile.Read(ref handshakes));
            if (deadline)
            {
                IpcError timeout = Assert.IsType<IpcError>(failure);
                Assert.Equal(IpcErrorCodes.ControlTimeout, timeout.Code);
                Assert.NotEqual(Guid.Empty, timeout.CorrelationId);
                // Expire the best-effort read grace only after the client consumes the terminal reply.
                clock.Advance(timing.TerminalWrite);
            }
            release.TrySetResult();

            if (root is not null)
            {
                var reloaded = Assert.IsType<RootExclusionsSnapshot>((await client.ReadExclusionsAsync(root.Id, stop.Token)).Value);
                Assert.Equal(root.PolicyRevision + (before ? 0 : 1), reloaded.PolicyRevision);
                if (before)
                {
                    Assert.Empty(reloaded.Rules);
                }
                else
                {
                    ExclusionRule rule = Assert.Single(reloaded.Rules);
                    Assert.Equal("Cache", rule.RelativePath);
                    Assert.True(rule.Recursive);
                }
            }
            else
            {
                var reloaded = Assert.IsType<LocalSettingsSnapshot>((await client.ReadAsync(stop.Token)).Value);
                Assert.Equal(before ? 30 : 70, reloaded.IntervalMinutes);
                Assert.Equal(before, reloaded.Revision == Guid.Empty);
            }
            Assert.Equal(2, Volatile.Read(ref handshakes));
        }
        finally
        {
            release.TrySetResult();
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
        Assert.Empty(error.ToString());

        async Task<(OwnerSettingsStatus Status, IpcError? Error)> MutateAsync()
        {
            if (root is not null)
            {
                var result = await client.ReplaceExclusionsAsync(new()
                {
                    RootId = root.Id,
                    ExpectedPolicyRevision = root.PolicyRevision,
                    Rules = [new() { RelativePath = "cache", Recursive = true }],
                }, request.Token);
                return (result.Status, result.Error);
            }

            var saved = await client.SaveAsync(new() { IntervalMinutes = 70, ExpectedRevision = Guid.Empty }, request.Token);
            return (saved.Status, saved.Error);
        }
    }
}
