using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.WindowsService.Ipc;
using Microsoft.Win32.SafeHandles;
using static LocalFileIntelligence.IntegrationTests.NamedPipeEndpointTests;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed partial class NamedPipeClientTests
{
    private const string Profile = QueryProfile;
    private const string Capability = QueryCapability;
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);
    internal static readonly PipeClientHooks Verified = new(
        VerifyServer: static (_, _, _) => ValueTask.FromResult(PipeServerVerification.Verified),
        ReadCapability: static (endpoint, _) => ValueTask.FromResult(Handshake(endpoint)));

    [WindowsFact]
    public async Task SeparateEndpointsSupportConcurrentRequestsAndFreshSessionsAfterReconnect()
    {
        await using Fixture fixture = new(new(
            Query: static (_, _, _) => ValueTask.FromResult(QueryResult()),
            Control: static (_, _, _) => ValueTask.FromResult<PipeReply>(
                new PipeReply.Result<ListManagedRootsResult>(new() { Roots = [], NextAfterRootId = null }))));
        using CancellationTokenSource test = new(Limit);
        await using NamedPipeClient query = NewAdapter(fixture, IpcEndpoint.Query);
        await using NamedPipeClient control = NewAdapter(fixture, IpcEndpoint.Control);
        await Task.WhenAll(query.ConnectAsync(test.Token), control.ConnectAsync(test.Token));

        await FailsAsync(IpcClientFailureKind.AlreadyConnected, () => query.ConnectAsync(test.Token));
        await FailsAsync(IpcClientFailureKind.SessionRequired, () => ListRootsAsync(query, test.Token));
        await FailsAsync(IpcClientFailureKind.InvalidOperation, () => query.OpenControlSessionAsync(test.Token));
        await FailsAsync(IpcClientFailureKind.InvalidOperation, () => control.OpenQuerySessionAsync(test.Token));
        Task<IpcResponse<OpenSessionResult>> openQuery = query.OpenQuerySessionAsync(test.Token);
        Task<IpcResponse<OpenControlSessionResult>> openControl = control.OpenControlSessionAsync(test.Token);
        await Task.WhenAll(openQuery, openControl);
        OpenSessionResult session = Assert.IsType<OpenSessionResult>((await openQuery).Result);
        Assert.NotEqual(session.SessionId, Assert.IsType<OpenControlSessionResult>((await openControl).Result).SessionId);

        await FailsAsync(IpcClientFailureKind.SessionAlreadyOpen, () => query.OpenQuerySessionAsync(test.Token));
        await FailsAsync(IpcClientFailureKind.InvalidOperation, () =>
            query.SendAsync<OpenSessionRequest, OpenSessionResult>(QueryOperations.OpenSession, new()
            {
                ProfileId = Profile,
                Capability = Capability,
            }, test.Token));
        await FailsAsync(IpcClientFailureKind.InvalidOperation, () =>
            control.SendAsync<ListIndexRootsRequest, ListIndexRootsResult>(QueryOperations.ListIndexRoots, new(), test.Token));
        await FailsAsync(IpcClientFailureKind.InvalidOperation, () =>
            query.SendAsync<ListIndexRootsRequest, OpenSessionResult>(QueryOperations.ListIndexRoots, new(), test.Token));

        Task<IpcResponse<ListIndexRootsResult>> queryCall = ListRootsAsync(query, test.Token);
        Task<IpcResponse<ListManagedRootsResult>> controlCall = ListManagedRootsAsync(control, test.Token);
        await Task.WhenAll(queryCall, controlCall);
        IpcResponse<ListIndexRootsResult> first = await queryCall;
        Assert.Empty(Assert.IsType<ListIndexRootsResult>(first.Result).Roots);
        Assert.Empty(Assert.IsType<ListManagedRootsResult>((await controlCall).Result).Roots);
        Assert.NotEqual(first.RequestId, (await controlCall).RequestId);

        await query.DisconnectAsync();
        await FailsAsync(IpcClientFailureKind.NotConnected, () => ListRootsAsync(query, test.Token));
        await query.ConnectAsync(test.Token);
        Assert.NotEqual(session.SessionId,
            Assert.IsType<OpenSessionResult>((await query.OpenQuerySessionAsync(test.Token)).Result).SessionId);
        Assert.NotEqual(first.RequestId, (await ListRootsAsync(query, test.Token)).RequestId);
    }

    [WindowsTheory]
    [InlineData(false, IpcErrorCodes.InvalidRequest)]
    [InlineData(true, IpcErrorCodes.SizeLimitExceeded)]
    public async Task InvalidOutboundPayloadWritesNothingAndLeavesSessionOpen(bool exceedsByteLimit, string protocolCode)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        await using NamedPipeClient client = peer.CreateClient(Verified);
        await peer.ConnectSessionAsync(client, test.Token);

        IpcClientException failure = await FailsAsync(IpcClientFailureKind.InvalidRequest, () => exceedsByteLimit
            ? client.SendAsync<GetDirectoryTreeRequest, GetDirectoryTreeResult>(QueryOperations.GetDirectoryTree,
                new() { RootId = 1, RelativePath = new string('\u4e00', 24_000) }, test.Token)
            : client.SendAsync<SearchFilesRequest, SearchFilesResult>(QueryOperations.SearchFiles,
                new() { Query = new string('x', 1025) }, test.Token));
        Assert.Equal(protocolCode, failure.ProtocolCode);
        Assert.False(failure.OutcomeUnknown);

        Task<IpcResponse<ListIndexRootsResult>> pending = ListRootsAsync(client, test.Token);
        IpcRequest request = await peer.ReadAsync(hasSession: true, test.Token);
        Assert.IsType<IpcRequest<ListIndexRootsRequest>>(request);
        await peer.ReplyAsync(request, new PipeReply.Result<ListIndexRootsResult>(new() { Roots = [] }), test.Token);
        Assert.NotNull((await pending.WaitAsync(test.Token)).Result);
    }

    [WindowsTheory]
    [InlineData(false, false, IpcClientFailureKind.ServerVerificationUnavailable)]
    [InlineData(true, false, IpcClientFailureKind.ServerVerificationUnavailable)]
    [InlineData(true, true, IpcClientFailureKind.ServerVerificationFailed)]
    public async Task UnverifiedConnectionsCloseWithoutLoadingOrSendingACapability(
        bool hasVerifier, bool verifierRejects, IpcClientFailureKind kind)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        PipeClientHooks? hooks = hasVerifier ? Verified with
        {
            VerifyServer = (_, _, _) => ValueTask.FromResult(
                verifierRejects ? PipeServerVerification.Failed : PipeServerVerification.Unavailable),
            ReadCapability = static (_, _) => throw new InvalidOperationException("The capability must not be requested."),
        } : null;
        await using NamedPipeClient client = peer.CreateClient(hooks);
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        await client.ConnectAsync(test.Token);
        await accept;

        IpcClientException failure = await FailsAsync(kind, () => client.OpenQuerySessionAsync(test.Token));
        Assert.Null(failure.ProtocolCode);
        Assert.DoesNotContain(peer.Owner.Value, failure.Message);
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsTheory]
    [InlineData("verification", IpcClientFailureKind.ServerVerificationFailed)]
    [InlineData("capability-read", IpcClientFailureKind.CapabilityUnavailable)]
    [InlineData("malformed-capability", IpcClientFailureKind.CapabilityUnavailable)]
    public async Task HandshakeDependencyFailuresAreRedactedAndWriteNothing(string scenario, IpcClientFailureKind kind)
    {
        const string detail = "private synthetic handshake detail";
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        PipeClientHooks hooks = scenario switch
        {
            "verification" => Verified with { VerifyServer = static (_, _, _) => throw new Win32Exception(detail) },
            "capability-read" => Verified with
            {
                ReadCapability = static (_, _) => ValueTask.FromException<OpenSessionRequest>(new CryptographicException(detail)),
            },
            "malformed-capability" => Verified with
            {
                ReadCapability = static (_, _) => ValueTask.FromResult(
                    new OpenSessionRequest { ProfileId = Profile, Capability = detail }),
            },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        await using NamedPipeClient client = peer.CreateClient(hooks);
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        await client.ConnectAsync(test.Token);
        await accept;

        IpcClientException failure = await FailsAsync(kind, () => client.OpenQuerySessionAsync(test.Token));
        Assert.Null(failure.ProtocolCode);
        Assert.DoesNotContain(detail, failure.ToString());
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsFact]
    public async Task CapabilityIsLoadedOnlyAfterVerificationAndWireDenialRetainsCorrelation()
    {
        await using Fixture fixture = new(new(), reader: new FixturePipeAuthorizationReader(find: static (profileId, _) =>
        {
            Assert.Equal(Profile, profileId);
            return Task.FromResult<IpcCredential?>(null);
        }));
        using CancellationTokenSource test = new(Limit);
        bool verified = false;
        await using NamedPipeClient client = NewAdapter(fixture, IpcEndpoint.Query, Verified with
        {
            VerifyServer = (pipe, owner, _) =>
            {
                Assert.True(pipe.IsConnected);
                Assert.Equal(fixture.OwnerSid, owner.Value);
                verified = true;
                return ValueTask.FromResult(PipeServerVerification.Verified);
            },
            ReadCapability = (endpoint, _) =>
            {
                Assert.True(verified);
                Assert.Equal(IpcEndpoint.Query, endpoint);
                return ValueTask.FromResult(new OpenSessionRequest { ProfileId = Profile, Capability = Capability });
            },
        });
        await client.ConnectAsync(test.Token);
        IpcResponse<OpenSessionResult> reply = await client.OpenQuerySessionAsync(test.Token);
        IpcError error = Assert.IsType<IpcError>(reply.Error);
        Assert.Equal(IpcErrorCodes.AccessDenied, error.Code);
        Assert.False(error.Retryable);
        Assert.Equal((await fixture.NextAsync(test.Token)).CorrelationId, error.CorrelationId);
        await FailsAsync(IpcClientFailureKind.NotConnected, () => client.OpenQuerySessionAsync(test.Token));
    }

    [WindowsFact]
    public async Task InstalledQueryFactoryDoesNotReadCapabilitiesForAnUnverifiedPeer()
    {
        using CancellationTokenSource test = new(Limit);
        SecurityIdentifier route = new(FormattableString.Invariant(
            $"S-1-0-{Random.Shared.Next()}-{Random.Shared.Next()}-{Random.Shared.Next()}"));
        using Peer peer = new(IpcEndpoint.Query, syntheticInstalledOwner: route);
        Assert.Throws<ArgumentNullException>(() => NamedPipeClient.CreateInstalledQuery(route, null!));
        Assert.Throws<ArgumentNullException>(() => NamedPipeClient.CreateInstalledQuery(null!,
            _ => ValueTask.FromResult(Handshake())));

        int reads = 0;
        await using NamedPipeClient client = NamedPipeClient.CreateInstalledQuery(route, _ =>
        {
            reads++;
            return ValueTask.FromResult(Handshake());
        });

        Assert.Equal(0, reads);
        Task accepting = peer.Pipe.WaitForConnectionAsync(test.Token);
        await client.ConnectAsync(test.Token);
        await accepting;
        Assert.Equal(0, reads);
        await FailsAsync(IpcClientFailureKind.InvalidOperation, () => client.OpenControlSessionAsync(test.Token));
        await FailsAsync(IpcClientFailureKind.ServerVerificationFailed, () => client.OpenQuerySessionAsync(test.Token));
        Assert.Equal(0, reads);
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsFact]
    public async Task ForegroundPinRequiresTheExactDescriptorOnTheConnectedHandle()
    {
        using CancellationTokenSource test = new(Limit);
        using Process self = Process.GetCurrentProcess();
        await using Fixture trusted = new(new());
        using Peer differentDescriptor = new(IpcEndpoint.Query);
        int reads = 0;
        await using NamedPipeClient accepted = new(new(trusted.OwnerSid), IpcEndpoint.Query, trusted.Instance, self.SafeHandle, Read);
        await accepted.ConnectAsync(test.Token);
        Assert.Equal(DeclaredLocality.Local,
            Assert.IsType<OpenSessionResult>((await accepted.OpenQuerySessionAsync(test.Token)).Result).Locality);
        await accepted.DisconnectAsync();
        await accepted.ConnectAsync(test.Token);
        Assert.NotNull((await accepted.OpenQuerySessionAsync(test.Token)).Result);
        Assert.Equal(2, reads);

        Task listening = differentDescriptor.Pipe.WaitForConnectionAsync(test.Token);
        await using NamedPipeClient refused = new(differentDescriptor.Owner, IpcEndpoint.Query, differentDescriptor.Instance,
            self.SafeHandle, Read);
        await refused.ConnectAsync(test.Token);
        await listening;
        await FailsAsync(IpcClientFailureKind.ServerVerificationFailed, () => refused.OpenQuerySessionAsync(test.Token));
        Assert.Equal(2, reads);
        await AssertClosedAsync(differentDescriptor.Pipe, test.Token);

        ValueTask<OpenSessionRequest> Read(IpcEndpoint endpoint, CancellationToken _)
        {
            Interlocked.Increment(ref reads);
            return ValueTask.FromResult(Handshake(endpoint));
        }
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForegroundPinRejectsADifferentProcessEvenWithTheExpectedDescriptor(bool exited)
    {
        using CancellationTokenSource test = new(Limit);
        ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c set /p lfiFixture=")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        };
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the process fixture.");
        try
        {
            SafeProcessHandle pin = child.SafeHandle;
            if (exited)
            {
                child.StandardInput.Close();
                await child.WaitForExitAsync(test.Token);
            }

            int reads = 0;
            using Peer peer = new(IpcEndpoint.Query, expectedDescriptor: true);
            Task listening = peer.Pipe.WaitForConnectionAsync(test.Token);
            await using NamedPipeClient client = new(peer.Owner, IpcEndpoint.Query, peer.Instance, pin, (endpoint, _) =>
            {
                Interlocked.Increment(ref reads);
                return ValueTask.FromResult(Handshake(endpoint));
            });
            await client.ConnectAsync(test.Token);
            await listening;
            Assert.Equal(exited, child.HasExited);
            await FailsAsync(IpcClientFailureKind.ServerVerificationFailed, () => client.OpenQuerySessionAsync(test.Token));
            Assert.Equal(0, reads);
            await AssertClosedAsync(peer.Pipe, test.Token);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync().WaitAsync(Limit);
            }
        }
    }

    [WindowsTheory]
    [InlineData("running", "Verified", 2)]
    [InlineData("access-denied-process", "Verified", 2)]
    [InlineData("unavailable-process", "Unavailable", 2)]
    [InlineData("unavailable-service", "Unavailable", 1)]
    [InlineData("pending-service", "Unavailable", 1)]
    [InlineData("shared-process", "Unavailable", 1)]
    [InlineData("wrong-pid", "Failed", 1)]
    [InlineData("exited-process", "Failed", 2)]
    [InlineData("changed-pid", "Failed", 2)]
    [InlineData("stopped-service", "Failed", 2)]
    public void InstalledServerRequiresStableRunningScmEvidence(string scenario, string expected, int observations)
    {
        PipeServiceStatus running = new(0x10, 4, 101);
        int calls = 0;
        PipeServerVerification result = WindowsPipeIdentity.VerifyServiceEvidence(running.Pid, Status, () => scenario switch
        {
            "access-denied-process" => PipeProcessLiveness.AccessDenied,
            "unavailable-process" => PipeProcessLiveness.Unavailable,
            "exited-process" => PipeProcessLiveness.Exited,
            _ => PipeProcessLiveness.Live,
        }, default);
        Assert.Equal(expected, result.ToString());
        Assert.Equal(observations, calls);

        PipeServiceStatus? Status()
        {
            calls++;
            return scenario switch
            {
                "unavailable-service" => null,
                "pending-service" => running with { State = 2 },
                "shared-process" => running with { Type = 0x20 },
                "wrong-pid" => running with { Pid = 102 },
                "changed-pid" when calls == 2 => running with { Pid = 102 },
                "stopped-service" when calls == 2 => running with { State = 1 },
                _ => running,
            };
        }
    }

    [WindowsFact]
    public async Task ConnectAccessDenialIsReportedWithoutWaitingForExpiry()
    {
        using CancellationTokenSource test = new(Limit);
        SecurityIdentifier owner = CurrentOwner();
        Guid instance = Guid.NewGuid();
        PipeSecurity security = new();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.ReadData, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
        using NamedPipeServerStream peer = NamedPipeServerStreamAcl.Create(PipeNames.For(owner.Value, instance).Query,
            PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
        await using NamedPipeClient client = new(owner, IpcEndpoint.Query, instance, new(Clock: new TestClock(), ConnectBudget: Budget));

        IpcClientException failure = await FailsAsync(IpcClientFailureKind.ConnectionAccessDenied, () => client.ConnectAsync(test.Token));
        Assert.Null(failure.ProtocolCode);
    }

    [WindowsTheory]
    [InlineData(IpcEndpoint.Control, 0)]
    [InlineData(IpcEndpoint.Control, 2)]
    [InlineData(IpcEndpoint.Query, 4)]
    public async Task MissingAndSaturatedPipesHaveBoundedConnects(IpcEndpoint endpoint, int slots)
    {
        using CancellationTokenSource test = new(Limit);
        await using Fixture? fixture = slots == 0 ? null : new(new(), clock: new TestClock());
        List<NamedPipeClientStream> occupied = [];
        Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();
        TestClock clock = new() { TimerCreated = due => timers.Writer.TryWrite(due) };
        PipeClientHooks hooks = new(Clock: clock, ConnectBudget: Budget);
        await using NamedPipeClient client = fixture is null
            ? new(CurrentOwner(), endpoint, Guid.NewGuid(), hooks) : NewAdapter(fixture, endpoint, hooks);
        CallerContext context = new();

        try
        {
            if (fixture is not null)
            {
                for (int i = 0; i < slots; ++i)
                {
                    occupied.Add(await fixture.ConnectAsync(endpoint, test.Token));
                }
            }

            Task connecting = await context.InvokeAsync(() => client.ConnectAsync(test.Token), test.Token);
            Assert.Equal(Budget, await timers.Reader.ReadAsync(test.Token));
            Assert.False(connecting.IsCompleted);
            await FailsAsync(IpcClientFailureKind.OperationInProgress, () => client.ConnectAsync(test.Token));
            clock.Advance(Budget);
            await FailsAsync(IpcClientFailureKind.ConnectUnavailable, () => connecting);
            Assert.Equal(0, context.Posts);

            using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
            Task cancelled = client.ConnectAsync(caller.Token);
            Assert.Equal(Budget, await timers.Reader.ReadAsync(test.Token));
            await caller.CancelAsync();
            OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.WaitAsync(Limit));
            Assert.Equal(caller.Token, error.CancellationToken);
        }
        finally
        {
            occupied.ForEach(static connection => connection.Dispose());
        }
    }

    [WindowsFact]
    public async Task DisposingAConnectRacingAnAvailableSlotDoesNotStrandTheHandle()
    {
        using CancellationTokenSource test = new(Limit);
        await using Fixture fixture = new(new(), clock: new TestClock());
        using NamedPipeClientStream first = await fixture.ConnectAsync(IpcEndpoint.Control, test.Token);
        using NamedPipeClientStream second = await fixture.ConnectAsync(IpcEndpoint.Control, test.Token);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool attachedAfterStop = false;
        await using NamedPipeClient client = NewAdapter(fixture, IpcEndpoint.Control, Verified with
        {
            ConnectPipe = async (pipe, token) =>
            {
                // Model a pending native open that cannot be cancelled by the connection lifetime token.
                Task nativeConnect = pipe.ConnectAsync(test.Token);
                using CancellationTokenRegistration registration = token.Register(() => stopping.TrySetResult());
                started.SetResult();
                await nativeConnect;
                attachedAfterStop = token.IsCancellationRequested && pipe.IsConnected;
            },
        });
        Task connecting = client.ConnectAsync(test.Token);
        await started.Task.WaitAsync(test.Token);
        Assert.False(connecting.IsCompleted);
        Task dispose = client.DisposeAsync().AsTask();
        await stopping.Task.WaitAsync(test.Token);
        Assert.False(dispose.IsCompleted);
        second.Dispose();

        await dispose.WaitAsync(test.Token);
        await FailsAsync(IpcClientFailureKind.Disconnected, () => connecting);
        Assert.True(attachedAfterStop);
        using NamedPipeClientStream available = await fixture.ConnectAsync(IpcEndpoint.Control, test.Token);
        await FailsAsync(IpcClientFailureKind.Disposed, () => client.ConnectAsync(test.Token));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdleHandshakeExpiryClosesTheHandleAndIsDistinctFromEarlyPeerClosure(bool serverClosesFirst)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        TestClock clock = new();
        await using NamedPipeClient client = peer.CreateClient(Verified with { Clock = clock, HandshakeBudget = Budget });
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        await client.ConnectAsync(test.Token);
        await accept;
        if (serverClosesFirst)
        {
            peer.Pipe.Disconnect();
            await FailsAsync(IpcClientFailureKind.Disconnected, () => client.OpenQuerySessionAsync(test.Token));
            await peer.ConnectSessionAsync(client, test.Token);
            return;
        }

        clock.Advance(Budget);
        await FailsAsync(IpcClientFailureKind.HandshakeDeadline, () => client.OpenQuerySessionAsync(test.Token));
        Task reconnect = client.ConnectAsync(test.Token);
        await AssertClosedAsync(peer.Pipe, test.Token);
        peer.Pipe.Disconnect();
        await peer.ConnectSessionAsync(client, test.Token, reconnect);
    }

    [WindowsTheory]
    [InlineData("cancel")]
    [InlineData("disconnect")]
    [InlineData("deadline")]
    public async Task DecodedHandshakeSuccessRequiresALiveConnection(string race)
    {
        using CancellationTokenSource test = new(Limit);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        using Peer peer = new(IpcEndpoint.Query);
        TestClock clock = new();
        Action? interrupt = null;
        Task closing = Task.CompletedTask;
        await using NamedPipeClient client = peer.CreateClient(Verified with
        {
            Clock = clock,
            HandshakeBudget = Budget,
            ReplyDecoded = () => interrupt?.Invoke(),
        });
        interrupt = race switch
        {
            "cancel" => caller.Cancel,
            "disconnect" => () => closing = client.DisconnectAsync(),
            "deadline" => () => clock.Advance(Budget),
            _ => throw new ArgumentOutOfRangeException(nameof(race)),
        };
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        await client.ConnectAsync(test.Token);
        await accept;

        Task<IpcResponse<OpenSessionResult>> opening = client.OpenQuerySessionAsync(caller.Token);
        await peer.ReplyToHandshakeAsync(await peer.ReadAsync(hasSession: false, test.Token), test.Token);

        if (race == "cancel")
        {
            OperationCanceledException failure = await Assert.ThrowsAsync<OperationCanceledException>(() => opening.WaitAsync(test.Token));
            Assert.Equal(caller.Token, failure.CancellationToken);
        }
        else
        {
            await FailsAsync(race == "deadline" ? IpcClientFailureKind.HandshakeDeadline : IpcClientFailureKind.Disconnected,
                () => opening);
        }

        await closing.WaitAsync(test.Token);
        await AssertClosedAsync(peer.Pipe, test.Token);
        await FailsAsync(race == "deadline" ? IpcClientFailureKind.HandshakeDeadline : IpcClientFailureKind.NotConnected,
            () => ListRootsAsync(client, test.Token));
    }

    [WindowsFact]
    public async Task HandshakeDeadlineIncludesCallerDelayAndServerVerification()
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        TestClock clock = new();
        TaskCompletionSource verifying = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using NamedPipeClient client = peer.CreateClient(Verified with
        {
            Clock = clock,
            HandshakeBudget = Budget,
            VerifyServer = async (_, _, token) =>
            {
                verifying.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return PipeServerVerification.Verified;
            },
        });
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        await client.ConnectAsync(test.Token);
        await accept;

        clock.Advance(Budget / 2);
        Task<IpcResponse<OpenSessionResult>> opening = client.OpenQuerySessionAsync(test.Token);
        await verifying.Task.WaitAsync(test.Token);
        clock.Advance(Budget / 2);
        await FailsAsync(IpcClientFailureKind.HandshakeDeadline, () => opening);
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StalledHandshakeAndReadDoNotCaptureCallerContextOrPreventClosing(bool dispose)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        await using NamedPipeClient client = peer.CreateClient(Verified with
        {
            VerifyServer = static (_, _, _) =>
            {
                Assert.Null(SynchronizationContext.Current);
                return ValueTask.FromResult(PipeServerVerification.Verified);
            },
        });
        CallerContext context = new();
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        await client.ConnectAsync(test.Token);
        await accept;

        Task<IpcResponse<OpenSessionResult>> opening = await context.InvokeAsync(() => client.OpenQuerySessionAsync(test.Token), test.Token);
        IpcRequest handshake = await peer.ReadAsync(hasSession: false, test.Token);
        Assert.False(opening.IsCompleted);
        await peer.ReplyToHandshakeAsync(handshake, test.Token);
        Assert.NotNull((await opening.WaitAsync(test.Token)).Result);

        Task<IpcResponse<ListIndexRootsResult>> pending = await context.InvokeAsync(() => ListRootsAsync(client, test.Token), test.Token);
        await peer.ReadAsync(hasSession: true, test.Token);
        Assert.False(pending.IsCompleted);
        await FailsAsync(IpcClientFailureKind.OperationInProgress, () => ListRootsAsync(client, test.Token));
        Task close = await context.InvokeAsync(() => dispose ? client.DisposeAsync().AsTask() : client.DisconnectAsync(), test.Token);
        await close.WaitAsync(test.Token);
        await FailsAsync(IpcClientFailureKind.Disconnected, () => pending);
        await AssertClosedAsync(peer.Pipe, test.Token);
        Assert.Equal(0, context.Posts);
        if (!dispose)
        {
            peer.Pipe.Disconnect();
            await peer.ConnectSessionAsync(client, test.Token);
        }
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientExpiryAndCorrelatedServerTimeoutAreDistinguishable(bool serverWins)
    {
        using CancellationTokenSource test = new(Limit);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestClock clientClock = new(), serverClock = new();
        await using Fixture fixture = new(new(Query: async (_, _, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("The synthetic handler must not finish before cancellation.");
        }), PipeServerTiming.Default with { Query = Budget }, serverClock);
        await using NamedPipeClient client = NewAdapter(fixture, IpcEndpoint.Query, Verified with { Clock = clientClock, RequestBudget = Budget });
        await client.ConnectAsync(test.Token);
        Guid session = Assert.IsType<OpenSessionResult>((await client.OpenQuerySessionAsync(test.Token)).Result).SessionId;
        Task<IpcResponse<ListIndexRootsResult>> pending = ListRootsAsync(client, test.Token);
        await entered.Task.WaitAsync(test.Token);

        if (serverWins)
        {
            serverClock.Advance(Budget);
            IpcError reply = Assert.IsType<IpcError>((await pending.WaitAsync(test.Token)).Error);
            Assert.Equal(IpcErrorCodes.IndexBusy, reply.Code);
            Assert.True(reply.Retryable);
            Assert.Equal((await fixture.NextAsync(test.Token)).CorrelationId, reply.CorrelationId);
            serverClock.Advance(PipeServerTiming.Default.TerminalWrite);
        }
        else
        {
            clientClock.Advance(Budget);
            await FailsAsync(IpcClientFailureKind.RequestDeadline, () => pending);
        }

        await FailsAsync(IpcClientFailureKind.NotConnected, () => ListRootsAsync(client, test.Token));
        if (serverWins)
        {
            await client.ConnectAsync(test.Token);
            Assert.NotEqual(session, Assert.IsType<OpenSessionResult>((await client.OpenQuerySessionAsync(test.Token)).Result).SessionId);
        }
    }

    [WindowsTheory]
    [InlineData("stalled-prefix")]
    [InlineData("truncated")]
    [InlineData("oversized")]
    [InlineData("json")]
    [InlineData("request-id")]
    [InlineData("operation")]
    [InlineData("major")]
    public async Task InvalidOrPartialRepliesRetireTheConnection(string scenario)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        TestClock clock = new();
        await using NamedPipeClient client = peer.CreateClient(Verified with { Clock = clock, RequestBudget = Budget });
        await peer.ConnectSessionAsync(client, test.Token);
        Task<IpcResponse<ListIndexRootsResult>> pending = ListRootsAsync(client, test.Token);
        IpcRequest request = await peer.ReadAsync(hasSession: true, test.Token);
        if (scenario is "oversized" or "truncated" or "stalled-prefix")
        {
            byte[] prefix = new byte[IpcLimits.FramePrefixBytes];
            BinaryPrimitives.WriteInt32LittleEndian(prefix, scenario == "oversized" ? IpcLimits.MaxBodyBytes + 1 : 16);
            await peer.Pipe.WriteAsync(prefix.AsMemory(0, scenario == "stalled-prefix" ? 1 : prefix.Length), test.Token);
            if (scenario == "stalled-prefix")
            {
                clock.Advance(Budget);
                await FailsAsync(IpcClientFailureKind.RequestDeadline, () => pending);
            }
            else if (scenario == "truncated")
            {
                peer.Pipe.Dispose();
                IpcClientException failure = await FailsAsync(IpcClientFailureKind.Disconnected, () => pending);
                Assert.Null(failure.ProtocolCode);
            }
            else
            {
                await FailsAsync(IpcClientFailureKind.ProtocolError, () => pending);
            }
        }
        else
        {
            Guid id = scenario == "request-id" ? Guid.NewGuid() : request.RequestId;
            int major = scenario == "major" ? 2 : 1;
            string operation = scenario == "operation" ? QueryOperations.SearchFiles : request.Operation;
            string body = scenario == "json" ? "{" :
                $$$"""{"protocolVersion":{"major":{{{major}}},"minor":{{{request.ProtocolVersion.Minor}}}},"requestId":"{{{id:D}}}","operation":"{{{operation}}}","result":{"roots":[]}}""";
            await IpcFrames.WriteAsync(peer.Pipe, Encoding.UTF8.GetBytes(body), test.Token);
            IpcClientException failure = await FailsAsync(IpcClientFailureKind.ProtocolError, () => pending);
            Assert.Equal(scenario == "major" ? IpcErrorCodes.ProtocolVersionMismatch : IpcErrorCodes.InvalidRequest, failure.ProtocolCode);
        }

        await FailsAsync(IpcClientFailureKind.NotConnected, () => ListRootsAsync(client, test.Token));
    }

    [WindowsFact]
    public async Task DecodedControlReplyIsNotReplacedByLateCancellation()
    {
        using CancellationTokenSource test = new(Limit);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        using Peer peer = new(IpcEndpoint.Control);
        bool cancelOnReply = false;
        await using NamedPipeClient client = peer.CreateClient(Verified with
        {
            ReplyDecoded = () =>
            {
                if (cancelOnReply)
                {
                    caller.Cancel();
                }
            },
        });
        await peer.ConnectSessionAsync(client, test.Token);

        cancelOnReply = true;
        Task<IpcResponse<RemoveRootResult>> pending = client.SendAsync<RootIdRequest, RemoveRootResult>(
            ControlOperations.RemoveRoot, new() { RootId = 1 }, caller.Token);
        IpcRequest request = await peer.ReadAsync(hasSession: true, test.Token);
        await peer.ReplyAsync(request, new PipeReply.Result<RemoveRootResult>(new() { RootId = 1 }), test.Token);

        IpcResponse<RemoveRootResult> reply = await pending.WaitAsync(test.Token);
        Assert.True(caller.IsCancellationRequested);
        Assert.Equal(request.RequestId, reply.RequestId);
        Assert.Equal(1, Assert.IsType<RemoveRootResult>(reply.Result).RootId);
        await FailsAsync(IpcClientFailureKind.NotConnected, () => ListManagedRootsAsync(client, test.Token));
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsTheory]
    [InlineData("before-write")]
    [InlineData("after-write")]
    [InlineData("read-only-control")]
    [InlineData("query")]
    [InlineData("lost-reply")]
    public async Task OnlyAnUnansweredMutatingFrameCanHaveAnUnknownOutcome(string scenario)
    {
        using CancellationTokenSource test = new(Limit);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        IpcEndpoint endpoint = scenario == "query" ? IpcEndpoint.Query : IpcEndpoint.Control;
        TestClock clock = new()
        {
            TimerCreated = due =>
            {
                if (scenario == "before-write" && due == Budget)
                {
                    caller.Cancel();
                }
            },
        };
        using Peer peer = new(endpoint);
        await using NamedPipeClient client = peer.CreateClient(Verified with { Clock = clock, RequestBudget = Budget });
        await peer.ConnectSessionAsync(client, test.Token);
        Task pending = scenario switch
        {
            "query" => ListRootsAsync(client, caller.Token),
            "read-only-control" => ListManagedRootsAsync(client, caller.Token),
            _ => client.SendAsync<RootIdRequest, RemoveRootResult>(ControlOperations.RemoveRoot, new() { RootId = 1 }, caller.Token),
        };
        if (scenario != "before-write")
        {
            await peer.ReadAsync(hasSession: true, test.Token);
        }

        if (scenario == "lost-reply")
        {
            peer.Pipe.Dispose();
            IpcClientException failure = await FailsAsync(IpcClientFailureKind.Disconnected, () => pending);
            Assert.True(failure.OutcomeUnknown);
            Assert.Contains("Reload the affected state", failure.Message);
        }
        else
        {
            await caller.CancelAsync();
            OperationCanceledException failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(test.Token));
            Assert.Equal(caller.Token, failure.CancellationToken);
            if (scenario == "after-write")
            {
                Assert.True(Assert.IsType<IpcControlCanceledException>(failure).OutcomeUnknown);
                Assert.Contains("Reload the affected state", failure.Message);
            }
            else
            {
                Assert.IsType<OperationCanceledException>(failure);
            }

            await AssertClosedAsync(peer.Pipe, test.Token);
        }

        await FailsAsync(IpcClientFailureKind.NotConnected, () => endpoint == IpcEndpoint.Query
            ? ListRootsAsync(client, test.Token) : ListManagedRootsAsync(client, test.Token));
    }

    [WindowsFact]
    public async Task CancellationAfterThePrefixDoesNotMarkTheBodyAsIssued()
    {
        using CancellationTokenSource caller = new();
        using CancelAfterPrefixStream stream = new(caller);
        bool issued = false;
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => IpcFrames.WriteAsync(stream, new byte[16], caller.Token, () => issued = true).AsTask());
        Assert.False(issued);
        Assert.Equal(IpcLimits.FramePrefixBytes, stream.Length);
    }

    [WindowsFact]
    public void PublicIpcSurfaceDoesNotExposeVerificationOrTransportInternals()
    {
        Type[] expected =
        [
            typeof(NamedPipeClient), typeof(IpcClientException), typeof(IpcControlCanceledException), typeof(IpcClientFailureKind),
            typeof(McpQueryWire),
            typeof(DashboardStatusReader), typeof(DashboardReadOutcome), typeof(DashboardReadState),
            typeof(OwnerSettingsClient), typeof(IOwnerSettingsClient), typeof(OwnerSettingsOutcome<>), typeof(OwnerSettingsStatus),
            typeof(ExclusionEdits), typeof(ExclusionDraftIssue), typeof(ExclusionDraftPreview), typeof(LocalSettingsEdits),
            typeof(OwnerActivityReader), typeof(OwnerActivityReadOutcome), typeof(OwnerActivityReadState),
            typeof(DirectoryExplorerReader), typeof(IDirectoryExplorerReader), typeof(ISearchReader),
            typeof(ExplorerReadResult<>), typeof(ExplorerReadState),
            typeof(RootManagementClient), typeof(IRootManagementClient), typeof(RootControlOutcome<>), typeof(RootControlState),
        ];
        Type[] actual = typeof(NamedPipeClient).Assembly.GetExportedTypes()
            .Where(type => type.Namespace == typeof(NamedPipeClient).Namespace).ToArray();
        Assert.Equal(expected.OrderBy(type => type.Name), actual.OrderBy(type => type.Name));
        const BindingFlags declaredPublic = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        Assert.Equal(new[] { "GenericFailureMessage", "Preflight", "RequireQueryClient", "TryWriteEnvelope", "get_GenericFailureMessage" },
            typeof(McpQueryWire).GetMembers(declaredPublic).Select(member => member.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(typeof(NamedPipeClient).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>(),
            attribute => new AssemblyName(attribute.AssemblyName).Name == "LocalFileIntelligence.McpServer");
        Assert.Equal(new[] { typeof(SecurityIdentifier), typeof(IpcEndpoint), typeof(Guid?) },
            Assert.Single(typeof(NamedPipeClient).GetConstructors()).GetParameters().Select(parameter => parameter.ParameterType));
        MethodInfo queryFactory = Assert.Single(typeof(NamedPipeClient).GetMethods(
            BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly));
        Assert.Equal(nameof(NamedPipeClient.CreateInstalledQuery), queryFactory.Name);
        Assert.Equal(new[] { typeof(SecurityIdentifier), typeof(Func<CancellationToken, ValueTask<OpenSessionRequest>>) },
            queryFactory.GetParameters().Select(parameter => parameter.ParameterType));
        Assert.Empty(Assert.Single(typeof(DashboardStatusReader).GetConstructors()).GetParameters());
        Assert.Empty(Assert.Single(typeof(OwnerSettingsClient).GetConstructors()).GetParameters());
        Assert.Empty(Assert.Single(typeof(OwnerActivityReader).GetConstructors()).GetParameters());
        Assert.Empty(Assert.Single(typeof(DirectoryExplorerReader).GetConstructors()).GetParameters());
        Assert.Empty(Assert.Single(typeof(RootManagementClient).GetConstructors()).GetParameters());
    }

    private static NamedPipeClient NewAdapter(Fixture fixture, IpcEndpoint endpoint, PipeClientHooks? hooks = null) =>
        new(new SecurityIdentifier(fixture.OwnerSid), endpoint, fixture.Instance, hooks ?? Verified);

    internal static SecurityIdentifier CurrentOwner() => new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());

    private static Task<IpcResponse<ListIndexRootsResult>> ListRootsAsync(NamedPipeClient client, CancellationToken token) =>
        client.SendAsync<ListIndexRootsRequest, ListIndexRootsResult>(QueryOperations.ListIndexRoots, new(), token);

    private static Task<IpcResponse<ListManagedRootsResult>> ListManagedRootsAsync(NamedPipeClient client, CancellationToken token) =>
        client.SendAsync<ListManagedRootsRequest, ListManagedRootsResult>(ControlOperations.ListManagedRoots, new(), token);

    private static async Task<IpcClientException> FailsAsync(IpcClientFailureKind kind, Func<Task> action)
    {
        IpcClientException failure = await Assert.ThrowsAsync<IpcClientException>(() => action().WaitAsync(Limit));
        Assert.Equal(kind, failure.Kind);
        Assert.Null(failure.InnerException);
        return failure;
    }

    internal sealed class Peer : IDisposable
    {
        private readonly Guid? _instance;
        private readonly IpcEndpoint _endpoint;

        internal Peer(IpcEndpoint endpoint, bool expectedDescriptor = false, SecurityIdentifier? syntheticInstalledOwner = null)
        {
            _endpoint = endpoint;
            _instance = syntheticInstalledOwner is null ? Guid.NewGuid() : null;
            Owner = syntheticInstalledOwner ?? CurrentOwner();
            PipeNames names = PipeNames.For(Owner.Value, _instance);
            string name = endpoint == IpcEndpoint.Query ? names.Query : names.Control;
            Pipe = expectedDescriptor
                ? WindowsPipeHandles.Create(@"\\.\pipe\" + name, PipeCreateArguments.For(1, first: true),
                    WindowsPipeHandles.SecurityDescriptor(Owner.Value))
                : new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }

        internal SecurityIdentifier Owner { get; }
        internal Guid Instance => _instance ?? throw new InvalidOperationException("The peer has no foreground instance.");
        internal NamedPipeServerStream Pipe { get; }

        internal NamedPipeClient CreateClient(PipeClientHooks? hooks) => new(Owner, _endpoint, _instance, hooks);

        internal async Task ConnectSessionAsync(NamedPipeClient client, CancellationToken token, Task? reconnect = null)
        {
            Task accept = Pipe.WaitForConnectionAsync(token);
            await (reconnect ?? client.ConnectAsync(token));
            await accept;
            if (_endpoint == IpcEndpoint.Query)
            {
                Task<IpcResponse<OpenSessionResult>> open = client.OpenQuerySessionAsync(token);
                await ReplyToHandshakeAsync(await ReadAsync(hasSession: false, token), token);
                Assert.NotNull((await open).Result);
            }
            else
            {
                Task<IpcResponse<OpenControlSessionResult>> open = client.OpenControlSessionAsync(token);
                await ReplyToHandshakeAsync(await ReadAsync(hasSession: false, token), token);
                Assert.NotNull((await open).Result);
            }
        }

        internal async Task<IpcRequest> ReadAsync(bool hasSession, CancellationToken token)
        {
            byte[] body = Assert.IsType<byte[]>(await IpcFrames.ReadAsync(Pipe, token, () => token));
            return Assert.IsType<IpcRequestReadResult.Accepted>(IpcJson.ReadRequest(body, _endpoint, hasSession, Guid.NewGuid())).Request;
        }

        internal ValueTask ReplyToHandshakeAsync(IpcRequest request, CancellationToken token, IpcProtocolVersion? version = null)
        {
            PipeReply reply = _endpoint == IpcEndpoint.Query
                ? new PipeReply.Result<OpenSessionResult>(new() { SessionId = Guid.NewGuid(), Locality = DeclaredLocality.Unknown })
                : new PipeReply.Result<OpenControlSessionResult>(new() { SessionId = Guid.NewGuid() });
            return ReplyAsync(request, reply, token, version);
        }

        internal ValueTask ReplyAsync(IpcRequest request, PipeReply reply, CancellationToken token, IpcProtocolVersion? version = null) =>
            IpcFrames.WriteAsync(Pipe, reply.Encode(_endpoint, request, Guid.NewGuid(),
                version ?? IpcProtocolVersion.Current, version.HasValue ? new(version.Value) : IpcVersionPolicy.Default), token);

        public void Dispose() => Pipe.Dispose();
    }

    private sealed class CallerContext : SynchronizationContext
    {
        private int _posts;
        internal int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _posts);
            base.Post(d, state);
        }

        internal Task<T> InvokeAsync<T>(Func<T> start, CancellationToken token) => Task.Factory.StartNew(() =>
        {
            SynchronizationContext? previous = Current;
            SetSynchronizationContext(this);
            try
            {
                return start();
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }, token, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).WaitAsync(token);
    }

    private sealed class CancelAfterPrefixStream(CancellationTokenSource caller) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            caller.Cancel();
            return ValueTask.CompletedTask;
        }
    }
}
