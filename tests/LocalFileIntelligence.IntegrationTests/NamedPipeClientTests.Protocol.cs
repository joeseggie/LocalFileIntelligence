using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop;
using LocalFileIntelligence.Desktop.Activity;
using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.WindowsService.Ipc;
using static LocalFileIntelligence.IntegrationTests.NamedPipeEndpointTests;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class NamedPipeClientTests
{
    [WindowsTheory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 1)]
    public async Task ClientUsesTheSelectedMinorRatherThanItsOffer(int selected, int replyMinor)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        IpcProtocolVersion maximum = new(1, 2), pin = new(1, selected);
        await using NamedPipeClient client = peer.CreateClient(Verified with { VersionPolicy = new(maximum) });
        await ConnectToPeerAsync(peer, client, test.Token);
        Task<IpcResponse<OpenSessionResult>> open = client.OpenQuerySessionAsync(test.Token);
        IpcRequest handshake = await peer.ReadAsync(hasSession: false, test.Token);
        Assert.Equal(maximum, handshake.ProtocolVersion);
        await peer.ReplyToHandshakeAsync(handshake, test.Token, pin);
        Assert.NotNull((await open).Result);

        Task<IpcResponse<ListIndexRootsResult>> pending = ListRootsAsync(client, test.Token);
        IpcRequest request = await peer.ReadAsync(hasSession: true, test.Token);
        Assert.Equal(pin, request.ProtocolVersion);
        await peer.ReplyAsync(request, QueryResult(), test.Token, new(1, replyMinor));
        if (selected == replyMinor)
        {
            Assert.Equal(pin, (await pending).ProtocolVersion);
        }
        else
        {
            IpcClientException failure = await FailsAsync(IpcClientFailureKind.ProtocolError, () => pending);
            Assert.Equal(IpcErrorCodes.ProtocolVersionMismatch, failure.ProtocolCode);
            await FailsAsync(IpcClientFailureKind.NotConnected, () => ListRootsAsync(client, test.Token));
            await AssertClosedAsync(peer.Pipe, test.Token);
        }
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandshakeRejectsASelectionAboveTheOfferButPreservesDenial(bool denied)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        await using NamedPipeClient client = peer.CreateClient(Verified with { VersionPolicy = new(new(1, 1)) });
        await ConnectToPeerAsync(peer, client, test.Token);
        Task<IpcResponse<OpenSessionResult>> open = client.OpenQuerySessionAsync(test.Token);
        IpcRequest handshake = await peer.ReadAsync(hasSession: false, test.Token);
        IpcProtocolVersion newer = IpcProtocolVersion.Current;
        if (denied)
        {
            await peer.ReplyAsync(handshake, new PipeReply.Failure(IpcErrorCodes.AccessDenied), test.Token, newer);
            var reply = await open;
            Assert.Equal(newer, reply.ProtocolVersion);
            Assert.Equal(handshake.RequestId, reply.RequestId);
            Assert.Equal(IpcErrorCodes.AccessDenied, Assert.IsType<IpcError>(reply.Error).Code);
        }
        else
        {
            await peer.ReplyToHandshakeAsync(handshake, test.Token, newer);
            IpcClientException failure = await FailsAsync(IpcClientFailureKind.ProtocolError, () => open);
            Assert.Equal(IpcErrorCodes.ProtocolVersionMismatch, failure.ProtocolCode);
        }

        await FailsAsync(IpcClientFailureKind.NotConnected, () => ListRootsAsync(client, test.Token));
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsFact]
    public async Task UnsupportedMinorOperationWritesNothingAndLeavesSessionOpen()
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        IpcProtocolVersion future = IpcProtocolVersion.Current with { Minor = IpcProtocolVersion.Current.Minor + 1 };
        IpcVersionPolicy policy = new(future, new Dictionary<string, int> { [QueryOperations.SearchFiles] = future.Minor });
        await using NamedPipeClient client = peer.CreateClient(Verified with { VersionPolicy = policy });
        await peer.ConnectSessionAsync(client, test.Token);

        await FailsAsync(IpcClientFailureKind.InvalidOperation, () => client.SendAsync<SearchFilesRequest, SearchFilesResult>(
            QueryOperations.SearchFiles, new() { Query = "synthetic" }, test.Token));
        Task<IpcResponse<ListIndexRootsResult>> pending = ListRootsAsync(client, test.Token);
        IpcRequest request = await peer.ReadAsync(hasSession: true, test.Token);
        Assert.Equal(QueryOperations.ListIndexRoots, request.Operation);
        await peer.ReplyAsync(request, QueryResult(), test.Token);
        Assert.NotNull((await pending).Result);
    }

    [WindowsTheory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(2, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    public async Task LegacyPinsStillInteroperateOnBothEndpoints(int serverMinor, int clientMinor)
    {
        IpcProtocolVersion pin = new(1, Math.Min(serverMinor, clientMinor));
        await using Fixture fixture = new(new(
            Query: static (_, _, _) => ValueTask.FromResult(QueryResult()),
            Control: static (_, _, _) => ValueTask.FromResult<PipeReply>(
                new PipeReply.Result<ListManagedRootsResult>(new() { Roots = [], NextAfterRootId = null }))),
            codec: new(VersionPolicy: new(new(1, serverMinor))));
        using CancellationTokenSource test = new(Limit);
        PipeClientHooks hooks = Verified with { VersionPolicy = new(new(1, clientMinor)) };
        await using NamedPipeClient query = NewAdapter(fixture, IpcEndpoint.Query, hooks);
        await using NamedPipeClient control = NewAdapter(fixture, IpcEndpoint.Control, hooks);
        await Task.WhenAll(query.ConnectAsync(test.Token), control.ConnectAsync(test.Token));
        var opening = await query.OpenQuerySessionAsync(test.Token);
        var ownerOpening = await control.OpenControlSessionAsync(test.Token);
        Assert.Equal(pin, opening.ProtocolVersion);
        Assert.Equal(pin, ownerOpening.ProtocolVersion);
        Assert.NotNull(opening.Result);
        Assert.NotNull(ownerOpening.Result);
        if (pin.Minor == 0)
        {
            await FailsAsync(IpcClientFailureKind.InvalidOperation, () => DashboardAsync(control, test.Token));
        }

        await FailsAsync(IpcClientFailureKind.InvalidOperation, () => control.SendAsync<GetOwnerActivityRequest, GetOwnerActivityResult>(
            ControlOperations.GetOwnerActivity, ScanActivityRequest(), test.Token));
        var queryReply = await ListRootsAsync(query, test.Token);
        var controlReply = await ListManagedRootsAsync(control, test.Token);
        Assert.Equal(pin, queryReply.ProtocolVersion);
        Assert.Equal(pin, controlReply.ProtocolVersion);
        Assert.NotNull(queryReply.Result);
        Assert.NotNull(controlReply.Result);
    }

    [WindowsFact]
    public async Task DashboardOnQueryIsRejectedLocallyWithoutWritingAFrame()
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        await using NamedPipeClient client = peer.CreateClient(Verified);
        await peer.ConnectSessionAsync(client, test.Token);
        await FailsAsync(IpcClientFailureKind.InvalidOperation, () => DashboardAsync(client, test.Token));
        Task<IpcResponse<ListIndexRootsResult>> pending = ListRootsAsync(client, test.Token);
        IpcRequest request = await peer.ReadAsync(hasSession: true, test.Token);
        Assert.Equal(QueryOperations.ListIndexRoots, request.Operation);
        await peer.ReplyAsync(request, QueryResult(), test.Token);
        Assert.NotNull((await pending).Result);
    }

    [WindowsFact]
    public async Task DashboardReaderClosesALowerPinWithoutSendingAnOperation()
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Control);
        DashboardStatusReader reader = new(() => peer.CreateClient(Verified));
        Task accepting = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<DashboardReadOutcome> pending = reader.ReadAsync(test.Token);
        await accepting;
        IpcRequest opening = await peer.ReadAsync(hasSession: false, test.Token);
        Assert.Equal(IpcProtocolVersion.Current, opening.ProtocolVersion);
        await peer.ReplyToHandshakeAsync(opening, test.Token, new(1, 0));
        DashboardReadOutcome outcome = await pending.WaitAsync(test.Token);
        Assert.Equal(DashboardReadState.Incompatible, outcome.State);
        Assert.False(outcome.IsTransient);
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsFact]
    public async Task OwnerSettingsClientClosesAnOlderPinWithoutIssuingASave()
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Control);
        OwnerSettingsClient reader = new(() => peer.CreateClient(Verified));
        Task accepting = peer.Pipe.WaitForConnectionAsync(test.Token);
        var saving = reader.SaveAsync(new() { IntervalMinutes = 90, ExpectedRevision = Guid.Empty }, test.Token);
        await accepting;
        IpcRequest opening = await peer.ReadAsync(hasSession: false, test.Token);
        await peer.ReplyToHandshakeAsync(opening, test.Token, new(1, 1));
        Assert.Equal(OwnerSettingsStatus.Incompatible, (await saving).Status);
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsTheory]
    [InlineData(60, true, 75, false, OwnerSettingsStatus.OutcomeUnknown)]
    [InlineData(30, false, 30, true, OwnerSettingsStatus.OutcomeUnknown)]
    [InlineData(null, false, 30, true, OwnerSettingsStatus.OutcomeUnknown)]
    [InlineData(null, false, 60, false, OwnerSettingsStatus.OutcomeUnknown)]
    [InlineData(30, true, 30, true, OwnerSettingsStatus.Ready)]
    [InlineData(null, false, 30, false, OwnerSettingsStatus.Ready)]
    public async Task OwnerSettingsClientRequiresAReplyConsistentWithTheSave(int? requestedMinutes, bool expectDefaultRevision,
        int replyMinutes, bool replyHasDefaultRevision, OwnerSettingsStatus expected)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Control);
        OwnerSettingsClient client = new(() => peer.CreateClient(Verified));
        Task accepting = peer.Pipe.WaitForConnectionAsync(test.Token);
        UpdateLocalSettingsRequest edit = requestedMinutes.HasValue
            ? new() { IntervalMinutes = requestedMinutes, ExpectedRevision = expectDefaultRevision ? Guid.Empty : Guid.NewGuid() }
            : new() { ResetMalformed = true };
        var saving = client.SaveAsync(edit, test.Token);
        await accepting;
        IpcRequest opening = await peer.ReadAsync(hasSession: false, test.Token);
        await peer.ReplyToHandshakeAsync(opening, test.Token);
        IpcRequest request = await peer.ReadAsync(hasSession: true, test.Token);
        Assert.Equal(ControlOperations.UpdateLocalSettings, request.Operation);
        Guid revision = replyHasDefaultRevision ? Guid.Empty : Guid.NewGuid();
        await peer.ReplyAsync(request, new PipeReply.Result<LocalSettingsSnapshot>(new()
        {
            IntervalMinutes = replyMinutes,
            Revision = revision,
        }), test.Token);

        var outcome = await saving.WaitAsync(test.Token);
        Assert.Equal(expected, outcome.Status);
        if (expected == OwnerSettingsStatus.Ready)
        {
            var snapshot = Assert.IsType<LocalSettingsSnapshot>(outcome.Value);
            Assert.Equal((replyMinutes, revision), (snapshot.IntervalMinutes, snapshot.Revision));
        }
        else
        {
            Assert.Null(outcome.Value);
        }
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsTheory]
    [InlineData(null, OwnerSettingsStatus.OutcomeUnknown)]
    [InlineData("other", OwnerSettingsStatus.OutcomeUnknown)]
    [InlineData("FOLDER\\FILE", OwnerSettingsStatus.Ready)]
    public async Task OwnerSettingsClientRequiresExclusionSaveReplyToMatchRequestedRules(string? replyRule,
        OwnerSettingsStatus expected)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Control);
        OwnerSettingsClient client = new(() => peer.CreateClient(Verified));
        Task accepting = peer.Pipe.WaitForConnectionAsync(test.Token);
        ReplaceRootExclusionsRequest edit = new()
        {
            RootId = 9,
            ExpectedPolicyRevision = 5,
            Rules = [new() { RelativePath = "folder/file", Recursive = true }],
        };
        var saving = client.ReplaceExclusionsAsync(edit, test.Token);
        await accepting;
        IpcRequest opening = await peer.ReadAsync(hasSession: false, test.Token);
        await peer.ReplyToHandshakeAsync(opening, test.Token);
        IpcRequest request = await peer.ReadAsync(hasSession: true, test.Token);
        Assert.Equal(ControlOperations.ReplaceRootExclusions, request.Operation);

        await peer.ReplyAsync(request, new PipeReply.Result<ReplaceRootExclusionsResult>(new()
        {
            Snapshot = new()
            {
                RootId = edit.RootId,
                PolicyRevision = edit.ExpectedPolicyRevision + 1,
                Rules = replyRule is null ? [] : [new() { RelativePath = replyRule, Recursive = true }],
            },
            Reconciliation = ExclusionReconciliation.Queued,
        }), test.Token);

        var outcome = await saving.WaitAsync(test.Token);
        Assert.Equal(expected, outcome.Status);
        if (expected == OwnerSettingsStatus.Ready)
        {
            Assert.NotNull(outcome.Value);
        }
        else
        {
            Assert.Null(outcome.Value);
        }
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task OwnerActivityReaderClosesALegacySessionWithoutSendingAnOperation(int minor)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Control);
        OwnerActivityReader reader = new(() => peer.CreateClient(Verified), UnexpectedStartupProbe);
        Task accepting = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<OwnerActivityReadOutcome> pending = reader.ReadAsync(ScanActivityRequest(), test.Token);
        await accepting;
        IpcRequest opening = await peer.ReadAsync(hasSession: false, test.Token);
        Assert.Equal(IpcProtocolVersion.Current, opening.ProtocolVersion);
        await peer.ReplyToHandshakeAsync(opening, test.Token, new(1, minor));
        var outcome = await pending.WaitAsync(test.Token);
        Assert.Equal(OwnerActivityReadState.Incompatible, outcome.State);
        Assert.Null(outcome.Page);
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsTheory]
    [InlineData("matching", OwnerActivityReadState.Ready)]
    [InlineData("filter", OwnerActivityReadState.InvalidMessage)]
    [InlineData("view", OwnerActivityReadState.InvalidMessage)]
    [InlineData("cursor", OwnerActivityReadState.InvalidMessage)]
    public async Task OwnerActivityReaderRequiresMatchingPageEchoAndProgress(string scenario, OwnerActivityReadState expected)
    {
        using CancellationTokenSource test = new(Limit);
        OwnerActivityView view = scenario == "view" ? OwnerActivityView.Jobs : OwnerActivityView.Scans;
        OwnerActivityFilter filter = scenario == "filter" ? OwnerActivityFilter.All : OwnerActivityFilter.RecordedFailures;
        await using Fixture fixture = new(new(Activity: (_, _, _) => ValueTask.FromResult<PipeReply>(
            new PipeReply.Result<GetOwnerActivityResult>(new()
            {
                View = view,
                Filter = filter,
                Unavailable = null,
                Page = new()
                {
                    EvaluatedAt = DateTimeOffset.UnixEpoch,
                    NextBeforeId = scenario == "cursor" ? 9 : filter == OwnerActivityFilter.All ? null : 8,
                    Scans = view == OwnerActivityView.Scans ? [] : null,
                    Jobs = view == OwnerActivityView.Jobs ? [] : null,
                },
            }))));
        OwnerActivityReader reader = new(() => NewAdapter(fixture, IpcEndpoint.Control), UnexpectedStartupProbe);
        OwnerActivityReadOutcome outcome = await reader.ReadAsync(new()
        {
            View = OwnerActivityView.Scans,
            Filter = OwnerActivityFilter.RecordedFailures,
            BeforeId = 9,
            Limit = 1,
        }, test.Token);
        Assert.Equal(expected, outcome.State);
        if (expected == OwnerActivityReadState.Ready)
        {
            Assert.Equal(8, outcome.Page?.NextBeforeId);
        }
        else
        {
            Assert.Null(outcome.Page);
        }
    }

    [WindowsTheory]
    [InlineData(0x10, 1, 13, OwnerActivityReadState.StartupSchemaFailure)]
    [InlineData(0x10, 1, 5, OwnerActivityReadState.StartupPermissionFailure)]
    [InlineData(0x10, 1, 0, OwnerActivityReadState.ServiceUnavailable)]
    [InlineData(0x10, 4, 13, OwnerActivityReadState.ServiceUnavailable)]
    [InlineData(0x10, 2, 13, OwnerActivityReadState.ServiceUnavailable)]
    [InlineData(0x20, 1, 13, OwnerActivityReadState.ServiceUnavailable)]
    [InlineData(0, 0, 0, OwnerActivityReadState.ServiceUnavailable)]
    public async Task OwnerActivityStartupHintIsLimitedToAnInstalledStoppedOwnProcess(
        int type, int state, int code, OwnerActivityReadState expected)
    {
        using CancellationTokenSource test = new(Limit);
        int probes = 0;
        OwnerActivityReader reader = new(() => StartupClient(), _ =>
        {
            probes++;
            return type == 0 ? null : new((uint)type, (uint)state, (uint)code);
        });
        OwnerActivityReadOutcome outcome = await reader.ReadAsync(ScanActivityRequest(), test.Token);
        Assert.Equal(expected, outcome.State);
        Assert.Null(outcome.Page);
        Assert.Equal(1, probes);
    }

    [WindowsTheory]
    [InlineData("foreground", OwnerActivityReadState.ServiceUnavailable)]
    [InlineData("access", OwnerActivityReadState.AccessDenied)]
    [InlineData("identity", OwnerActivityReadState.IdentityUnverified)]
    public async Task OwnerActivityDoesNotProbeScmForOtherConnectionFailures(string scenario, OwnerActivityReadState expected)
    {
        using CancellationTokenSource test = new(Limit);
        OwnerActivityReader reader = new(() => scenario switch
        {
            "foreground" => StartupClient(Guid.NewGuid()),
            "access" => new(CurrentOwner(), IpcEndpoint.Control, null, new PipeClientHooks(
                ConnectPipe: static (_, _) => Task.FromException(new UnauthorizedAccessException("synthetic access failure")))),
            _ => new(CurrentOwner(), IpcEndpoint.Control, null, new PipeClientHooks(ConnectPipe: static (_, _) => Task.CompletedTask,
                VerifyServer: static (_, _, _) => ValueTask.FromResult(PipeServerVerification.Unavailable))),
        }, UnexpectedStartupProbe);
        Assert.Equal(expected, (await reader.ReadAsync(ScanActivityRequest(), test.Token)).State);
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerActivityDoesNotProbeScmForHandshakeOrRequestDeadlines(bool requestDeadline)
    {
        using CancellationTokenSource test = new(Limit);
        SecurityIdentifier syntheticOwner = new(FormattableString.Invariant(
            $"S-1-0-{Random.Shared.Next()}-{Random.Shared.Next()}-{Random.Shared.Next()}"));
        using Peer peer = new(IpcEndpoint.Control, syntheticInstalledOwner: syntheticOwner);
        TestClock clock = new();
        OwnerActivityReader reader = new(() => peer.CreateClient(Verified with
        {
            Clock = clock,
            HandshakeBudget = Budget,
            RequestBudget = Budget,
        }), UnexpectedStartupProbe);
        Task accepting = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<OwnerActivityReadOutcome> pending = reader.ReadAsync(ScanActivityRequest(), test.Token);
        await accepting;
        IpcRequest handshake = await peer.ReadAsync(hasSession: false, test.Token);
        Assert.Equal(ControlOperations.OpenSession, handshake.Operation);
        if (requestDeadline)
        {
            await peer.ReplyToHandshakeAsync(handshake, test.Token);
            Assert.Equal(ControlOperations.GetOwnerActivity, (await peer.ReadAsync(hasSession: true, test.Token)).Operation);
        }

        Assert.False(pending.IsCompleted);
        clock.Advance(Budget);
        OwnerActivityReadOutcome outcome = await pending.WaitAsync(test.Token);
        Assert.Equal(OwnerActivityReadState.TimedOut, outcome.State);
        Assert.Null(outcome.Page);
    }

    [WindowsFact]
    public async Task OwnerActivityDiscardsStartupHintOnCancellation()
    {
        using CancellationTokenSource test = new(Limit);
        OwnerActivityReader reader = new(() => StartupClient(), _ =>
        {
            test.Cancel();
            return new(0x10, 1, 13);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(ScanActivityRequest(), test.Token));
    }

    [WindowsFact]
    public async Task ActivityDoesNotConnectOrProbeWhileAStalledDashboardPollHoldsTheReadSlot()
    {
        using CancellationTokenSource test = new(Limit);
        TaskCompletionSource polling = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource admissionTimer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestClock clock = new() { TimerCreated = due => { if (due == TimeSpan.FromSeconds(2)) { admissionTimer.TrySetResult(); } } };
        OwnerControlAdmission admission = new();
        await using DashboardRefreshController dashboard = new(async token =>
        {
            polling.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new(DashboardReadState.ServiceNotReachable);
        }, clock, RunInline, admission, new());
        Channel<ActivityState> states = Channel.CreateUnbounded<ActivityState>();
        int clients = 0, probes = 0;
        OwnerActivityReader reader = new(() =>
        {
            Interlocked.Increment(ref clients);
            return StartupClient();
        }, _ =>
        {
            Interlocked.Increment(ref probes);
            return new(0x10, 1, 13);
        });
        await using ActivityController activity = new(reader.ReadAsync, clock, RunInline, admission);
        activity.StateChanged += state => { if (!state.IsLoading) { states.Writer.TryWrite(state); } };
        dashboard.SetVisible(true);
        await polling.Task.WaitAsync(test.Token);
        activity.SetVisible(true);
        await admissionTimer.Task.WaitAsync(test.Token);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(OwnerActivityReadState.Busy, (await states.Reader.ReadAsync(test.Token)).Outcome?.State);
        Assert.Equal(0, Volatile.Read(ref clients));
        Assert.Equal(0, Volatile.Read(ref probes));
        await dashboard.DisposeAsync();
        activity.RetryConnection();
        ActivityState startup = await states.Reader.ReadAsync(test.Token);
        Assert.Equal(OwnerActivityReadState.StartupSchemaFailure, startup.Outcome?.State);
        Assert.Contains("Last reported", startup.StatusText, StringComparison.Ordinal);
        Assert.Equal(1, Volatile.Read(ref clients));
        Assert.Equal(1, Volatile.Read(ref probes));

        static bool RunInline(Action action)
        {
            action();
            return true;
        }
    }

    private static GetOwnerActivityRequest ScanActivityRequest() => new()
    {
        View = OwnerActivityView.Scans,
        Filter = OwnerActivityFilter.All,
    };

    private static NamedPipeClient StartupClient(Guid? foreground = null) =>
        new(CurrentOwner(), IpcEndpoint.Control, foreground, new PipeClientHooks(
            ConnectPipe: static (_, _) => Task.FromException(new IOException("synthetic unavailable endpoint"))));

    private static ServiceStartupStatus? UnexpectedStartupProbe(CancellationToken _) =>
        throw new InvalidOperationException("The startup probe must not run.");

    [WindowsTheory]
    [InlineData("missing-sid", DashboardReadState.ClientStateError)]
    [InlineData("factory-argument", DashboardReadState.ClientStateError)]
    [InlineData("unverified", DashboardReadState.IdentityUnverified)]
    [InlineData("capability", DashboardReadState.CapabilityUnavailable)]
    public async Task DashboardReaderFailsClosedBeforeSendingCredentials(string scenario, DashboardReadState expected)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Control);
        DashboardStatusReader reader = new(() => scenario switch
        {
            "missing-sid" => null,
            "factory-argument" => throw new ArgumentException("synthetic factory failure"),
            "unverified" => peer.CreateClient(Verified with
            {
                VerifyServer = static (_, _, _) => ValueTask.FromResult(PipeServerVerification.Unavailable),
            }),
            _ => peer.CreateClient(Verified with { ReadCapability = null }),
        });
        Task? accepting = scenario is "unverified" or "capability" ? peer.Pipe.WaitForConnectionAsync(test.Token) : null;
        DashboardReadOutcome outcome = await reader.ReadAsync(test.Token);
        Assert.Equal(expected, outcome.State);
        Assert.False(outcome.IsTransient);
        Assert.Null(outcome.Snapshot);
        if (accepting is not null)
        {
            await accepting;
            await AssertClosedAsync(peer.Pipe, test.Token);
        }
    }

    [WindowsTheory]
    [InlineData(ServicePhase.Starting, DashboardStatusIssue.NotReady, DashboardServicePhase.Starting,
        DashboardSnapshotIssue.NotReady, DashboardReadState.Starting, true)]
    [InlineData(ServicePhase.Migrating, DashboardStatusIssue.NotReady, DashboardServicePhase.Migrating,
        DashboardSnapshotIssue.NotReady, DashboardReadState.Starting, true)]
    [InlineData(ServicePhase.Recovering, DashboardStatusIssue.NotReady, DashboardServicePhase.Recovering,
        DashboardSnapshotIssue.NotReady, DashboardReadState.Starting, true)]
    [InlineData(ServicePhase.Stopping, DashboardStatusIssue.Stopping, DashboardServicePhase.Stopping,
        DashboardSnapshotIssue.Stopping, DashboardReadState.Stopping, true)]
    [InlineData(ServicePhase.Indexing, DashboardStatusIssue.Busy, DashboardServicePhase.Indexing,
        DashboardSnapshotIssue.Busy, DashboardReadState.StatusBusy, true)]
    [InlineData(ServicePhase.Idle, DashboardStatusIssue.Deadline, DashboardServicePhase.Idle,
        DashboardSnapshotIssue.Deadline, DashboardReadState.CountsDeadline, true)]
    [InlineData(ServicePhase.Idle, DashboardStatusIssue.Unreadable, DashboardServicePhase.Idle,
        DashboardSnapshotIssue.Unreadable, DashboardReadState.StatusUnreadable, false)]
    [InlineData(ServicePhase.Stopped, DashboardStatusIssue.ServiceUnavailable, null,
        null, DashboardReadState.StatusUnreadable, false)]
    public async Task DashboardReaderReportsPhaseOnlyHealthResults(ServicePhase servicePhase, DashboardStatusIssue issue,
        DashboardServicePhase? phase, DashboardSnapshotIssue? wireIssue, DashboardReadState expected, bool transient)
    {
        using CancellationTokenSource test = new(Limit);
        DashboardStatusHandler handler = new(new UnavailableDashboardQueries(new(new(servicePhase), issue, Guid.NewGuid())));
        TaskCompletionSource<PipeReply> served = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Fixture fixture = new(new(Dashboard: async (context, request, token) =>
        {
            PipeReply reply = await handler.ReadAsync(context, request, token);
            served.SetResult(reply);
            return reply;
        }));
        DashboardStatusReader reader = new(() => NewAdapter(fixture, IpcEndpoint.Control));

        DashboardReadOutcome outcome = await reader.ReadAsync(test.Token);
        Assert.Equal(expected, outcome.State);
        Assert.Equal(transient, outcome.IsTransient);
        Assert.Equal(phase, outcome.Phase);
        Assert.Null(outcome.Snapshot);
        PipeReply wireReply = await served.Task.WaitAsync(test.Token);
        if (wireIssue is { } reason)
        {
            GetDashboardStatusResult result = Assert.IsType<PipeReply.Result<GetDashboardStatusResult>>(wireReply).Value;
            Assert.Equal(reason, result.SnapshotUnavailable);
            Assert.Null(outcome.CorrelationId);
        }
        else
        {
            Assert.Equal(new PipeReply.Failure(IpcErrorCodes.ServiceUnavailable), wireReply);
            Assert.NotEqual(Guid.Empty, Assert.IsType<Guid>(outcome.CorrelationId));
        }
    }

    [WindowsTheory]
    [InlineData(IpcErrorCodes.IndexBusy, true, DashboardReadState.StatusBusy, true)]
    [InlineData(IpcErrorCodes.IndexBusy, false, DashboardReadState.StatusUnreadable, false)]
    [InlineData(IpcErrorCodes.AccessDenied, false, DashboardReadState.AccessDenied, false)]
    [InlineData(IpcErrorCodes.UnknownOperation, false, DashboardReadState.Incompatible, false)]
    [InlineData(IpcErrorCodes.ProtocolVersionMismatch, false, DashboardReadState.Incompatible, false)]
    [InlineData(IpcErrorCodes.InvalidRequest, false, DashboardReadState.InvalidMessage, false)]
    [InlineData(IpcErrorCodes.SizeLimitExceeded, false, DashboardReadState.InvalidMessage, false)]
    public async Task DashboardReaderDistinguishesControlErrors(string code, bool retryable, DashboardReadState expected, bool transient)
    {
        using CancellationTokenSource test = new(Limit);
        await using Fixture fixture = new(new(Dashboard: (_, _, _) => ValueTask.FromResult<PipeReply>(new PipeReply.Failure(code, retryable))));
        DashboardStatusReader reader = new(() => NewAdapter(fixture, IpcEndpoint.Control));

        DashboardReadOutcome outcome = await reader.ReadAsync(test.Token);
        Assert.Equal(expected, outcome.State);
        Assert.Equal(transient, outcome.IsTransient);
        Assert.Null(outcome.Phase);
        Assert.Null(outcome.Snapshot);
        Assert.NotEqual(Guid.Empty, Assert.IsType<Guid>(outcome.CorrelationId));
    }

    [WindowsTheory]
    [InlineData(false, DashboardReadState.ServiceBusyOrUnavailable)]
    [InlineData(true, DashboardReadState.AccessDenied)]
    public async Task DashboardReaderDistinguishesMissingAndDeniedConnections(bool denied, DashboardReadState expected)
    {
        using CancellationTokenSource test = new(Limit);
        TaskCompletionSource<TimeSpan> timer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestClock clock = new() { TimerCreated = due => timer.TrySetResult(due) };
        PipeClientHooks hooks = Verified with { Clock = clock, ConnectBudget = Budget };
        if (denied)
        {
            hooks = hooks with { ConnectPipe = static (_, _) => Task.FromException(new UnauthorizedAccessException()) };
        }

        DashboardStatusReader reader = new(() => new(CurrentOwner(), IpcEndpoint.Control, Guid.NewGuid(), hooks));
        Task<DashboardReadOutcome> pending = reader.ReadAsync(test.Token);
        if (!denied)
        {
            Assert.Equal(Budget, await timer.Task.WaitAsync(test.Token));
            Assert.False(pending.IsCompleted);
            clock.Advance(Budget);
        }

        DashboardReadOutcome outcome = await pending.WaitAsync(test.Token);
        Assert.Equal(expected, outcome.State);
        Assert.Equal(!denied, outcome.IsTransient);
        Assert.Null(outcome.Phase);
        Assert.Null(outcome.Snapshot);
        Assert.Null(outcome.CorrelationId);
    }

    [WindowsTheory]
    [InlineData("disconnect", DashboardReadState.ServiceNotReachable, true)]
    [InlineData("client-deadline", DashboardReadState.TimedOut, true)]
    [InlineData("malformed-response", DashboardReadState.InvalidMessage, false)]
    [InlineData("unknown-error", DashboardReadState.UnexpectedResponse, false)]
    public async Task DashboardReaderDistinguishesFailureAfterTheReadIsSent(string scenario, DashboardReadState expected, bool transient)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Control);
        TestClock clock = new();
        DashboardStatusReader reader = new(() => peer.CreateClient(Verified with { Clock = clock, RequestBudget = Budget }));
        Task accepting = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<DashboardReadOutcome> pending = reader.ReadAsync(test.Token);
        await accepting;
        await peer.ReplyToHandshakeAsync(await peer.ReadAsync(hasSession: false, test.Token), test.Token);
        IpcRequest request = await peer.ReadAsync(hasSession: true, test.Token);
        Assert.Equal(ControlOperations.GetDashboardStatus, request.Operation);

        Guid? correlation = null;
        switch (scenario)
        {
            case "disconnect":
                peer.Pipe.Dispose();
                break;
            case "client-deadline":
                clock.Advance(Budget);
                break;
            case "malformed-response":
                await IpcFrames.WriteAsync(peer.Pipe, "{}"u8.ToArray(), test.Token);
                break;
            case "unknown-error":
                correlation = Guid.NewGuid();
                byte[] body = Encoding.UTF8.GetBytes($$$"""
                    {"protocolVersion":{"major":{{{request.ProtocolVersion.Major}}},"minor":{{{request.ProtocolVersion.Minor}}}},
                    "requestId":"{{{request.RequestId:D}}}","error":{"code":"FUTURE_FAILURE","message":"Synthetic peer detail.",
                    "retryable":true,"correlationId":"{{{correlation:D}}}"}}
                    """);
                await IpcFrames.WriteAsync(peer.Pipe, body, test.Token);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        DashboardReadOutcome outcome = await pending.WaitAsync(test.Token);
        Assert.Equal(expected, outcome.State);
        Assert.Equal(transient, outcome.IsTransient);
        Assert.Null(outcome.Phase);
        Assert.Null(outcome.Snapshot);
        Assert.Equal(correlation, outcome.CorrelationId);
    }

    private sealed class UnavailableDashboardQueries(DashboardStatusResult.Unavailable status) : IServiceHealthQueries
    {
        public ServiceLifecycle GetLifecycle() => status.Lifecycle;

        public Task<IndexStatusResult> GetIndexStatusAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<DashboardStatusResult> GetDashboardStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult<DashboardStatusResult>(status);
    }

    [WindowsFact]
    public async Task DashboardReaderTreatsTheLegacyServerControlDeadlineAsATransientReadFailure()
    {
        TestClock serverClock = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<IpcError> wire = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PipeServerTiming timing = PipeServerTiming.Default with { Control = TimeSpan.FromSeconds(4) };
        await using Fixture fixture = new(new(Dashboard: SlowAsync), timing, serverClock,
            codec: new(WriteRejection: (rejection, endpoint, correlation, version, policy) =>
            {
                byte[] encoded = IpcJson.WriteRejection(rejection, endpoint, correlation, version, policy);
                var response = IpcJson.ReadResponse<GetDashboardStatusResult>(
                    encoded, endpoint, ControlOperations.GetDashboardStatus, rejection.RequestId.GetValueOrDefault());
                wire.TrySetResult(Assert.IsType<IpcError>(response.Error));
                return encoded;
            }));
        using CancellationTokenSource test = new(Limit);
        DashboardStatusReader reader = new(() => NewAdapter(fixture, IpcEndpoint.Control, Verified with { Clock = new TestClock() }));
        Task<DashboardReadOutcome> pending = reader.ReadAsync(test.Token);
        try
        {
            await entered.Task.WaitAsync(test.Token);
            serverClock.Advance(timing.Control);
            DashboardReadOutcome failure = await pending.WaitAsync(test.Token);
            Assert.Equal(DashboardReadState.TimedOut, failure.State);
            Assert.True(failure.IsTransient);
            IpcError error = await wire.Task.WaitAsync(test.Token);
            Assert.Equal(IpcErrorCodes.ControlTimeout, error.Code);
            Assert.False(error.Retryable);
            Assert.Equal(error.CorrelationId, failure.CorrelationId);
        }
        finally
        {
            serverClock.Advance(timing.TerminalWrite);
            release.TrySetResult();
        }

        async ValueTask<PipeReply> SlowAsync(PipeRequestContext _, IpcRequest request, CancellationToken __)
        {
            Assert.Equal(ControlOperations.GetDashboardStatus, request.Operation);
            entered.SetResult();
            await release.Task;
            return new PipeReply.Failure(IpcErrorCodes.ServiceUnavailable);
        }
    }

    [WindowsTheory]
    [InlineData("cancel", false)]
    [InlineData("disconnect", false)]
    [InlineData("client-deadline", false)]
    [InlineData("cancel", true)]
    [InlineData("disconnect", true)]
    [InlineData("client-deadline", true)]
    public async Task IssuedOwnerReadNeverHasAnUnknownMutationOutcome(string scenario, bool activity)
    {
        using CancellationTokenSource test = new(Limit);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        using Peer peer = new(IpcEndpoint.Control);
        TestClock clock = new();
        await using NamedPipeClient client = peer.CreateClient(Verified with { Clock = clock, RequestBudget = Budget });
        await peer.ConnectSessionAsync(client, test.Token);
        Task pending = activity
            ? client.SendAsync<GetOwnerActivityRequest, GetOwnerActivityResult>(ControlOperations.GetOwnerActivity, ScanActivityRequest(), caller.Token)
            : DashboardAsync(client, caller.Token);
        string operation = activity ? ControlOperations.GetOwnerActivity : ControlOperations.GetDashboardStatus;
        Assert.Equal(operation, (await peer.ReadAsync(hasSession: true, test.Token)).Operation);
        if (scenario == "cancel")
        {
            await caller.CancelAsync();
            Assert.Equal(caller.Token, (await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(test.Token))).CancellationToken);
        }
        else
        {
            IpcClientFailureKind expected;
            if (scenario == "disconnect")
            {
                peer.Pipe.Dispose();
                expected = IpcClientFailureKind.Disconnected;
            }
            else
            {
                clock.Advance(Budget);
                expected = IpcClientFailureKind.RequestDeadline;
            }

            Assert.False((await FailsAsync(expected, () => pending)).OutcomeUnknown);
        }
    }

    private static Task<IpcResponse<GetDashboardStatusResult>> DashboardAsync(NamedPipeClient client, CancellationToken token) =>
        client.SendAsync<GetDashboardStatusRequest, GetDashboardStatusResult>(ControlOperations.GetDashboardStatus, new(), token);

    [WindowsTheory]
    [InlineData(IpcEndpoint.Query, 4)]
    [InlineData(IpcEndpoint.Control, 2)]
    public async Task CallerCancellationReachesServerBeforeDeadlineAndKeepsSlotUntilDrain(IpcEndpoint endpoint, int slots)
    {
        Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();
        TimeSpan interval = PipeServerTiming.Default.PeerProbe;
        TestClock clock = new() { TimerCreated = due => timers.Writer.TryWrite(due) };
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0, attemptedErrors = 0, finished = 0;
        await using Fixture fixture = new(new(Query: HandleAsync, Control: HandleAsync), clock: clock,
            codec: new(WriteRejection: (rejection, pipe, correlation, version, policy) =>
            {
                Interlocked.Increment(ref attemptedErrors);
                return IpcJson.WriteRejection(rejection, pipe, correlation, version, policy);
            }));
        using CancellationTokenSource test = new(Limit);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        await using NamedPipeClient client = NewAdapter(fixture, endpoint, Verified);
        List<NamedPipeClientStream> occupied = [];
        try
        {
            for (int i = 1; i < slots; ++i)
            {
                occupied.Add(await fixture.ConnectAsync(endpoint, test.Token));
            }

            await client.ConnectAsync(test.Token);
            Guid initial = await OpenClientAsync();
            while (timers.Reader.TryRead(out _))
            {
            }

            Task pending = endpoint == IpcEndpoint.Query ? ListRootsAsync(client, caller.Token)
                : client.SendAsync<RootIdRequest, RemoveRootResult>(ControlOperations.RemoveRoot, new() { RootId = 1 }, caller.Token);
            await entered.Task.WaitAsync(test.Token);
            while (await timers.Reader.ReadAsync(test.Token) != interval)
            {
            }

            await caller.CancelAsync();
            OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(test.Token));
            Assert.Equal(caller.Token, error.CancellationToken);
            if (endpoint == IpcEndpoint.Control)
            {
                Assert.True(Assert.IsType<IpcControlCanceledException>(error).OutcomeUnknown);
            }
            else
            {
                Assert.IsType<OperationCanceledException>(error);
            }

            clock.Advance(interval);
            PipeObservation failure = await fixture.NextAsync(test.Token);
            Assert.Equal(PipeReason.ConnectionFailed, failure.Reason);
            Assert.True(WindowsPipeHandles.IsDisconnected(failure.NativeError));
            await cancelled.Task.WaitAsync(test.Token);
            using NamedPipeClientStream waiting = NewClient(fixture.Names, endpoint);
            await Assert.ThrowsAsync<TimeoutException>(() => waiting.ConnectAsync(100, test.Token));

            release.TrySetResult();
            await client.ConnectAsync(test.Token);
            Assert.NotEqual(initial, await OpenClientAsync());
            Assert.Equal(1, Volatile.Read(ref finished));
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Equal(0, Volatile.Read(ref attemptedErrors));
            Assert.False(fixture.HasPendingObservation);
        }
        finally
        {
            release.TrySetResult();
            occupied.ForEach(static pipe => pipe.Dispose());
        }

        async Task<Guid> OpenClientAsync() => endpoint == IpcEndpoint.Query
            ? Assert.IsType<OpenSessionResult>((await client.OpenQuerySessionAsync(test.Token)).Result).SessionId
            : Assert.IsType<OpenControlSessionResult>((await client.OpenControlSessionAsync(test.Token)).Result).SessionId;

        async ValueTask<PipeReply> HandleAsync(PipeRequestContext _, IpcRequest __, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            using CancellationTokenRegistration registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
            Interlocked.Increment(ref finished);
            return endpoint == IpcEndpoint.Query ? QueryResult()
                : new PipeReply.Result<RemoveRootResult>(new() { RootId = 1 }) { Committed = true };
        }
    }

    [WindowsFact]
    public async Task RootManagementClientPreservesLocalPayloadProtocolCode()
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Control);
        RootManagementClient client = new(() => peer.CreateClient(Verified));
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<RootControlOutcome<ManagedRoot>> pending = client.EnrollAsync(
            new() { SelectedPath = new string('\u4e00', 24_000) }, test.Token);
        await accept;
        IpcRequest handshake = await peer.ReadAsync(hasSession: false, test.Token);
        await peer.ReplyToHandshakeAsync(handshake, test.Token);

        RootControlOutcome<ManagedRoot> outcome = await pending.WaitAsync(test.Token);

        Assert.Equal(RootControlState.Rejected, outcome.State);
        Assert.Equal(IpcErrorCodes.SizeLimitExceeded, outcome.Code);
        Assert.Null(outcome.CorrelationId);
        Assert.True(outcome.Authenticated);
    }

    [WindowsFact]
    public async Task RootManagementClientMapsListControlTimeoutToTimedOut()
    {
        using Peer peer = new(IpcEndpoint.Control);
        RootControlOutcome<ListManagedRootsResult> outcome = await CompleteRootControlCallAsync(peer,
            (client, token) => client.ListAsync(new(), token), ControlOperations.ListManagedRoots,
            new PipeReply.Failure(IpcErrorCodes.ControlTimeout));

        Assert.Equal(RootControlState.TimedOut, outcome.State);
        Assert.NotNull(outcome.CorrelationId);
        Assert.True(outcome.Authenticated);
    }

    [WindowsFact]
    public async Task RootManagementClientMapsMutationControlTimeoutToUncertain()
    {
        using Peer peer = new(IpcEndpoint.Control);
        RootControlOutcome<RemoveRootResult> outcome = await CompleteRootControlCallAsync(peer,
            (client, token) => client.RemoveAsync(new() { RootId = 7 }, token), ControlOperations.RemoveRoot,
            new PipeReply.Failure(IpcErrorCodes.ControlTimeout));

        Assert.Equal(RootControlState.Uncertain, outcome.State);
        Assert.NotNull(outcome.CorrelationId);
        Assert.True(outcome.Authenticated);
    }

    [WindowsFact]
    public async Task RootManagementClientMapsHandshakeVersionMismatchToIncompatible()
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Control);
        RootManagementClient client = new(() => peer.CreateClient(Verified));
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<RootControlOutcome<ListManagedRootsResult>> pending = client.ListAsync(new(), test.Token);
        await accept;
        IpcRequest handshake = await peer.ReadAsync(hasSession: false, test.Token);
        await peer.ReplyAsync(handshake, new PipeReply.Failure(IpcErrorCodes.ProtocolVersionMismatch), test.Token);

        RootControlOutcome<ListManagedRootsResult> outcome = await pending.WaitAsync(test.Token);

        Assert.Equal(RootControlState.Incompatible, outcome.State);
        Assert.NotNull(outcome.CorrelationId);
        Assert.False(outcome.Authenticated);
    }

    [WindowsFact]
    public async Task RootManagementClientMapsUnavailableConnectionToOffline()
    {
        using Peer peer = new(IpcEndpoint.Control);
        RootManagementClient client = new(() => peer.CreateClient(Verified with
        {
            ConnectPipe = static (_, _) => Task.FromException(new IOException("synthetic connection failure")),
        }));

        RootControlOutcome<ListManagedRootsResult> outcome = await client.ListAsync(new(), CancellationToken.None);

        Assert.Equal(RootControlState.Offline, outcome.State);
        Assert.False(outcome.Authenticated);
    }

    [WindowsFact]
    public async Task RootManagementClientMapsCancellationAfterMutationIssueToUncertain()
    {
        using CancellationTokenSource test = new(Limit);
        using CancellationTokenSource caller = new();
        using Peer peer = new(IpcEndpoint.Control);
        RootManagementClient client = new(() => peer.CreateClient(Verified));
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<RootControlOutcome<RemoveRootResult>> pending =
            client.RemoveAsync(new() { RootId = 7 }, caller.Token);
        await accept;
        IpcRequest handshake = await peer.ReadAsync(hasSession: false, test.Token);
        await peer.ReplyToHandshakeAsync(handshake, test.Token);
        IpcRequest mutation = await peer.ReadAsync(hasSession: true, test.Token);
        Assert.Equal(ControlOperations.RemoveRoot, mutation.Operation);

        caller.Cancel();
        RootControlOutcome<RemoveRootResult> outcome = await pending.WaitAsync(test.Token);

        Assert.Equal(RootControlState.Uncertain, outcome.State);
        Assert.True(outcome.Authenticated);
    }

    [WindowsFact]
    public async Task RootManagementClientMapsUnknownMutationOutcomeToUncertain()
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Control);
        RootManagementClient client = new(() => peer.CreateClient(Verified));
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<RootControlOutcome<RemoveRootResult>> pending =
            client.RemoveAsync(new() { RootId = 7 }, test.Token);
        await accept;
        IpcRequest handshake = await peer.ReadAsync(hasSession: false, test.Token);
        await peer.ReplyToHandshakeAsync(handshake, test.Token);
        IpcRequest mutation = await peer.ReadAsync(hasSession: true, test.Token);
        Assert.Equal(ControlOperations.RemoveRoot, mutation.Operation);
        peer.Pipe.Dispose();

        RootControlOutcome<RemoveRootResult> outcome = await pending.WaitAsync(test.Token);

        Assert.Equal(RootControlState.Uncertain, outcome.State);
        Assert.True(outcome.Authenticated);
    }

    private static async Task<RootControlOutcome<TResult>> CompleteRootControlCallAsync<TResult>(
        Peer peer,
        Func<RootManagementClient, CancellationToken, Task<RootControlOutcome<TResult>>> invoke,
        string expectedOperation, PipeReply reply)
        where TResult : class
    {
        using CancellationTokenSource test = new(Limit);
        RootManagementClient client = new(() => peer.CreateClient(Verified));
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<RootControlOutcome<TResult>> pending = invoke(client, test.Token);
        await accept;
        IpcRequest handshake = await peer.ReadAsync(hasSession: false, test.Token);
        await peer.ReplyToHandshakeAsync(handshake, test.Token);
        IpcRequest request = await peer.ReadAsync(hasSession: true, test.Token);
        Assert.Equal(expectedOperation, request.Operation);
        await peer.ReplyAsync(request, reply, test.Token);
        return await pending.WaitAsync(test.Token);
    }

    private static async Task ConnectToPeerAsync(Peer peer, NamedPipeClient client, CancellationToken token)
    {
        Task accept = peer.Pipe.WaitForConnectionAsync(token);
        await client.ConnectAsync(token);
        await accept;
    }
}
