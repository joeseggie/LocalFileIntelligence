using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Principal;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService.Ipc;
using static LocalFileIntelligence.IntegrationTests.NamedPipeAuthorizationTests;
using static LocalFileIntelligence.IntegrationTests.NamedPipeEndpointTests;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;

namespace LocalFileIntelligence.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class NamedPipeIdentityVmTests
{
    private const string DirectoryVariable = "LFI_IPC_VM_FIXTURE_DIR";
    private const string RoleVariable = "LFI_IPC_VM_ROLE";
    private const string RemoteControlPrefix = "LocalFileIntelligence.ipc-vm-control.";
    private static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(15);

    [ApprovedVmFact("host")]
    public async Task OwnerHostsTheSyntheticPipePair()
    {
        DirectoryInfo directory = FixtureDirectory();
        Assert.Empty(directory.EnumerateFileSystemInfos());
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        Assert.True(Assert.IsType<SecurityIdentifier>(identity.User).IsAccountSid());
        Assert.False(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator));
        using Process self = Process.GetCurrentProcess();
        using CancellationTokenSource window = new(TimeSpan.FromMinutes(8));
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(Path.Combine(directory.FullName, "store"),
            cancellationToken: window.Token);
        await SqliteMigrationRunner.ApplyAsync(factory, cancellationToken: window.Token);
        await SeedCredentialAsync(factory, IpcEndpoint.Query, window.Token);
        await SeedCredentialAsync(factory, IpcEndpoint.Control, window.Token);
        SqliteIpcAuthorizationReader store = new(factory);
        FixturePipeAuthorizationReader counting = new(store.FindCredentialAsync, store.ReadCurrentGrantsAsync);
        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int controlCalls = 0;
        await using Fixture fixture = new(new(
            Query: static (_, _, _) => ValueTask.FromResult(QueryResult()),
            Control: (_, _, _) =>
            {
                Interlocked.Increment(ref controlCalls);
                return ValueTask.FromResult<PipeReply>(
                    new PipeReply.Result<ListManagedRootsResult>(new() { Roots = [], NextAfterRootId = null }));
            }), hooks: new(Bound: bound.SetResult), reader: counting);
        await bound.Task.WaitAsync(window.Token);

        SecurityIdentifier owner = new(fixture.OwnerSid);
        await using (NamedPipeClient query = new(owner, IpcEndpoint.Query, fixture.Instance, self.SafeHandle, ReadSyntheticCapability))
        await using (NamedPipeClient control = new(owner, IpcEndpoint.Control, fixture.Instance, self.SafeHandle, ReadSyntheticCapability))
        {
            await Task.WhenAll(query.ConnectAsync(window.Token), control.ConnectAsync(window.Token));
            Assert.NotNull((await query.OpenQuerySessionAsync(window.Token)).Result);
            Assert.NotNull((await control.OpenControlSessionAsync(window.Token)).Result);
        }

        foreach (IpcEndpoint endpoint in new[] { IpcEndpoint.Query, IpcEndpoint.Control })
        {
            using NamedPipeClientStream wrong = await fixture.ConnectAsync(endpoint, window.Token);
            bool query = endpoint == IpcEndpoint.Query;
            Guid id = await SendAsync(wrong, query ? QueryOperations.OpenSession : ControlOperations.OpenSession,
                Handshake(query ? IpcEndpoint.Control : IpcEndpoint.Query), window.Token);
            await AssertRejectionAsync(wrong, endpoint, id, IpcErrorCodes.AccessDenied, false, window.Token);
        }

        using (NamedPipeClientStream query = await fixture.ConnectAsync(IpcEndpoint.Query, window.Token))
        {
            await OpenAsync(query, IpcEndpoint.Query, window.Token);
            Guid wrong = await SendAsync(query, ControlOperations.ListManagedRoots, new ListManagedRootsRequest(), window.Token);
            await AssertRejectionAsync(query, IpcEndpoint.Query, wrong, IpcErrorCodes.UnknownOperation, false, window.Token);
        }

        Assert.Equal(0, Volatile.Read(ref controlCalls));
        int findsBeforeProbes = counting.Finds;
        int grantReadsBeforeProbes = counting.Reads;
        Guid inertInstance = Guid.NewGuid();
        using NamedPipeServerStream inert = CreateInertPipe(owner, owner.Value, inertInstance);
        Task inertConnection = inert.WaitForConnectionAsync(window.Token);
        await using (StreamWriter ready = new(new FileStream(Path.Combine(directory.FullName, "ready.txt"), FileMode.CreateNew)))
        {
            await ready.WriteLineAsync(owner.Value);
            await ready.WriteLineAsync(fixture.Instance.ToString("D"));
            await ready.WriteLineAsync(inertInstance.ToString("D"));
            await ready.WriteLineAsync(self.SessionId.ToString(CultureInfo.InvariantCulture));
        }

