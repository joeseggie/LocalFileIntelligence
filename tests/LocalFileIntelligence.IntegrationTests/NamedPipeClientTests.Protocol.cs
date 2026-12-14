using System.IO.Pipes;
using System.Threading.Channels;
using LocalFileIntelligence.Contracts.V1;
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
        await using NamedPipeClient client = peer.CreateClient(Verified with { VersionPolicy = new(new(1, 2)) });
        await ConnectToPeerAsync(peer, client, test.Token);
        Task<IpcResponse<OpenSessionResult>> open = client.OpenQuerySessionAsync(test.Token);
        IpcRequest handshake = await peer.ReadAsync(hasSession: false, test.Token);
        IpcProtocolVersion newer = new(1, 3);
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
        IpcVersionPolicy policy = new(new(1, 2), new Dictionary<string, int> { [QueryOperations.SearchFiles] = 1 });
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
    [InlineData(0)]
    [InlineData(1)]
    public async Task NewerClientCompletesHandshakeAndRequestAgainstOlderDispatcher(int serverMinor)
    {
        IpcProtocolVersion server = new(1, serverMinor);
        await using Fixture fixture = new(new(Query: static (_, _, _) => ValueTask.FromResult(QueryResult())),
            codec: serverMinor == 0 ? null : new(VersionPolicy: new(server)));
        using CancellationTokenSource test = new(Limit);
        await using NamedPipeClient client = NewAdapter(fixture, IpcEndpoint.Query, Verified with { VersionPolicy = new(new(1, 2)) });
        await client.ConnectAsync(test.Token);
        var opening = await client.OpenQuerySessionAsync(test.Token);
        Assert.Equal(server, opening.ProtocolVersion);
        Assert.NotNull(opening.Result);
        var reply = await ListRootsAsync(client, test.Token);
        Assert.Equal(server, reply.ProtocolVersion);
        Assert.NotNull(reply.Result);
    }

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

    private static async Task ConnectToPeerAsync(Peer peer, NamedPipeClient client, CancellationToken token)
    {
        Task accept = peer.Pipe.WaitForConnectionAsync(token);
        await client.ConnectAsync(token);
        await accept;
    }
}
