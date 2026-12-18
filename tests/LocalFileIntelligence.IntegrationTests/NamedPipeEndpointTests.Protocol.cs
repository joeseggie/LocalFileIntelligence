using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.WindowsService.Ipc;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class NamedPipeEndpointTests
{
    [WindowsTheory]
    [InlineData(IpcEndpoint.Query, 1, 0, false)]
    [InlineData(IpcEndpoint.Control, 1, 0, false)]
    [InlineData(IpcEndpoint.Query, 1, 3, true)]
    [InlineData(IpcEndpoint.Control, 1, 3, true)]
    [InlineData(IpcEndpoint.Query, 2, 0, false)]
    [InlineData(IpcEndpoint.Control, 2, 0, false)]
    public async Task AuthenticatedHandshakeSelectsCurrentAndRejectsDriftBeforeDispatch(
        IpcEndpoint endpoint, int major, int minor, bool reopen)
    {
        int calls = 0, binds = 0;
        FixturePipeAuthorizationReader store = new();
        await using Fixture fixture = new(new(Counted, Counted), reader: store,
            hooks: new(Bound: _ => Interlocked.Increment(ref binds)));
        using CancellationTokenSource test = new(Limit);
        using NamedPipeClientStream client = await fixture.ConnectAsync(endpoint, test.Token);
        Guid session = await OpenAsync(client, endpoint, test.Token, new(1, 3));
        Guid initial = await SendRequestAsync(client, endpoint, test.Token);
        Assert.Equal((IpcProtocolVersion.Current, null), await ReadListReplyAsync(client, endpoint, initial, test.Token));
        int reads = store.Reads;

        string operation = reopen ? HandshakeOperation(endpoint) : ListOperation(endpoint);
        Guid id = await SendRawAsync(client, new(major, minor), operation, """{"future":true}""", test.Token);
        (IpcProtocolVersion version, IpcError? error) = await ReadListReplyAsync(client, endpoint, id, test.Token);
        Assert.Equal(IpcProtocolVersion.Current, version);
        IpcError mismatch = Assert.IsType<IpcError>(error);
        Assert.Equal(IpcErrorCodes.ProtocolVersionMismatch, mismatch.Code);
        Assert.False(mismatch.Retryable);
        Assert.NotEqual(id, mismatch.CorrelationId);
        PipeObservation failure = await fixture.NextAsync(test.Token);
        Assert.Equal(PipeReason.VersionMismatch, failure.Reason);
        Assert.Equal(mismatch.CorrelationId, failure.CorrelationId);
        await AssertClosedAsync(client, test.Token);
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(1, store.Finds);
        Assert.Equal(reads, store.Reads);
        using NamedPipeClientStream next = await fixture.ConnectAsync(endpoint, test.Token);
        Assert.NotEqual(session, await OpenAsync(next, endpoint, test.Token));
        Assert.Equal(1, Volatile.Read(ref binds));

        ValueTask<PipeReply> Counted(PipeRequestContext context, IpcRequest _, CancellationToken __)
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult(context.Endpoint == IpcEndpoint.Query ? QueryResult() : ControlResult());
        }
    }

    [WindowsTheory]
    [InlineData(IpcEndpoint.Query, 0)]
    [InlineData(IpcEndpoint.Query, 1)]
    [InlineData(IpcEndpoint.Control, 0)]
    [InlineData(IpcEndpoint.Control, 1)]
    public async Task LowerMinorPinsBothSuccessAndHandlerError(IpcEndpoint endpoint, int minor)
    {
        int calls = 0;
        IpcProtocolVersion pin = new(1, minor);
        await using Fixture fixture = new(new(Handle, Handle), codec: new(VersionPolicy: new(new(1, 2))));
        using CancellationTokenSource test = new(Limit);
        using NamedPipeClientStream client = await fixture.ConnectAsync(endpoint, test.Token);
        await OpenAsync(client, endpoint, test.Token, pin, pin);
        Guid success = await SendRequestAsync(client, endpoint, test.Token, pin);
        Assert.Equal((pin, null), await ReadListReplyAsync(client, endpoint, success, test.Token));
        Guid fail = await SendRequestAsync(client, endpoint, test.Token, pin);
        (IpcProtocolVersion version, IpcError? error) = await ReadListReplyAsync(client, endpoint, fail, test.Token);
        Assert.Equal(pin, version);
        Assert.Equal(IpcErrorCodes.ServiceUnavailable, Assert.IsType<IpcError>(error).Code);

        ValueTask<PipeReply> Handle(PipeRequestContext context, IpcRequest _, CancellationToken __) =>
            ValueTask.FromResult(Interlocked.Increment(ref calls) == 1
                ? context.Endpoint == IpcEndpoint.Query ? QueryResult() : ControlResult()
                : new PipeReply.Failure(IpcErrorCodes.ServiceUnavailable));
    }

    [WindowsTheory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task OversizedControlResultUsesThePinOrClosesAfterCommit(int minor, bool committed)
    {
        string path = @"C:\" + new string('x', 32_760);
        ManagedRoot[] roots = Enumerable.Range(1, 32).Select(id => new ManagedRoot
        {
            RootId = id,
            CanonicalPath = path,
            DisplayName = "Synthetic root",
            Enabled = false,
            Status = RootStatus.Pending,
            PolicyRevision = 1,
            IndexRevision = 0,
            LastScanAt = null,
        }).ToArray();
        // Use the listing as a synthetic large reply to exercise the commit marker.
        var result = new PipeReply.Result<ListManagedRootsResult>(new() { Roots = roots, NextAfterRootId = null })
        { Committed = committed };
        TaskCompletionSource<Guid> requestCorrelation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Fixture fixture = new(new(Control: (_, _, _) => ValueTask.FromResult<PipeReply>(result)),
            codec: new(ReadRequest: ReadRequest, VersionPolicy: new(new(1, 2))));
        using CancellationTokenSource test = new(Limit);
        using NamedPipeClientStream client = await fixture.ConnectAsync(IpcEndpoint.Control, test.Token);
        IpcProtocolVersion pin = new(1, minor);
        await OpenAsync(client, IpcEndpoint.Control, test.Token, pin, pin);
        Guid id = await SendRequestAsync(client, IpcEndpoint.Control, test.Token, pin);
        if (committed)
        {
            await AssertClosedAsync(client, test.Token);
            PipeObservation observation = await fixture.NextAsync(test.Token);
            Assert.Equal(PipeReason.InvalidReply, observation.Reason);
            Assert.Equal(await requestCorrelation.Task.WaitAsync(test.Token), observation.CorrelationId);
            return;
        }

        (IpcProtocolVersion version, IpcError? failure) = await ReadListReplyAsync(client, IpcEndpoint.Control, id, test.Token);
        Assert.Equal(pin, version);
        IpcError error = Assert.IsType<IpcError>(failure);
        Assert.Equal(IpcErrorCodes.SizeLimitExceeded, error.Code);
        Assert.False(error.Retryable);

        IpcDecodedRequest ReadRequest(ReadOnlyMemory<byte> body, IpcEndpoint endpoint, IpcProtocolVersion? pinned,
            Guid correlationId, IpcVersionPolicy policy)
        {
            if (pinned.HasValue)
            {
                requestCorrelation.TrySetResult(correlationId);
            }

            return IpcJson.ReadRequest(body, endpoint, pinned, correlationId, policy);
        }
    }

    [WindowsTheory]
    [InlineData(IpcEndpoint.Query, "payload", IpcErrorCodes.InvalidRequest, 1)]
    [InlineData(IpcEndpoint.Query, "payload", IpcErrorCodes.InvalidRequest, 3)]
    [InlineData(IpcEndpoint.Control, "payload", IpcErrorCodes.InvalidRequest, 1)]
    [InlineData(IpcEndpoint.Control, "payload", IpcErrorCodes.InvalidRequest, 3)]
    [InlineData(IpcEndpoint.Query, "size", IpcErrorCodes.SizeLimitExceeded, 1)]
    [InlineData(IpcEndpoint.Query, "size", IpcErrorCodes.SizeLimitExceeded, 3)]
    [InlineData(IpcEndpoint.Control, "size", IpcErrorCodes.SizeLimitExceeded, 1)]
    [InlineData(IpcEndpoint.Control, "size", IpcErrorCodes.SizeLimitExceeded, 3)]
    [InlineData(IpcEndpoint.Query, "credential", IpcErrorCodes.AccessDenied, 1)]
    [InlineData(IpcEndpoint.Query, "credential", IpcErrorCodes.AccessDenied, 3)]
    [InlineData(IpcEndpoint.Control, "credential", IpcErrorCodes.AccessDenied, 1)]
    [InlineData(IpcEndpoint.Control, "credential", IpcErrorCodes.AccessDenied, 3)]
    [InlineData(IpcEndpoint.Query, "store", IpcErrorCodes.ServiceUnavailable, 1)]
    [InlineData(IpcEndpoint.Query, "store", IpcErrorCodes.ServiceUnavailable, 3)]
    [InlineData(IpcEndpoint.Control, "store", IpcErrorCodes.ServiceUnavailable, 1)]
    [InlineData(IpcEndpoint.Control, "store", IpcErrorCodes.ServiceUnavailable, 3)]
    public async Task SameMajorHandshakeFailuresUseTheOfferedMinimum(IpcEndpoint endpoint, string scenario, string code, int offeredMinor)
    {
        IpcProtocolVersion maximum = new(1, 2);
        FixturePipeAuthorizationReader store = new(find: (_, _) => scenario == "store"
            ? throw new IOException("synthetic authorization fault") : Task.FromResult<IpcCredential?>(null));
        await using Fixture fixture = new(Authenticated, reader: store, codec: new(VersionPolicy: new(maximum)));
        using CancellationTokenSource test = new(Limit);
        using NamedPipeClientStream client = await fixture.ConnectAsync(endpoint, test.Token);
        IpcProtocolVersion offer = new(1, offeredMinor);
        string operation = HandshakeOperation(endpoint);
        Guid id = scenario switch
        {
            "payload" => await SendRawAsync(client, offer, operation, """{"profileId":1}""", test.Token),
            "size" => await SendRawAsync(client, offer, operation,
                $$"""{"profileId":"{{new string('x', IpcLimits.MaxRequestPayloadBytes)}}"}""", test.Token),
            _ => await SendAsync(client, operation, Handshake(endpoint), test.Token, offer),
        };

        (IpcProtocolVersion version, IpcError? error) = await ReadListReplyAsync(client, endpoint, id, test.Token);
        Assert.Equal(new IpcProtocolVersion(1, Math.Min(offeredMinor, maximum.Minor)), version);
        IpcError denial = Assert.IsType<IpcError>(error);
        Assert.Equal(code, denial.Code);
        Assert.Equal(denial.CorrelationId, (await fixture.NextAsync(test.Token)).CorrelationId);
        await AssertClosedAsync(client, test.Token);
    }

    [WindowsTheory]
    [InlineData(IpcEndpoint.Query)]
    [InlineData(IpcEndpoint.Control)]
    public async Task OperationRequiresItsMinimumNegotiatedMinor(IpcEndpoint endpoint)
    {
        string operation = ListOperation(endpoint);
        IpcVersionPolicy policy = new(new(1, 2), new Dictionary<string, int> { [operation] = 1 });
        FixturePipeAuthorizationReader reader = new();
        await using Fixture fixture = new(Authenticated, reader: reader, codec: new(VersionPolicy: policy));
        using CancellationTokenSource test = new(Limit);
        using (NamedPipeClientStream old = await fixture.ConnectAsync(endpoint, test.Token))
        {
            IpcProtocolVersion v10 = new(1, 0);
            await OpenAsync(old, endpoint, test.Token, v10, v10);
            Guid id = await SendRawAsync(old, v10, operation, """{"future":true}""", test.Token);
            var reply = await ReadListReplyAsync(old, endpoint, id, test.Token);
            Assert.Equal(IpcErrorCodes.UnknownOperation, Assert.IsType<IpcError>(reply.Error).Code);
            Assert.Equal(0, reader.Reads);
            await AssertClosedAsync(old, test.Token);
        }

        using NamedPipeClientStream supported = await fixture.ConnectAsync(endpoint, test.Token);
        IpcProtocolVersion v11 = new(1, 1);
        await OpenAsync(supported, endpoint, test.Token, v11, v11);
        Guid allowed = await SendRequestAsync(supported, endpoint, test.Token, v11);
        Assert.Equal((v11, null), await ReadListReplyAsync(supported, endpoint, allowed, test.Token));
        Assert.Equal(2, reader.Reads);
    }

    [WindowsTheory]
    [InlineData(IpcEndpoint.Query, 1, ControlOperations.GetDashboardStatus, "{}")]
    [InlineData(IpcEndpoint.Control, 0, ControlOperations.GetDashboardStatus, "{}")]
    [InlineData(IpcEndpoint.Query, 2, ControlOperations.GetOwnerActivity, """{"view":"scans","filter":"all"}""")]
    [InlineData(IpcEndpoint.Control, 1, ControlOperations.GetOwnerActivity, """{"view":"scans","filter":"all"}""")]
    [InlineData(IpcEndpoint.Control, 0, ControlOperations.GetOwnerActivity, """{"view":"scans","filter":"all"}""")]
    public async Task OwnerReadsRequireTheControlEndpointAndTheirMinimumPin(IpcEndpoint endpoint, int minor, string operation, string payload)
    {
        FixturePipeAuthorizationReader reader = new();
        await using Fixture fixture = new(Authenticated, reader: reader);
        using CancellationTokenSource test = new(Limit);
        using NamedPipeClientStream client = await fixture.ConnectAsync(endpoint, test.Token);
        IpcProtocolVersion pin = new(1, minor);
        await OpenAsync(client, endpoint, test.Token, pin, pin);
        Guid id = await SendRawAsync(client, pin, operation, payload, test.Token);
        (IpcProtocolVersion version, IpcError? error) = await ReadListReplyAsync(client, endpoint, id, test.Token);
        Assert.Equal(pin, version);
        Assert.Equal(IpcErrorCodes.UnknownOperation, Assert.IsType<IpcError>(error).Code);
        Assert.Equal(0, reader.Reads);
        await AssertClosedAsync(client, test.Token);
    }

    [WindowsTheory]
    [InlineData(IpcEndpoint.Control, 0)]
    [InlineData(IpcEndpoint.Control, 1)]
    [InlineData(IpcEndpoint.Query, 2)]
    public async Task SettingsDoNotReachAuthorizationOrDispatchOnOldPinsOrQuery(IpcEndpoint endpoint, int minor)
    {
        FixturePipeAuthorizationReader reader = new();
        await using Fixture fixture = new(Authenticated, reader: reader);
        using CancellationTokenSource test = new(Limit);
        using NamedPipeClientStream client = await fixture.ConnectAsync(endpoint, test.Token);
        IpcProtocolVersion pin = new(1, minor);
        await OpenAsync(client, endpoint, test.Token, pin, pin);
        Guid id = await SendRawAsync(client, pin, ControlOperations.GetLocalSettings, "{}", test.Token);
        (IpcProtocolVersion version, IpcError? error) = await ReadListReplyAsync(client, endpoint, id, test.Token);
        Assert.Equal(pin, version);
        Assert.Equal(IpcErrorCodes.UnknownOperation, error?.Code);
        Assert.Equal(0, reader.Reads);
        await AssertClosedAsync(client, test.Token);
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TruncatedRequestIsConnectionScoped(bool body)
    {
        using CancellationTokenSource test = new(Limit);
        await using Fixture fixture = new(Authenticated);
        using (NamedPipeClientStream pipe = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token))
        {
            await OpenAsync(pipe, IpcEndpoint.Query, test.Token);
            byte[] bytes = [16, 0, 0, 0, (byte)'{'];
            await pipe.WriteAsync(body ? bytes : bytes.AsMemory(0, 1), test.Token);
        }

        Assert.Equal(PipeReason.TruncatedFrame, (await fixture.NextAsync(test.Token)).Reason);
        await AssertQueryServedAsync(fixture, test.Token);
    }

    [WindowsFact]
    public async Task PipelinedPeerCloseNeverDispatchesPastTheOriginalDeadline()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource slotReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();
        TestClock clock = new() { TimerCreated = due => timers.Writer.TryWrite(due) };
        int calls = 0, queryAccepts = 0;
        await using Fixture fixture = new(Authenticated with { Query = HandleAsync }, ShortWindows, clock,
            hooks: new(BeforeAccept: BeforeAcceptAsync));
        using CancellationTokenSource test = new(Limit);
        try
        {
            using (NamedPipeClientStream client = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token))
            {
                await OpenAsync(client, IpcEndpoint.Query, test.Token);
                while (timers.Reader.TryRead(out _))
                {
                }

                await SendRequestAsync(client, IpcEndpoint.Query, test.Token);
                await entered.Task.WaitAsync(test.Token);
                await WaitForTimerAsync(timers, ShortWindows.PeerProbe, test.Token);
                await SendRequestAsync(client, IpcEndpoint.Query, test.Token);
            }

            clock.Advance(ShortWindows.PeerProbe);
            clock.Advance(ShortWindows.Query - ShortWindows.PeerProbe);
            PipeObservation failure = await fixture.NextAsync(test.Token);
            Assert.Contains(failure.Reason, new[] { PipeReason.RequestDeadline, PipeReason.ConnectionFailed });
            clock.Advance(ShortWindows.TerminalWrite);
            release.TrySetResult();
            await slotReleased.Task.WaitAsync(test.Token);
            using NamedPipeClientStream next = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
            await OpenAsync(next, IpcEndpoint.Query, test.Token);
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally
        {
            release.TrySetResult();
        }

        ValueTask BeforeAcceptAsync(IpcEndpoint endpoint, CancellationToken _)
        {
            // With one client, the next accept after the four initial slots follows its drain.
            if (endpoint == IpcEndpoint.Query && Interlocked.Increment(ref queryAccepts) == 5)
            {
                slotReleased.TrySetResult();
            }

            return ValueTask.CompletedTask;
        }

        async ValueTask<PipeReply> HandleAsync(PipeRequestContext _, IpcRequest __, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task;
            token.ThrowIfCancellationRequested();
            return QueryResult();
        }
    }

    [WindowsFact]
    public async Task SameEndpointOverlapsIndependentSessionsWithTheSameRequestId()
    {
        Guid firstSession = Guid.Empty;
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Fixture fixture = new(new(Query: HandleAsync));
        using CancellationTokenSource test = new(Limit);
        using NamedPipeClientStream first = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
        using NamedPipeClientStream second = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
        try
        {
            firstSession = await OpenAsync(first, IpcEndpoint.Query, test.Token);
            Assert.NotEqual(firstSession, await OpenAsync(second, IpcEndpoint.Query, test.Token));
            Guid request = Guid.NewGuid();
            await SendAsync(first, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), test.Token, requestId: request);
            await entered.Task.WaitAsync(test.Token);
            await SendAsync(second, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), test.Token, requestId: request);
            IpcError secondError = await ErrorAsync(second, IpcEndpoint.Query, request, test.Token);
            release.TrySetResult();
            IpcError firstError = await ErrorAsync(first, IpcEndpoint.Query, request, test.Token);
            Assert.Equal(IpcErrorCodes.IndexBusy, firstError.Code);
            Assert.Equal(IpcErrorCodes.ServiceUnavailable, secondError.Code);
            Assert.NotEqual(firstError.CorrelationId, secondError.CorrelationId);
            Assert.NotEqual(request, firstError.CorrelationId);
            Assert.NotEqual(request, secondError.CorrelationId);
        }
        finally
        {
            release.TrySetResult();
        }

        async ValueTask<PipeReply> HandleAsync(PipeRequestContext context, IpcRequest _, CancellationToken token)
        {
            if (context.SessionId == firstSession)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return new PipeReply.Failure(IpcErrorCodes.IndexBusy, Retryable: true);
            }

            return new PipeReply.Failure(IpcErrorCodes.ServiceUnavailable);
        }
    }

    [WindowsTheory]
    [InlineData("stop-first")]
    [InlineData("retire-first")]
    [InlineData("retirement-latched")]
    public async Task StopWinsOverRetirementOnlyBeforeReplySelection(string order)
    {
        using CancellationTokenSource test = new(Limit);
        using CancellationTokenSource stop = new();
        using CancellationTokenSource retire = new();
        using ManualResetEventSlim release = new();
        TaskCompletionSource decoded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string owner = WindowsServiceTokenFactsReader.ReadPrimaryUserSid();
        PipeNames names = PipeNames.For(owner, Guid.NewGuid());
        using NamedPipeServerStream server = WindowsPipeHandles.Create(@"\\.\pipe\" + names.Query,
            PipeCreateArguments.For(1, first: true), WindowsPipeHandles.SecurityDescriptor(owner));
        PipeSessionDispatcher dispatcher = new(PipeServerTiming.Default, TimeProvider.System, _ => { },
            new(owner, new FixturePipeAuthorizationReader()), Authenticated, new(ReadRequest: HoldDecodedRequest));
        Task serve = ServeAsync();
        try
        {
            using NamedPipeClientStream client = NewClient(names, IpcEndpoint.Query);
            await client.ConnectAsync(test.Token);
            await OpenAsync(client, IpcEndpoint.Query, test.Token);
            Guid id = await SendRequestAsync(client, IpcEndpoint.Query, test.Token);
            await decoded.Task.WaitAsync(test.Token);
            if (order == "stop-first")
            {
                await stop.CancelAsync();
            }

            await retire.CancelAsync();
            if (order == "retire-first")
            {
                await stop.CancelAsync();
            }

            release.Set();
            if (order != "retirement-latched")
            {
                IpcError error = await ErrorAsync(client, IpcEndpoint.Query, id, test.Token);
                Assert.Equal(IpcErrorCodes.ServiceUnavailable, error.Code);
                Assert.True(error.Retryable);
            }

            await AssertClosedAsync(client, test.Token);
            await stop.CancelAsync();
        }
        finally
        {
            release.Set();
            await stop.CancelAsync();
            await serve.WaitAsync(Limit);
        }

        async Task ServeAsync()
        {
            await server.WaitForConnectionAsync(test.Token);
            try
            {
                await dispatcher.RunAsync(server, IpcEndpoint.Query, server.Disconnect, stop.Token, retire.Token);
            }
            finally
            {
                if (server.IsConnected)
                {
                    server.Disconnect();
                }
            }
        }

        IpcDecodedRequest HoldDecodedRequest(ReadOnlyMemory<byte> body, IpcEndpoint endpoint, IpcProtocolVersion? pin,
            Guid correlation, IpcVersionPolicy policy)
        {
            IpcDecodedRequest reply = IpcJson.ReadRequest(body, endpoint, pin, correlation, policy);
            if (pin.HasValue)
            {
                decoded.TrySetResult();
                release.Wait(test.Token);
            }

            return reply;
        }
    }

    [WindowsFact]
    public async Task WrittenDeadlineErrorKeepsItsOriginalGraceOnStop()
    {
        TestClock clock = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Fixture fixture = new(new(Query: HoldAsync), ShortWindows, clock);
        using CancellationTokenSource test = new(Limit);
        using NamedPipeClientStream client = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
        await OpenAsync(client, IpcEndpoint.Query, test.Token);
        Guid id = await SendRequestAsync(client, IpcEndpoint.Query, test.Token);
        await entered.Task.WaitAsync(test.Token);
        clock.Advance(ShortWindows.Query);
        byte[] prefix = new byte[IpcLimits.FramePrefixBytes];
        await client.ReadExactlyAsync(prefix, test.Token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        Assert.InRange(length, 1, IpcLimits.MaxBodyBytes);
        clock.Advance(ShortWindows.TerminalWrite - ShortWindows.PeerProbe);
        Task stop = fixture.StopAsync();
        try
        {
            byte[] bytes = new byte[length];
            await client.ReadExactlyAsync(bytes, test.Token);
            var reply = IpcJson.ReadResponse<ListIndexRootsResult>(bytes, IpcEndpoint.Query, QueryOperations.ListIndexRoots, id);
            Assert.Equal(IpcErrorCodes.IndexBusy, Assert.IsType<IpcError>(reply.Error).Code);
            Assert.False(stop.IsCompleted);
        }
        finally
        {
            clock.Advance(ShortWindows.PeerProbe);
            await stop.WaitAsync(test.Token);
        }

        await AssertClosedAsync(client, test.Token);

        async ValueTask<PipeReply> HoldAsync(PipeRequestContext _, IpcRequest __, CancellationToken token)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("The query was not cancelled on deadline.");
        }
    }

    private static string HandshakeOperation(IpcEndpoint endpoint) =>
        endpoint == IpcEndpoint.Query ? QueryOperations.OpenSession : ControlOperations.OpenSession;

    private static string ListOperation(IpcEndpoint endpoint) =>
        endpoint == IpcEndpoint.Query ? QueryOperations.ListIndexRoots : ControlOperations.ListManagedRoots;

    private static async Task<Guid> SendRawAsync(Stream pipe, IpcProtocolVersion version, string operation, string payload,
        CancellationToken token)
    {
        Guid id = Guid.NewGuid();
        byte[] body = Encoding.UTF8.GetBytes($$"""
            {"protocolVersion":{"major":{{version.Major}},"minor":{{version.Minor}}},"requestId":"{{id:D}}","operation":"{{operation}}","payload":{{payload}}}
            """);
        await IpcFrames.WriteAsync(pipe, body, token);
        return id;
    }

    private static async Task<(IpcProtocolVersion Version, IpcError? Error)> ReadListReplyAsync(Stream pipe, IpcEndpoint endpoint,
        Guid id, CancellationToken token)
    {
        string operation = ListOperation(endpoint);
        if (endpoint == IpcEndpoint.Query)
        {
            var reply = await ReplyAsync<ListIndexRootsResult>(pipe, endpoint, operation, id, token);
            return (reply.ProtocolVersion, reply.Error);
        }

        var control = await ReplyAsync<ListManagedRootsResult>(pipe, endpoint, operation, id, token);
        return (control.ProtocolVersion, control.Error);
    }
}