        await inertConnection;
        await AssertClosedAsync(inert, window.Token);
        HashSet<IpcEndpoint> rejected = [];
        while (rejected.Count < 2)
        {
            PipeObservation observation = await fixture.NextAsync(window.Token);
            if (observation is { Reason: PipeReason.PeerRejected, Endpoint: { } endpoint })
            {
                Assert.True(rejected.Add(endpoint));
            }
        }

        // Only the second same-owner session may read a credential; SYSTEM must be rejected first.
        Assert.Equal(findsBeforeProbes + 1, counting.Finds);
        Assert.Equal(grantReadsBeforeProbes, counting.Reads);
    }

    [ApprovedVmFact("other-session")]
    public async Task SameOwnerInASeparateSignInSessionIsAdmitted()
    {
        (SecurityIdentifier owner, Guid instance) = Route();
        Assert.Equal(owner.Value, WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        using Process self = Process.GetCurrentProcess();
        Assert.NotEqual(int.Parse(Required("LFI_IPC_VM_HOST_SESSION"), CultureInfo.InvariantCulture), self.SessionId);
        using CancellationTokenSource limit = new(ProbeBudget);
        using NamedPipeClientStream client = NewClient(PipeNames.For(owner.Value, instance), IpcEndpoint.Query);
        await client.ConnectAsync(limit.Token);
        await OpenAsync(client, IpcEndpoint.Query, limit.Token);
    }

    [ApprovedVmFact("unrelated")]
    public async Task UnrelatedStandardUserIsDeniedAtThePipe()
    {
        (SecurityIdentifier owner, Guid instance) = Route();
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        Assert.False(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator));
        Assert.NotEqual(owner, identity.User);
        Assert.False(identity.IsSystem);
        using CancellationTokenSource limit = new(ProbeBudget);
        await AssertConnectDeniedAsync(".", PipeNames.For(owner.Value, instance), limit.Token);
    }

    [ApprovedVmFact("system")]
    public async Task SystemCanConnectButCannotOpenASession()
    {
        (SecurityIdentifier owner, Guid instance) = Route();
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        Assert.True(identity.IsSystem);
        using CancellationTokenSource limit = new(ProbeBudget);
        PipeNames names = PipeNames.For(owner.Value, instance);
        foreach (IpcEndpoint endpoint in new[] { IpcEndpoint.Query, IpcEndpoint.Control })
        {
            bool query = endpoint == IpcEndpoint.Query;
            using NamedPipeClientStream pipe = new(".", query ? names.Query : names.Control,
                PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification, HandleInheritability.None);
            await pipe.ConnectAsync(limit.Token);
            Guid id = await SendAsync(pipe, query ? QueryOperations.OpenSession : ControlOperations.OpenSession,
                Handshake(endpoint), limit.Token);
            await AssertRejectionAsync(pipe, endpoint, id, IpcErrorCodes.AccessDenied, false, limit.Token);
        }
    }

    [ApprovedVmFact("remote")]
    public async Task RemoteConnectionIsDeniedWithoutSendingAFrame()
    {
        (SecurityIdentifier owner, Guid instance) = Route();
        string server = Required("LFI_IPC_VM_SERVER");
        Assert.True(Uri.CheckHostName(server) is UriHostNameType.Dns or UriHostNameType.IPv4);
        Assert.False(string.Equals(server, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(server, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(server, out IPAddress? address) && IPAddress.IsLoopback(address));
        string controlName = Required("LFI_IPC_VM_REMOTE_CONTROL");
        Assert.StartsWith(RemoteControlPrefix, controlName, StringComparison.Ordinal);
        Assert.True(Guid.TryParseExact(controlName[RemoteControlPrefix.Length..], "N", out Guid controlId));
        Assert.NotEqual(Guid.Empty, controlId);

        using CancellationTokenSource limit = new(ProbeBudget);
        using (NamedPipeClientStream control = CreateIdentityProbe(server, controlName))
        {
            await control.ConnectAsync(limit.Token);
        }

        await AssertConnectDeniedAsync(server, PipeNames.For(owner.Value, instance), limit.Token);
    }

    [ApprovedVmFact("different-owner")]
    public async Task InertPipeWithDifferentDescriptorOwnerReceivesNothing()
    {
        _ = FixtureDirectory();
        SecurityIdentifier expected = Owner();
        string actual = WindowsServiceTokenFactsReader.ReadPrimaryUserSid();
        Assert.NotEqual(expected.Value, actual);
        using CancellationTokenSource limit = new(ProbeBudget);
        Guid instance = Guid.NewGuid();
        using NamedPipeServerStream inert = CreateInertPipe(expected, actual, instance);
        Task listening = inert.WaitForConnectionAsync(limit.Token);
        await AssertUnverifiedAsync(expected, instance, limit.Token);
        await listening;
        await AssertClosedAsync(inert, limit.Token);
    }

    [ApprovedVmFact("different-process")]
    public async Task InertPipeWithCorrectAclButWrongProcessReceivesNothing()
    {
        (SecurityIdentifier owner, Guid instance) = Route();
        Assert.Equal(owner.Value, WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        using CancellationTokenSource limit = new(ProbeBudget);
        await AssertUnverifiedAsync(owner, instance, limit.Token);
    }

    [ApprovedVmFact("installed")]
    public async Task InstalledScmIdentityCanBeVerifiedWithoutSendingACredential()
    {
        _ = FixtureDirectory();
        SecurityIdentifier owner = Owner();
        Assert.Equal(owner.Value, WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        using CancellationTokenSource limit = new(ProbeBudget);
        int reads = 0;
        await using NamedPipeClient client = NamedPipeClient.CreateInstalledQuery(owner, _ =>
        {
            reads++;
            throw new InvalidOperationException("No credential is supplied for this probe.");
        });
        await client.ConnectAsync(limit.Token);
        Assert.Equal(0, reads);
        IpcClientException stopped = await Assert.ThrowsAsync<IpcClientException>(() => client.OpenQuerySessionAsync(limit.Token));
        Assert.Equal(IpcClientFailureKind.CapabilityUnavailable, stopped.Kind);
        Assert.Equal(1, reads);
    }

    private static NamedPipeServerStream CreateInertPipe(SecurityIdentifier routeOwner, string descriptorOwner, Guid instance) =>
        WindowsPipeHandles.Create(@"\\.\pipe\" + PipeNames.For(routeOwner.Value, instance).Query,
            PipeCreateArguments.For(1, first: true), WindowsPipeHandles.SecurityDescriptor(descriptorOwner));

    private static NamedPipeClientStream CreateIdentityProbe(string server, string name) =>
        new(server, name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);

    private static async Task AssertConnectDeniedAsync(string server, PipeNames names, CancellationToken token)
    {
        foreach (string name in new[] { names.Query, names.Control })
        {
            using NamedPipeClientStream pipe = CreateIdentityProbe(server, name);
            Exception failure = Assert.IsAssignableFrom<Exception>(await Record.ExceptionAsync(() => pipe.ConnectAsync(token)));
            Assert.Equal(WindowsPipeHandles.AccessDenied, WindowsPipeHandles.ErrorCode(failure));
        }
    }

    private static async Task AssertUnverifiedAsync(SecurityIdentifier owner, Guid instance, CancellationToken token)
    {
        using Process self = Process.GetCurrentProcess();
        int sources = 0;
        await using NamedPipeClient client = new(owner, IpcEndpoint.Query, instance, self.SafeHandle, (endpoint, ct) =>
        {
            Interlocked.Increment(ref sources);
            return ReadSyntheticCapability(endpoint, ct);
        });
        await client.ConnectAsync(token);
        IpcClientException denied = await Assert.ThrowsAsync<IpcClientException>(() => client.OpenQuerySessionAsync(token));
        Assert.Equal(IpcClientFailureKind.ServerVerificationFailed, denied.Kind);
        Assert.Equal(0, sources);
    }

    private static ValueTask<OpenSessionRequest> ReadSyntheticCapability(IpcEndpoint endpoint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Handshake(endpoint));
    }

    private static (SecurityIdentifier Owner, Guid Instance) Route()
    {
        _ = FixtureDirectory();
        Guid instance = Guid.ParseExact(Required("LFI_IPC_VM_INSTANCE"), "D");
        Assert.NotEqual(Guid.Empty, instance);
        return (Owner(), instance);
    }

    private static SecurityIdentifier Owner()
    {
        SecurityIdentifier owner = new(Required("LFI_IPC_VM_OWNER_SID"));
        Assert.True(owner.IsAccountSid());
        return owner;
    }

    private static DirectoryInfo FixtureDirectory()
    {
        string path = Required(DirectoryVariable);
        Assert.True(Path.IsPathFullyQualified(path));
        DirectoryInfo directory = new(path);
        DriveInfo drive = new(directory.Root.FullName);
        Assert.Equal(DriveType.Fixed, drive.DriveType);
        Assert.Equal("NTFS", drive.DriveFormat);
        for (DirectoryInfo? component = directory; component is not null; component = component.Parent)
        {
            Assert.True(component.Exists);
            Assert.False(component.Attributes.HasFlag(FileAttributes.ReparsePoint));
        }

        return directory;
    }

    private static string Required(string variable) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value
            : throw new InvalidOperationException($"Set {variable} for this approved VM role.");

    public sealed class ApprovedVmFactAttribute : FactAttribute
    {
        public ApprovedVmFactAttribute(string role)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DirectoryVariable))
                || Environment.GetEnvironmentVariable(RoleVariable) != role)
            {
                Skip = "Requires the corresponding LFI_IPC_VM_ROLE and an explicitly approved disposable Windows 11 fixture directory.";
            }
        }
    }
}
