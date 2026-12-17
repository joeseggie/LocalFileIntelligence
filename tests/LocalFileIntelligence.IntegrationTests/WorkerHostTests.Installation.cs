using System.ComponentModel;
using System.Globalization;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using static LocalFileIntelligence.IntegrationTests.WorkerDiagnosticsTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsTheory]
    [InlineData("missing-sid")]
    [InlineData("alias")]
    [InlineData("noncanonical-sid")]
    [InlineData("relative-path")]
    [InlineData("empty-guid")]
    [InlineData("malformed-guid")]
    [InlineData("noncanonical-guid")]
    [InlineData("extra-option")]
    [InlineData("foreground-instance")]
    public async Task InstalledModeRejectsMalformedArgumentsBeforeIdentityOrStorage(string scenario)
    {
        string sid = ServiceTokenFactsFixture.OwnerSid;
        string[] args = scenario switch
        {
            "missing-sid" => ["--service", "--data-directory", Data],
            "alias" => ["--service", "--data-directory", Data, "--sid", sid],
            "noncanonical-sid" => ServiceArguments(Data, "S-1-5-21-01-2-3-1001"),
            "relative-path" => ServiceArguments("relative-data", sid),
            "empty-guid" => ServiceArguments(Data, sid, Guid.Empty.ToString("D")),
            "malformed-guid" => ServiceArguments(Data, sid, "not-a-guid"),
            "noncanonical-guid" => ServiceArguments(Data, sid, "ABCDEF00-0001-0002-0003-000000000004"),
            "extra-option" => [.. ServiceArguments(Data, sid), "--owner-sid", sid],
            "foreground-instance" => [.. ServiceArguments(Data, sid), "--ipc-instance", Guid.NewGuid().ToString("D")],
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        ServiceTokenFactsFixture facts = new() { BeforeLocalUser = _ => Assert.Fail("Identity must not run.") };
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);

        int exit = await WorkerCommand.RunServiceAsync(args, output, error, CancellationToken.None,
            new(Installed: new(IsServiceContext: () => true, IdentityReader: facts)));

        Assert.Equal(2, exit);
        Assert.Contains("USAGE_ERROR", error.ToString());
        Assert.Empty(output.ToString());
        Assert.False(Directory.Exists(Data));
    }

    [WindowsFact]
    public async Task ScmLocalSystemReachesInstalledGateAndPublishesOneRedactedRejection()
    {
        ServiceTokenFactsFixture facts = new();
        facts.Token = facts.Token with { UserSid = "S-1-5-18" };

        var result = await RunInstallationAttemptAsync(Data, ServiceTokenFactsFixture.OwnerSid, new(IdentityReader: facts));

        Assert.Equal(4, result.Exit);
        Assert.Equal(50, result.ServiceStatus);
        Assert.Equal("HOST_ACCOUNT_UNSUPPORTED", result.Event[1]);
        Assert.Contains("HOST_ACCOUNT_UNSUPPORTED", result.Error);
        Assert.DoesNotContain(ServiceTokenFactsFixture.OwnerSid, result.Error);
        Assert.DoesNotContain(Data, result.Error);
        Assert.False(Directory.Exists(Data));
    }

    [WindowsFact]
    public async Task UnexpectedIdentityFailurePublishesFailureStatusAndNoPrivateDetails()
    {
        const string detail = "synthetic private reader detail";
        ServiceTokenFactsFixture facts = new() { BeforeLocalUser = _ => throw new NotSupportedException(detail) };

        var result = await RunInstallationAttemptAsync(Data, ServiceTokenFactsFixture.OwnerSid, new(IdentityReader: facts));

        Assert.Equal(8, result.Exit);
        Assert.Equal(1359, result.ServiceStatusAtResult);
        Assert.Equal(1359, result.ServiceStatus);
        Assert.Equal("HOST_WORKER_FAILED", result.Event[1]);
        Assert.Contains(result.HostFailures, payload => Equals("HOST_WORKER_FAILED", payload[1]));
        Assert.All(result.HostFailures.Prepend(result.Event), payload =>
            Assert.DoesNotContain(payload.OfType<string>(), field => field.Contains(detail, StringComparison.Ordinal)));
        Assert.Contains("HOST_WORKER_FAILED", result.Error);
        Assert.DoesNotContain(detail, result.Error);
        Assert.False(Directory.Exists(Data));
    }

    [WindowsFact]
    public async Task PermanentInstalledStartupSetsScmStatusWhenOwnerDoesNotMatch()
    {
        int serviceStatus = 0;
        ServiceTokenFactsFixture facts = new();
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);

        int exit = await WorkerCommand.RunServiceAsync(ServiceArguments(Data, ServiceTokenFactsFixture.DomainSid + "-1002"),
            output, error, CancellationToken.None, new(ExpectedUserSid: UnexpectedForegroundIdentity,
                Installed: new(IsServiceContext: () => true, IdentityReader: facts, SetServiceExitCode: code => serviceStatus = code)))
            .WaitAsync(TestTimeout);

        Assert.Equal(4, exit);
        Assert.Equal(5, serviceStatus);
        Assert.Empty(output.ToString());
        Assert.Contains("HOST_OWNER_MISMATCH", error.ToString());
        Assert.False(Directory.Exists(Data));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermanentInstalledStartupTreatsIdentityCancellationAsCooperativeStop(bool duringRetry)
    {
        using CancellationTokenSource stop = new();
        ServiceTokenFactsFixture facts = new()
        {
            BeforeLocalUser = _ =>
            {
                stop.Cancel();
                if (duringRetry)
                {
                    throw new Win32Exception(1722);
                }
            },
        };
        int serviceStatus = 0;
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);

        int exit = await WorkerCommand.RunServiceAsync(ServiceArguments(Data, ServiceTokenFactsFixture.OwnerSid),
            output, error, stop.Token, new(ExpectedUserSid: UnexpectedForegroundIdentity,
                Installed: new(IsServiceContext: () => true, IdentityReader: facts, SetServiceExitCode: code => serviceStatus = code)))
            .WaitAsync(TestTimeout);

        Assert.Equal(0, exit);
        Assert.Equal(0, serviceStatus);
        Assert.DoesNotContain("HOST_WORKER_FAILED", error.ToString());
        Assert.False(Directory.Exists(Data));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermanentInstalledStartupRejectsUnrequestedIdentityCancellation(bool foreignToken)
    {
        ServiceTokenFactsFixture facts = new()
        {
            BeforeLocalUser = token => throw new OperationCanceledException(
                foreignToken ? new CancellationToken(canceled: true) : token),
        };
        int serviceStatus = 0;
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);

        int exit = await WorkerCommand.RunServiceAsync(ServiceArguments(Data, ServiceTokenFactsFixture.OwnerSid),
            output, error, CancellationToken.None, new(ExpectedUserSid: UnexpectedForegroundIdentity,
                Installed: new(IsServiceContext: () => true, IdentityReader: facts, SetServiceExitCode: code => serviceStatus = code)))
            .WaitAsync(TestTimeout);

        Assert.Equal(8, exit);
        Assert.Equal(1359, serviceStatus);
        Assert.Contains("HOST_WORKER_FAILED", error.ToString());
        Assert.False(Directory.Exists(Data));
    }

    [WindowsFact]
    public async Task InstalledWorkerScansSelectedRootAndAllowsPreflightAfterCooperativeStop()
    {
        using InstalledStorageFixture fixture = new();
        string selected = fixture.CreateFolder("selected");
        await File.WriteAllTextAsync(Path.Combine(selected, "synthetic.txt"), "synthetic contents");
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(fixture.Data))
        {
            root = await EnrollAsync(new(seed), selected);
        }

        await WithInstalledIdleWorkerAsync(fixture, async (health, _, _) =>
        {
            JsonElement startup = Assert.Single(ReadDiagnostics(fixture.Data), record => Code(record) == "WORKER_STARTUP_PASS");
            Assert.Equal(1, startup.GetProperty("scanned_roots").GetInt32());
            IndexStatusResult.Success status = await ReadHealthAsync(health);
            Assert.Equal(new ServiceLifecycle(ServicePhase.Idle), status.Lifecycle);
            RootIndexHealth indexed = Assert.Single(status.Roots);
            Assert.Equal(root.Id, indexed.Index.RootId);
            ScanRunSnapshot scan = Assert.IsType<ScanRunSnapshot>(indexed.Index.LatestScan);
            Assert.Equal(ScanStatus.Completed, scan.Status);
            Assert.Equal(1L, scan.Progress.FilesProcessed);
        });

        int creates = 0;
        var preflight = await RunInstallationAttemptAsync(fixture.Data, ServiceTokenFactsFixture.OwnerSid, SimulatedOwner(fixture),
            ipc: new(Transport: new(Creating: (_, _) => Interlocked.Increment(ref creates))));
        Assert.Equal(0, preflight.Exit);
        Assert.Equal(0, preflight.ServiceStatus);
        Assert.Equal("INSTALL_VALIDATION_PASSED", preflight.Event[1]);
        Assert.Equal(1, preflight.Event[4]);
        Assert.Equal(0, Volatile.Read(ref creates));
        AssertNoIpcDiagnostics(fixture.Data);
    }

    [WindowsFact]
    public async Task InstalledWorkerRejectsStatusReadAfterAclDriftWithoutStopping()
    {
        using InstalledStorageFixture fixture = new();
        var preflight = await RunInstallationAttemptAsync(fixture.Data, ServiceTokenFactsFixture.OwnerSid, SimulatedOwner(fixture));
        Assert.Equal(0, preflight.Exit);
        Assert.Equal("INSTALL_VALIDATION_PASSED", preflight.Event[1]);
        Assert.False(File.Exists(fixture.InData("index.db")));

        await WithInstalledIdleWorkerAsync(fixture, async (health, refresh, failed) =>
        {
            await ReadHealthAsync(health);
            try
            {
                fixture.AddDirectoryRule(new(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                    FileSystemRights.ReadPermissions, AccessControlType.Allow));
                IndexStatusResult.Failure denied = Assert.IsType<IndexStatusResult.Failure>(
                    await health.GetIndexStatusAsync().WaitAsync(TestTimeout));
                Assert.Equal(IndexStatusErrors.ReadFailed, denied.Code);
                Assert.Equal(new ServiceLifecycle(ServicePhase.Idle), denied.Lifecycle);
                refresh();
                RootWatchObservation snapshotFailure = await failed.WaitAsync(TestTimeout);
                Assert.Null(snapshotFailure.RootId);
            }
            finally
            {
                fixture.SetPrivateDirectoryAcl(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
            }

            await ReadHealthAsync(health);
        });
    }

    [WindowsFact]
    public async Task InstalledWorkerPreservesUnfinishedScanWhenAclDriftsDuringPersistence()
    {
        using InstalledStorageFixture fixture = new();
        string selected = fixture.CreateFolder("selected");
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(fixture.Data))
        {
            root = await EnrollAsync(new(seed), selected);
        }

        bool drifted = false;
        try
        {
            await WithInstalledIdleWorkerAsync(fixture, async (health, refresh, failed) =>
            {
                Assert.True(drifted);
                Assert.Equal(new ServiceLifecycle(ServicePhase.Idle), health.GetLifecycle());
                refresh();
                Assert.Null((await failed.WaitAsync(TestTimeout)).RootId);
            }, inner => new AclDriftingEnrolledTreeReader(inner, () =>
            {
                fixture.AddDirectoryRule(new(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                    FileSystemRights.ReadPermissions, AccessControlType.Allow));
                drifted = true;
            }));
        }
        finally
        {
            fixture.SetPrivateDirectoryAcl(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        }

        using SqliteConnectionFactory reopened = await SqliteConnectionFactory.CreateAsync(fixture.Data);
        Assert.Equal(ScanStatus.Running, (await new SqliteScanRunRepository(reopened).GetLatestAsync(root.Id))?.Status);
    }

    [WindowsFact]
    public async Task UnsafeInstalledAclBlocksPreflightWithAccessDeniedStatus()
    {
        using InstalledStorageFixture fixture = new();
        fixture.SetPrivateDirectoryAcl(InheritanceFlags.None);

        var result = await RunInstallationAttemptAsync(fixture.Data, ServiceTokenFactsFixture.OwnerSid, SimulatedOwner(fixture));

        Assert.Equal(3, result.Exit);
        Assert.Equal(5, result.ServiceStatus);
        Assert.Equal("DATA_ACL_UNSAFE", result.Event[1]);
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Data));
    }

    [WindowsFact]
    public async Task PreflightWarnsForRootFindingsWithoutScanningOrChangingRegistrations()
    {
        using InstalledStorageFixture fixture = new();
        IndexRoot missing, replaced, unsafeRoot, denied, slow, accessible;
        IReadOnlyList<IndexRoot> before;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(fixture.Data))
        {
            SqliteIndexRootRepository roots = new(seed);
            missing = await EnrollAsync(roots, fixture.CreateFolder("missing"));
            replaced = await EnrollAsync(roots, fixture.CreateFolder("replaced"));
            unsafeRoot = await EnrollAsync(roots, fixture.CreateFolder("unsafe"));
            denied = await EnrollAsync(roots, fixture.CreateFolder("denied"));
            slow = await EnrollAsync(roots, fixture.CreateFolder("slow"));
            accessible = await EnrollAsync(roots, fixture.CreateFolder("accessible"));
            await roots.UpdateStateAsync(accessible.Id, true, IndexRootStatus.AccessDenied, DateTimeOffset.UtcNow);
            _ = await EnrollAsync(roots, fixture.Data);
            _ = await EnrollAsync(roots, fixture.CreateFolder("disabled"), enabled: false);
            IndexRoot paused = await EnrollAsync(roots, fixture.CreateFolder("paused"));
            await roots.UpdateStateAsync(paused.Id, true, IndexRootStatus.Paused, DateTimeOffset.UtcNow);
            before = await roots.ListAsync();
        }

        Directory.Delete(missing.Path);
        Directory.Move(replaced.Path, replaced.Path + "-old");
        Directory.CreateDirectory(replaced.Path);
        Directory.Delete(unsafeRoot.Path);
        fixture.CreateFolder("junction-target");
        WindowsEnrolledTreeReaderTests.CreateFixtureJunction(fixture.Profile, "unsafe", "junction-target");
        Action restore = WindowsEnrolledTreeReaderTests.DenyList(denied.Path);
        List<long> probed = [];
        try
        {
            var result = await RunInstallationAttemptAsync(fixture.Data, ServiceTokenFactsFixture.OwnerSid,
                SimulatedOwner(fixture) with
                {
                    RootBudget = TimeSpan.FromMilliseconds(500),
                    ProbeRoot = (root, token) =>
                    {
                        probed.Add(root.Id);
                        if (root.Id == slow.Id)
                        {
                            Assert.True(token.WaitHandle.WaitOne(TestTimeout));
                            token.ThrowIfCancellationRequested();
                        }

                        return WindowsRootDirectoryVerifier.ProbeRegisteredAccess(root, token);
                    },
                },
                afterResult: async () => Assert.Equal(before, await fixture.ReadSelectionAsync()));

            Assert.Equal(0, result.Exit);
            Assert.Equal(0, result.ServiceStatus);
            Assert.Empty(result.Error);
            Assert.Equal(new object?[]
            {
                result.Attempt, "INSTALL_VALIDATION_PASSED_WITH_WARNINGS", "INSTALL_ROOT_UNAVAILABLE", missing.Id,
                1, 1, 1, 1, 1, 1, 1, 2,
            }, result.Event);
            Assert.Equal(new[] { missing.Id, replaced.Id, unsafeRoot.Id, denied.Id, slow.Id, accessible.Id }, probed);
            Assert.Empty(Directory.GetFiles(fixture.Data, "worker-diagnostics-*.jsonl"));

            using WorkerStorageOwner next = await fixture.OpenWorkerAsync();
            Assert.Equal(before, await new SqliteIndexRootRepository(next.Factory).ListAsync());
            Assert.Equal(0L, await ScalarAsync<long>(next.Factory, "SELECT count(*) FROM scan_runs;"));
            Assert.Equal(0L, await ScalarAsync<long>(next.Factory, "SELECT count(*) FROM file_entries;"));
        }
        finally
        {
            restore();
            Directory.Delete(unsafeRoot.Path);
        }
    }

    [WindowsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RootAccessSecurityErrorIsAWarningButUnclassifiedFaultFailsPreflight(bool accessIssue)
    {
        using InstalledStorageFixture fixture = new();
        IndexRoot blocked;
        using (WorkerStorageOwner seed = await fixture.OpenWorkerAsync())
        {
            await SqliteMigrationRunner.ApplyAsync(seed.Factory);
            SqliteIndexRootRepository roots = new(seed.Factory);
            _ = await EnrollAsync(roots, fixture.CreateFolder("checked"));
            blocked = await EnrollAsync(roots, fixture.CreateFolder("blocked"));
            _ = await EnrollAsync(roots, fixture.CreateFolder("sibling"));
        }

        var result = await RunInstallationAttemptAsync(fixture.Data, ServiceTokenFactsFixture.OwnerSid,
            SimulatedOwner(fixture) with
            {
                ProbeRoot = (root, token) =>
                {
                    if (root.Id != blocked.Id)
                    {
                        return WindowsRootDirectoryVerifier.ProbeRegisteredAccess(root, token);
                    }

                    if (accessIssue)
                    {
                        throw new SecurityException();
                    }

                    throw new NotSupportedException();
                },
            },
            afterResult: async () => Assert.Equal(3, (await fixture.ReadSelectionAsync()).Count));

        Assert.Equal(accessIssue ? 0 : 8, result.Exit);
        Assert.Equal(accessIssue ? 0 : 1359, result.ServiceStatusAtResult);
        Assert.Equal(result.ServiceStatusAtResult, result.ServiceStatus);
        Assert.Equal(new object?[]
        {
            result.Attempt, accessIssue ? "INSTALL_VALIDATION_PASSED_WITH_WARNINGS" : "HOST_WORKER_FAILED",
            accessIssue ? "INSTALL_ROOT_UNSAFE" : string.Empty, accessIssue ? blocked.Id : 0L,
            accessIssue ? 2 : 1, 0, 0, 0, accessIssue ? 1 : 0, 0, 0, 0,
        }, result.Event);

        using WorkerStorageOwner next = await fixture.OpenWorkerAsync();
        Assert.Equal(0L, await ScalarAsync<long>(next.Factory, "SELECT count(*) FROM scan_runs;"));
    }

    [WindowsFact]
    public async Task StoppingDuringValidationCannotPublishAPass()
    {
        using CancellationTokenSource stop = new();
        ServiceTokenFactsFixture facts = new() { BeforeLocalUser = _ => stop.Cancel() };

        var result = await RunInstallationAttemptAsync(Data, ServiceTokenFactsFixture.OwnerSid, new(IdentityReader: facts), stop.Token);

        Assert.Equal(1223, result.ServiceStatus);
        Assert.Equal("INSTALL_VALIDATION_CANCELLED", result.Event[1]);
        Assert.False(Directory.Exists(Data));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateIdentityRejectionKeepsItsReasonInsteadOfTimeoutOrCancellation(bool stopRequested)
    {
        using CancellationTokenSource stop = new();
        ServiceTokenFactsFixture facts = new()
        {
            Unlinked = false,
            BeforeLocalUser = token =>
            {
                if (stopRequested)
                {
                    stop.Cancel();
                }

                Assert.True(token.WaitHandle.WaitOne(TestTimeout));
            },
        };

        var result = await RunInstallationAttemptAsync(Data, ServiceTokenFactsFixture.OwnerSid,
            new(IdentityReader: facts, ValidationBudget: stopRequested ? null : TimeSpan.FromSeconds(1)), stop.Token);

        Assert.Equal(4, result.Exit);
        Assert.Equal(50, result.ServiceStatusAtResult);
        Assert.Equal("HOST_ACCOUNT_UNSUPPORTED", result.Event[1]);
        Assert.False(Directory.Exists(Data));
    }

    [WindowsFact]
    public async Task InstalledMigrationFailureRequestsSchemaExitStatusBeforeBindingPipes()
    {
        using InstalledStorageFixture fixture = new();
        using (WorkerStorageOwner seed = await fixture.OpenWorkerAsync())
        {
            await ExecuteAsync(seed.Factory, "CREATE TABLE synthetic_unmigrated_table(value TEXT);");
        }

        Guid instance = Guid.NewGuid();
        List<int> statuses = [];
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        using CancellationTokenSource test = new(TestTimeout);
        int exit = await WorkerCommand.RunServiceAsync(ServiceArguments(fixture.Data, ServiceTokenFactsFixture.OwnerSid),
            output, error, test.Token, new(ExpectedUserSid: UnexpectedForegroundIdentity, Installed: SimulatedOwner(fixture) with
            {
                IsServiceContext = () => true,
                SetServiceExitCode = statuses.Add,
            }, Ipc: new(NameSuffix: instance, Transport: new(Bound: _ => Assert.Fail("Migration must finish before the pipes bind.")))))
            .WaitAsync(test.Token);

        Assert.Equal(7, exit);
        Assert.Equal(13, Assert.Single(statuses));
        Assert.StartsWith("MIGRATION_FAILED:", Assert.Single(Lines(error.ToString())), StringComparison.Ordinal);
        AssertRedacted(error.ToString(), "synthetic_unmigrated_table");
        Assert.Empty(output.ToString());
        await AssertNoPipePairAsync(PipeNames.For(fixture.User.Value, instance));
    }

    [WindowsFact]
    public async Task OverallBudgetWinsOverRootTimeoutAndReleasesLease()
    {
        using InstalledStorageFixture fixture = new();
        using (WorkerStorageOwner seed = await fixture.OpenWorkerAsync())
        {
            await SqliteMigrationRunner.ApplyAsync(seed.Factory);
            _ = await EnrollAsync(new(seed.Factory), fixture.CreateFolder("selected"));
        }

        var result = await RunInstallationAttemptAsync(fixture.Data, ServiceTokenFactsFixture.OwnerSid,
            SimulatedOwner(fixture) with
            {
                ValidationBudget = TimeSpan.FromMilliseconds(500),
                RootBudget = TimeSpan.FromSeconds(10),
                ProbeRoot = (_, token) =>
                {
                    Assert.True(token.WaitHandle.WaitOne(TestTimeout));
                    token.ThrowIfCancellationRequested();
                    return null;
                },
            },
            afterResult: async () => Assert.Single(await fixture.ReadSelectionAsync()));

        Assert.Equal(1460, result.ServiceStatus);
        Assert.Equal("INSTALL_VALIDATION_TIMEOUT", result.Event[1]);
        Assert.Equal(0, result.Event[9]);
    }

    [WindowsFact]
    public async Task PassingAttemptWithoutInstallerStopEndsWithTimeoutStatus()
    {
        using InstalledStorageFixture fixture = new();

        var result = await RunInstallationAttemptAsync(fixture.Data, ServiceTokenFactsFixture.OwnerSid,
            SimulatedOwner(fixture) with { ResultHold = TimeSpan.Zero }, requestStop: false);

        Assert.Equal(9, result.Exit);
        Assert.Equal(0, result.ServiceStatusAtResult);
        Assert.Equal(1460, result.ServiceStatus);
        Assert.Equal("INSTALL_VALIDATION_PASSED", result.Event[1]);
        Assert.False(File.Exists(fixture.InData("index.db")));
    }

    private static async Task WithInstalledIdleWorkerAsync(
        InstalledStorageFixture fixture,
        Func<IServiceHealthQueries, Action, Task<RootWatchObservation>, Task> inspect,
        Func<IEnrolledTreeReader, IEnrolledTreeReader>? decorateReader = null)
    {
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Action> refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<RootWatchObservation> failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IServiceHealthQueries? queries = null;
        List<int> serviceStatuses = [];
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(() => idle.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = WorkerCommand.RunServiceAsync(ServiceArguments(fixture.Data, ServiceTokenFactsFixture.OwnerSid),
            output, error, stop.Token, new(ExpectedUserSid: UnexpectedForegroundIdentity, CaptureHealthQueries: value => queries = value,
                DecorateReader: decorateReader,
                Diagnostics: new(Budget: TestTimeout), Watching: new(CaptureRefresh: refresh.SetResult, Observe: observation =>
                {
                    if (observation.Event == RootWatchEvent.SnapshotFailed)
                    {
                        failed.TrySetResult(observation);
                    }
                }), Installed: SimulatedOwner(fixture) with
                {
                    IsServiceContext = () => true,
                    SetServiceExitCode = serviceStatuses.Add,
                }));

        IServiceHealthQueries health;
        try
        {
            await Task.WhenAny(idle.Task, host).WaitAsync(TestTimeout);
            Assert.True(idle.Task.IsCompleted, $"Missing startup pass. {error}");
            health = Assert.IsAssignableFrom<IServiceHealthQueries>(queries);
            await inspect(health, await refresh.Task.WaitAsync(TestTimeout), failed.Task);
            Assert.False(host.IsCompleted);
        }
        finally
        {
            stop.Cancel();
            await host.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await host);
        Assert.DoesNotContain(serviceStatuses, status => status != 0);
        Assert.Empty(error.ToString());
        Assert.Equal(new ServiceLifecycle(ServicePhase.Stopped), health.GetLifecycle());
    }

    private sealed class AclDriftingEnrolledTreeReader(IEnrolledTreeReader inner, Action driftAcl) : IEnrolledTreeReader
    {
        public IEnrolledTreeCursor Open(
            IndexRoot root,
            RootExclusionSnapshot exclusions,
            int maximumDepth,
            RootEnumerationMode mode = RootEnumerationMode.Discovery)
        {
            driftAcl();
            return inner.Open(root, exclusions, maximumDepth, mode);
        }
    }

    private static async Task<(int Exit, int ServiceStatus, int ServiceStatusAtResult, Guid Attempt, object?[] Event,
        string Error, IReadOnlyList<object?[]> HostFailures)>
        RunInstallationAttemptAsync(
        string data, string sid, InstalledWorkerHooks hooks, CancellationToken cancellationToken = default,
        Func<Task>? afterResult = null, bool requestStop = true, WorkerPipeHooks? ipc = null)
    {
        Guid attempt = Guid.NewGuid();
        Guid workerId = Guid.Empty;
        TaskCompletionSource published = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<object?[]> events = [];
        List<object?[]> hostFailures = [];
        List<object?> providerErrors = [];
        int serviceStatus = -1;
        int serviceStatusAtResult = -1;
        using DiagnosticListener listener = new();
        listener.EventWritten += (_, message) =>
        {
            if (message.Payload is not { Count: > 0 } payload)
            {
                return;
            }

            if (message.EventId == 4 && Equals(attempt, payload[0]))
            {
                serviceStatusAtResult = serviceStatus;
                events.Add(payload.ToArray());
                published.TrySetResult();
            }
            else if (message.EventId == 3 && Equals(workerId, payload[0]))
            {
                hostFailures.Add(payload.ToArray());
            }
            else if (message.EventId == 0)
            {
                providerErrors.Add(payload[0]);
            }
        };
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> run = WorkerCommand.RunServiceAsync(ServiceArguments(data, sid, attempt.ToString("D")), output, error, stop.Token,
            new(ExpectedUserSid: UnexpectedForegroundIdentity, BeforeMigration: (_, _) => throw new InvalidOperationException("No migration."),
                DecorateReader: _ => throw new InvalidOperationException("No scans."),
                Diagnostics: new(CaptureFallback: fallback => workerId = fallback.WorkerId),
                Installed: hooks with { IsServiceContext = () => true, SetServiceExitCode = code => serviceStatus = code }, Ipc: ipc));

        try
        {
            await Task.WhenAny(published.Task, run).WaitAsync(TestTimeout);
            Assert.True(published.Task.IsCompleted, $"Missing installation result. {error} {string.Join("; ", providerErrors)}");
            if (afterResult is not null)
            {
                await afterResult();
            }
        }
        finally
        {
            if (requestStop)
            {
                stop.Cancel();
            }
        }

        int exit = await run.WaitAsync(TestTimeout);
        Assert.Empty(output.ToString());
        return (exit, serviceStatus, serviceStatusAtResult, attempt, Assert.Single(events), error.ToString(), hostFailures);
    }

    private static string[] ServiceArguments(string data, string ownerSid, string? attempt = null)
    {
        string[] args = ["--service", "--data-directory", data, "--owner-sid", ownerSid];
        return attempt is null ? args : [.. args, "--validate-installation", attempt];
    }

    private static InstalledWorkerHooks SimulatedOwner(InstalledStorageFixture fixture) =>
        new(IdentityReader: new ServiceTokenFactsFixture { LocalAppData = fixture.Profile }, StorageFixtureSid: fixture.User.Value);

    private static string? UnexpectedForegroundIdentity() =>
        throw new InvalidOperationException("Installed mode must not check the foreground identity.");
}
