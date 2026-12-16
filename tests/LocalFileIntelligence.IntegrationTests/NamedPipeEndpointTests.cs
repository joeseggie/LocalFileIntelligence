using System.Buffers.Binary;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.WindowsService.Ipc;
using Microsoft.Win32.SafeHandles;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed partial class NamedPipeEndpointTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly PipeDispatch Authenticated = new(
        Query: static (_, _, _) => ValueTask.FromResult<PipeReply>(QueryResult()),
        Control: static (_, _, _) => ValueTask.FromResult<PipeReply>(ControlResult()));

    [WindowsTheory]
    [InlineData(IpcEndpoint.Query, QueryOperations.OpenSession, QueryOperations.ListIndexRoots)]
    [InlineData(IpcEndpoint.Control, ControlOperations.OpenSession, ControlOperations.ListManagedRoots)]
    public async Task NoHandlerCanRunWithoutVerifiedSession(IpcEndpoint endpoint, string handshake, string operation)
    {
        int called = 0;
        await using Fixture fixture = new(new(Query: Invoked, Control: Invoked), authorizationUnavailable: true);
        using CancellationTokenSource test = new(Limit);
        using (NamedPipeClientStream client = await fixture.ConnectAsync(endpoint, test.Token))
        {
            Guid id = await SendAsync(client, handshake, Handshake(), test.Token);
            Assert.Equal(IpcErrorCodes.AccessDenied, (await ErrorAsync(client, endpoint, id, test.Token)).Code);
            Assert.Equal(PipeReason.AuthenticationUnavailable, (await fixture.NextAsync(test.Token)).Reason);
            await AssertClosedAsync(client, test.Token);
        }

        using (NamedPipeClientStream client = await fixture.ConnectAsync(endpoint, test.Token))
        {
            Guid id = endpoint == IpcEndpoint.Query ? await SendAsync(client, operation, new ListIndexRootsRequest(), test.Token)
                : await SendAsync(client, operation, new ListManagedRootsRequest(), test.Token);
            Assert.Equal(IpcErrorCodes.AccessDenied, (await ErrorAsync(client, endpoint, id, test.Token)).Code);
        }

        Assert.Equal(0, Volatile.Read(ref called));
        ValueTask<PipeReply> Invoked(PipeRequestContext _, IpcRequest __, CancellationToken ___)
        {
            Interlocked.Increment(ref called);
            return ValueTask.FromResult<PipeReply>(new PipeReply.Failure(IpcErrorCodes.ServiceUnavailable));
        }
    }

    [WindowsFact]
    public async Task RejectedCredentialsDoNotLookLikeAnUnavailableAuthenticator()
    {
        await using Fixture fixture = new(Authenticated, reader: new FixturePipeAuthorizationReader(
            find: static (_, _) => Task.FromResult<IpcCredential?>(null)));
        using CancellationTokenSource test = new(Limit);
        using NamedPipeClientStream client = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
        Guid id = await SendAsync(client, QueryOperations.OpenSession, Handshake(), test.Token);

        IpcError error = await ErrorAsync(client, IpcEndpoint.Query, id, test.Token);
        Assert.Equal(IpcErrorCodes.AccessDenied, error.Code);
        Assert.False(error.Retryable);
        PipeObservation observation = await fixture.NextAsync(test.Token);
        Assert.Equal(PipeReason.AuthenticationFailed, observation.Reason);
        Assert.Equal(error.CorrelationId, observation.CorrelationId);
        await AssertClosedAsync(client, test.Token);
    }

    [WindowsTheory]
    [InlineData(IpcEndpoint.Query, QueryOperations.OpenSession)]
    [InlineData(IpcEndpoint.Control, ControlOperations.OpenSession)]
    public async Task HandshakeTimeoutClosesWithoutAnOperationError(IpcEndpoint endpoint, string handshake)
    {
        TaskCompletionSource<CancellationToken> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PipeServerTiming timing = ShortWindows with { Handshake = TimeSpan.FromSeconds(2) };
        TestClock clock = new();
        await using Fixture fixture = new(Authenticated, timing, clock,
            reader: new FixturePipeAuthorizationReader(find: DelayFirstHandshakeAsync));
        using CancellationTokenSource test = new(Limit);
        try
        {
            using NamedPipeClientStream client = await fixture.ConnectAsync(endpoint, test.Token);
            await SendAsync(client, handshake, Handshake(endpoint), test.Token);
            CancellationToken request = await entered.Task.WaitAsync(test.Token);
            clock.Advance(timing.Handshake);

            Assert.Equal(PipeReason.HandshakeTimeout, (await fixture.NextAsync(test.Token)).Reason);
            Assert.True(request.IsCancellationRequested);
            await AssertClosedAsync(client, test.Token);
        }
        finally
        {
            release.TrySetResult();
        }

        using NamedPipeClientStream next = await fixture.ConnectAsync(endpoint, test.Token);
        await OpenAsync(next, endpoint, test.Token);

        async Task<IpcCredential?> DelayFirstHandshakeAsync(string profileId, CancellationToken token)
        {
            if (entered.TrySetResult(token))
            {
                await release.Task;
            }

            return FixturePipeAuthorizationReader.Find(profileId);
        }
    }

    [WindowsTheory]
    [InlineData("bad_payload", IpcErrorCodes.InvalidRequest)]
    [InlineData("oversized_payload", IpcErrorCodes.SizeLimitExceeded)]
    [InlineData("other_major", IpcErrorCodes.ProtocolVersionMismatch)]
    [InlineData("missing_version", IpcErrorCodes.InvalidRequest)]
    [InlineData("missing_id", null)]
    [InlineData("invalid_json", null)]
    public async Task RejectedFrameDoesNotConsumeAFollowingRequest(string variant, string? code)
    {
        IpcProtocolVersion maximum = new(1, 2);
        await using Fixture fixture = new(Authenticated, codec: new(VersionPolicy: new(maximum)));
        using CancellationTokenSource test = new(Limit);
        using NamedPipeClientStream client = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
        Guid id = Guid.NewGuid();
        string version = variant == "other_major" ? "2" : "1";
        string header = $"{{\"protocolVersion\":{{\"major\":{version},\"minor\":{IpcProtocolVersion.Current.Minor}}},";
        string operation = "\"operation\":\"open_session\",\"payload\":";
        string body = variant switch
        {
            "bad_payload" => $"{header}\"requestId\":\"{id:D}\",{operation}{{\"profileId\":15}}}}",
            "oversized_payload" => $"{header}\"requestId\":\"{id:D}\",{operation}{{\"profileId\":\"{new string('x', 65536)}\"}}}}",
            "other_major" => $"{header}\"requestId\":\"{id:D}\",{operation}{{}}}}",
            "missing_version" => $"{{\"requestId\":\"{id:D}\",{operation}{{}}}}",
            "missing_id" => $"{header}{operation}{{}}}}",
            _ => "{",
        };
        // Coalesce both frames so the rejection cannot race the test's attempt to send the next one.
        using MemoryStream combined = new();
        await IpcFrames.WriteAsync(combined, Encoding.UTF8.GetBytes(body), test.Token);
        await IpcFrames.WriteAsync(combined, IpcJson.WriteRequest(new IpcRequest<OpenSessionRequest>(
            IpcProtocolVersion.Current, Guid.NewGuid(), QueryOperations.OpenSession, Handshake())), test.Token);
        await client.WriteAsync(combined.ToArray(), test.Token);
        if (code is not null)
        {
            (IpcProtocolVersion replyVersion, IpcError? failure) = await ReadListReplyAsync(client, IpcEndpoint.Query, id, test.Token);
            Assert.Equal(variant is "other_major" or "missing_version" ? maximum : IpcProtocolVersion.Current, replyVersion);
            IpcError error = Assert.IsType<IpcError>(failure);
            Assert.Equal(code, error.Code);
            Assert.NotEqual(id, error.CorrelationId);
            Assert.Equal(error.CorrelationId, (await fixture.NextAsync(test.Token)).CorrelationId);
        }
        else
        {
            Assert.Equal(PipeReason.InvalidRequest, (await fixture.NextAsync(test.Token)).Reason);
        }

        await AssertClosedAsync(client, test.Token);
    }

    [WindowsFact]
    public async Task UnexpectedDecodeFailureClearsTheFrameAndClosesOnlyItsConnection()
    {
        ReadOnlyMemory<byte> failedBody = default;
        int calls = 0;
        await using Fixture fixture = new(Authenticated, codec: new(ReadRequest: ReadRequest));
        using CancellationTokenSource test = new(Limit);
        using (NamedPipeClientStream client = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token))
        {
            await SendAsync(client, QueryOperations.OpenSession, Handshake(), test.Token);
            PipeObservation failure = await fixture.NextAsync(test.Token);
            Assert.Equal(PipeReason.CodecFailed, failure.Reason);
            Assert.NotEqual(Guid.Empty, failure.CorrelationId);
            await AssertClosedAsync(client, test.Token);
            Assert.False(failedBody.IsEmpty);
            Assert.Equal(-1, failedBody.Span.IndexOfAnyExcept((byte)0));
        }

        await AssertQueryServedAsync(fixture, test.Token);

        IpcDecodedRequest ReadRequest(ReadOnlyMemory<byte> body, IpcEndpoint endpoint,
            IpcProtocolVersion? pinned, Guid correlationId, IpcVersionPolicy policy)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                failedBody = body;
                throw new InvalidOperationException("private-synthetic-decode-error");
            }

            return IpcJson.ReadRequest(body, endpoint, pinned, correlationId, policy);
        }
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectionEncodingFailureDoesNotWriteOrFaultTheTransport(bool handlerFallback)
    {
        int calls = 0;
        IpcRequestReadResult.Rejected? attempted = null;
        await using Fixture fixture = new(Authenticated with
        {
            Query = (_, _, _) => ValueTask.FromResult(handlerFallback && Interlocked.Increment(ref calls) == 1
                ? ControlResult() : QueryResult()),
        }, codec: new(WriteRejection: (rejection, _, _, _, _) =>
        {
            attempted = rejection;
            throw new ArgumentException("private-synthetic-rejection-error");
        }));
        using CancellationTokenSource test = new(Limit);
        using (NamedPipeClientStream client = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token))
        {
            if (handlerFallback)
            {
                await OpenAsync(client, IpcEndpoint.Query, test.Token);
            }

            Guid id = await SendAsync(client, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), test.Token);
            PipeObservation failure = await fixture.NextAsync(test.Token);
            Assert.Equal(PipeReason.InvalidReply, failure.Reason);
            await AssertClosedAsync(client, test.Token);
            IpcRequestReadResult.Rejected rejection = Assert.IsType<IpcRequestReadResult.Rejected>(attempted);
            Assert.Equal(id, rejection.RequestId);
            Assert.Equal(handlerFallback ? IpcErrorCodes.ServiceUnavailable : IpcErrorCodes.AccessDenied, rejection.Error.Code);
            Assert.Equal(rejection.Error.CorrelationId, failure.CorrelationId);
        }

        await AssertQueryServedAsync(fixture, test.Token);
        await fixture.StopAsync();
        Assert.False(fixture.HasPendingObservation);
    }

    [WindowsFact]
    public async Task AuthenticatedConnectionsCorrelateTheirOwnEndpointAndCannotReuseASession()
    {
        int controlCalls = 0;
        await using Fixture fixture = new(Authenticated with
        {
            Control = (_, _, _) =>
            {
                Interlocked.Increment(ref controlCalls);
                return ValueTask.FromResult(ControlResult());
            },
        });
        using CancellationTokenSource test = new(Limit);
        using NamedPipeClientStream query = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
        using NamedPipeClientStream control = await fixture.ConnectAsync(IpcEndpoint.Control, test.Token);
        Guid firstSession = await OpenAsync(query, IpcEndpoint.Query, test.Token);
        Assert.NotEqual(firstSession, await OpenAsync(control, IpcEndpoint.Control, test.Token));
        Guid queryId = await SendAsync(query, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), test.Token);
        Guid controlId = await SendAsync(control, ControlOperations.ListManagedRoots, new ListManagedRootsRequest(), test.Token);
        Assert.Empty(Assert.IsType<ListIndexRootsResult>((await ReplyAsync<ListIndexRootsResult>(query, IpcEndpoint.Query,
            QueryOperations.ListIndexRoots, queryId, test.Token)).Result).Roots);
        Assert.Empty(Assert.IsType<ListManagedRootsResult>((await ReplyAsync<ListManagedRootsResult>(control, IpcEndpoint.Control,
            ControlOperations.ListManagedRoots, controlId, test.Token)).Result).Roots);

        Guid wrong = await SendAsync(query, ControlOperations.ListManagedRoots, new ListManagedRootsRequest(), test.Token);
        Assert.Equal(IpcErrorCodes.UnknownOperation, (await ErrorAsync(query, IpcEndpoint.Query, wrong, test.Token)).Code);
        Guid reopen = await SendAsync(control, ControlOperations.OpenSession, Handshake(), test.Token);
        Assert.Equal(IpcErrorCodes.AccessDenied, (await ErrorAsync(control, IpcEndpoint.Control, reopen, test.Token)).Code);
        await AssertClosedAsync(query, test.Token);
        await AssertClosedAsync(control, test.Token);
        Assert.Equal(1, Volatile.Read(ref controlCalls));

        using NamedPipeClientStream reconnected = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
        Assert.NotEqual(firstSession, await OpenAsync(reconnected, IpcEndpoint.Query, test.Token));
    }

    [WindowsTheory]
    [InlineData("throws")]
    [InlineData("wrong_type")]
    [InlineData("control_only")]
    [InlineData("null_reply")]
    [InlineData("encode_throws")]
    public async Task BadHandlerDoesNotBlameTheClientOrFaultTheServer(string behavior)
    {
        int calls = 0;
        await using Fixture fixture = new(Authenticated with
        {
            Query = (_, _, _) => ValueTask.FromResult(Interlocked.Increment(ref calls) != 1 ? QueryResult() : behavior switch
            {
                "throws" => throw new InvalidOperationException("private-synthetic-handler-error"),
                "wrong_type" => ControlResult(),
                "control_only" => new PipeReply.Failure(IpcErrorCodes.ControlTimeout),
                "null_reply" => null!,
                "encode_throws" => new UnencodableReply(),
                _ => throw new ArgumentOutOfRangeException(nameof(behavior)),
            }),
        });
        using CancellationTokenSource test = new(Limit);
        using (NamedPipeClientStream client = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token))
        {
            await OpenAsync(client, IpcEndpoint.Query, test.Token);
            Guid id = await SendAsync(client, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), test.Token);
            IpcError error = await ErrorAsync(client, IpcEndpoint.Query, id, test.Token);
            Assert.Equal(IpcErrorCodes.ServiceUnavailable, error.Code);
            Assert.False(error.Retryable);
            Assert.DoesNotContain("private-synthetic", error.Message);
            PipeObservation diagnostic = await fixture.NextAsync(test.Token);
            Assert.Equal(behavior == "throws" ? PipeReason.HandlerFailed : PipeReason.InvalidReply, diagnostic.Reason);
            Assert.Equal(error.CorrelationId, diagnostic.CorrelationId);
            await AssertClosedAsync(client, test.Token);
        }

        await AssertQueryServedAsync(fixture, test.Token);
    }

    [WindowsTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task OversizedResultIsReplacedBeforeWritingAnyOfIt(int minor)
    {
        TreeEntry[] entries = Enumerable.Range(1, 1000).Select(id => new TreeEntry
        {
            FileId = id,
            RelativePath = new string('x', 1100),
            EntryType = EntryType.File,
            Depth = 1,
        }).ToArray();
        var result = new PipeReply.Result<GetDirectoryTreeResult>(new()
        {
            RootId = 1,
            RelativePath = string.Empty,
            Entries = entries,
            Truncated = false,
        })
        { Scope = new(PipeScopeKind.Root, [new(1)]) };
        await using Fixture fixture = new(Authenticated with { Query = (_, _, _) => ValueTask.FromResult<PipeReply>(result) },
            codec: new(VersionPolicy: new(new(1, 2))));
        using CancellationTokenSource test = new(Limit);
        using NamedPipeClientStream client = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
        IpcProtocolVersion pinned = new(1, minor);
        await OpenAsync(client, IpcEndpoint.Query, test.Token, pinned, pinned);
        Guid id = await SendAsync(client, QueryOperations.GetDirectoryTree, new GetDirectoryTreeRequest { RootId = 1 }, test.Token, pinned);
        IpcResponse<GetDirectoryTreeResult> reply = await ReplyAsync<GetDirectoryTreeResult>(client, IpcEndpoint.Query,
            QueryOperations.GetDirectoryTree, id, test.Token);
        Assert.Null(reply.Result);
        Assert.Equal(pinned, reply.ProtocolVersion);
        Assert.Equal(IpcErrorCodes.SizeLimitExceeded, reply.Error?.Code);
    }

    [WindowsFact]
    public async Task EarlyAndRepeatedDisconnectsDoNotConsumePoolCapacity()
    {
        TaskCompletionSource accept = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int binds = 0;
        await using Fixture fixture = new(Authenticated, hooks: new(Bound: _ => Interlocked.Increment(ref binds),
            BeforeAccept: (_, token) => new(accept.Task.WaitAsync(token))));
        using CancellationTokenSource test = new(Limit);
        foreach (IpcEndpoint endpoint in new[] { IpcEndpoint.Query, IpcEndpoint.Control })
        {
            using NamedPipeClientStream early = await fixture.ConnectAsync(endpoint, test.Token);
        }

        accept.SetResult();
        for (int attempt = 0; attempt < 8; attempt++)
        {
            using NamedPipeClientStream churn = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
        }

        List<NamedPipeClientStream> held = [];
        try
        {
            for (int slot = 0; slot < 4; slot++)
            {
                NamedPipeClientStream client = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
                held.Add(client);
                await OpenAsync(client, IpcEndpoint.Query, test.Token);
                AssertPool(client, 4);
            }

            for (int slot = 0; slot < 2; slot++)
            {
                NamedPipeClientStream client = await fixture.ConnectAsync(IpcEndpoint.Control, test.Token);
                held.Add(client);
                await OpenAsync(client, IpcEndpoint.Control, test.Token);
                AssertPool(client, 2);
            }

            Assert.Equal(1, Volatile.Read(ref binds));
        }
        finally
        {
            held.ForEach(static client => client.Dispose());
        }
    }

    [WindowsFact]
    public async Task UnexpectedAcceptFailureRebindsWithOriginalSecurityArguments()
    {
        Channel<PipeNames> bound = Channel.CreateUnbounded<PipeNames>();
        TaskCompletionSource failAccept = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<(IpcEndpoint Endpoint, PipeCreateArguments Arguments)> creates = [];
        int fail = 0;
        await using Fixture fixture = new(Authenticated with { Query = HoldQueryAsync },
            ShortWindows with { FirstRetry = TimeSpan.FromMilliseconds(20) },
            hooks: new(Creating: (endpoint, args) => creates.Add((endpoint, args)), Bound: names => bound.Writer.TryWrite(names),
            BeforeAccept: BeforeAcceptAsync));
        using CancellationTokenSource test = new(Limit);
        PipeNames initial = await bound.Reader.ReadAsync(test.Token);
        using (NamedPipeClientStream pending = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token))
        {
            await OpenAsync(pending, IpcEndpoint.Query, test.Token);
            await SendRequestAsync(pending, IpcEndpoint.Query, test.Token);
            await entered.Task.WaitAsync(test.Token);
            failAccept.TrySetResult();
            await AssertClosedAsync(pending, test.Token);
        }

        PipeObservation lost = await fixture.NextAsync(test.Token);
        Assert.Equal(PipeReason.InstanceLost, lost.Reason);
        Assert.Equal(31, lost.NativeError);
        Assert.Equal(initial, await bound.Reader.ReadAsync(test.Token));
        Assert.Equal(PipeEvent.Available, (await fixture.NextAsync(test.Token)).Event);
        Assert.Equal(12, creates.Count);
        for (int i = 0; i < creates.Count; i++)
        {
            int slot = i % 6;
            (IpcEndpoint endpoint, PipeCreateArguments args) = creates[i];
            Assert.Equal(slot < 4 ? IpcEndpoint.Query : IpcEndpoint.Control, endpoint);
            Assert.Equal(slot < 4 ? 4u : 2u, args.Instances);
            Assert.Equal(slot is 0 or 4 ? 0x40080003u : 0x40000003u, args.OpenMode);
            Assert.Equal(8u, args.PipeMode);
        }

        using NamedPipeClientStream query = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
        using NamedPipeClientStream control = await fixture.ConnectAsync(IpcEndpoint.Control, test.Token);
        await OpenAsync(query, IpcEndpoint.Query, test.Token);
        await OpenAsync(control, IpcEndpoint.Control, test.Token);
        AssertPool(query, 4);
        AssertPool(control, 2);

        async ValueTask BeforeAcceptAsync(IpcEndpoint endpoint, CancellationToken token)
        {
            if (endpoint == IpcEndpoint.Control && Interlocked.Increment(ref fail) == 1)
            {
                await failAccept.Task.WaitAsync(token);
                throw new Win32Exception(31);
            }
        }

        async ValueTask<PipeReply> HoldQueryAsync(PipeRequestContext _, IpcRequest __, CancellationToken token)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("The query was not cancelled on pair retirement.");
        }
    }

    [WindowsFact]
    public async Task ShortLivedBindingsDoNotResetTheRetryBudget()
    {
        Channel<TaskCompletionSource> acceptFailures = Channel.CreateUnbounded<TaskCompletionSource>();
        Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();
        TestClock clock = new() { TimerCreated = due => timers.Writer.TryWrite(due) };
        PipeServerTiming timing = PipeServerTiming.Default;
        int arm = 0;
        await using Fixture fixture = new(Authenticated, timing, clock, new(
            Bound: _ => Interlocked.Exchange(ref arm, 1), BeforeAccept: FailOncePerPoolAsync));
        using CancellationTokenSource test = new(Limit);

        TimeSpan[] delays = [timing.FirstRetry, timing.SecondRetry, timing.ThirdRetry, timing.SlowProbe];
        for (int attempt = 0; attempt < delays.Length; attempt++)
        {
            if (attempt > 0)
            {
                Assert.Equal(PipeEvent.Available, (await fixture.NextAsync(test.Token)).Event);
            }

            (await acceptFailures.Reader.ReadAsync(test.Token)).SetResult();
            Assert.Equal(PipeReason.InstanceLost, (await fixture.NextAsync(test.Token)).Reason);
            if (attempt == delays.Length - 1)
            {
                Assert.Equal(PipeReason.FastRetriesExhausted, (await fixture.NextAsync(test.Token)).Reason);
            }

            Assert.Equal(delays[attempt], await timers.Reader.ReadAsync(test.Token));
            clock.Advance(delays[attempt]);
        }

        Assert.Equal(PipeEvent.Available, (await fixture.NextAsync(test.Token)).Event);
        clock.Advance(timing.ThirdRetry);
        (await acceptFailures.Reader.ReadAsync(test.Token)).SetResult();
        Assert.Equal(PipeReason.InstanceLost, (await fixture.NextAsync(test.Token)).Reason);
        Assert.Equal(timing.FirstRetry, await timers.Reader.ReadAsync(test.Token));

        async ValueTask FailOncePerPoolAsync(IpcEndpoint _, CancellationToken token)
        {
            if (Interlocked.Exchange(ref arm, 0) == 1)
            {
                TaskCompletionSource fail = new(TaskCreationOptions.RunContinuationsAsynchronously);
                acceptFailures.Writer.TryWrite(fail);
                await fail.Task.WaitAsync(token);
                throw new Win32Exception(31);
            }
        }
    }

    [WindowsTheory]
    [InlineData("pre_session")]
    [InlineData("prefix")]
    [InlineData("body")]
    [InlineData("post_session")]
    public async Task IdleOrPartialClientReleasesItsInstance(string phase)
    {
        PipeReason reason = phase == "post_session" ? PipeReason.IdleTimeout : PipeReason.HandshakeTimeout;
        Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();
        TestClock clock = new() { TimerCreated = due => timers.Writer.TryWrite(due) };
        await using Fixture fixture = new(Authenticated, ShortWindows, clock);
        using CancellationTokenSource test = new(Limit);
        using (NamedPipeClientStream client = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token))
        {
            await WaitForTimerAsync(timers, ShortWindows.Handshake, test.Token);
            TimeSpan budget = ShortWindows.Handshake;
            if (phase == "post_session")
            {
                await OpenAsync(client, IpcEndpoint.Query, test.Token);
                budget = ShortWindows.Idle;
                await WaitForTimerAsync(timers, budget, test.Token);
            }
            else if (phase != "pre_session")
            {
                await client.WriteAsync(phase == "prefix" ? new byte[] { 10 } : new byte[] { 10, 0, 0, 0, 1 }, test.Token);
                budget = ShortWindows.Query;
                await WaitForTimerAsync(timers, budget, test.Token);
            }

            clock.Advance(budget);
            Assert.Equal(reason, (await fixture.NextAsync(test.Token)).Reason);
            await AssertClosedAsync(client, test.Token);
        }

        using NamedPipeClientStream next = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
        await OpenAsync(next, IpcEndpoint.Query, test.Token);
    }

    [WindowsTheory]
    [InlineData(IpcEndpoint.Query, IpcErrorCodes.IndexBusy, true, 4)]
    [InlineData(IpcEndpoint.Control, IpcErrorCodes.ControlTimeout, false, 2)]
    public async Task DeadlineRepliesWhileHandlerIsRunningButDoesNotReuseItsSlot(
        IpcEndpoint endpoint, string code, bool retryable, int slots)
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0, binds = 0;
        IpcProtocolVersion pinned = new(1, 1);
        TestClock clock = new();
        await using Fixture fixture = new(Authenticated with { Query = SlowAsync, Control = SlowAsync }, ShortWindows, clock,
            hooks: new(Bound: _ => Interlocked.Increment(ref binds)), codec: new(VersionPolicy: new(new(1, 2))));
        using CancellationTokenSource test = new(Limit);
        List<NamedPipeClientStream> peers = [];
        try
        {
            for (int i = 1; i < slots; i++)
            {
                peers.Add(await fixture.ConnectAsync(endpoint, test.Token));
            }

            using NamedPipeClientStream client = await fixture.ConnectAsync(endpoint, test.Token);
            await OpenAsync(client, endpoint, test.Token, pinned, pinned);
            Guid id = await SendRequestAsync(client, endpoint, test.Token, pinned);
            await entered.Task.WaitAsync(test.Token);
            await SendRequestAsync(client, endpoint, test.Token, pinned);
            clock.Advance(endpoint == IpcEndpoint.Query ? ShortWindows.Query : ShortWindows.Control);
            (IpcProtocolVersion version, IpcError? failure) = await ReadListReplyAsync(client, endpoint, id, test.Token);
            Assert.Equal(pinned, version);
            IpcError error = Assert.IsType<IpcError>(failure);
            Assert.Equal(code, error.Code);
            Assert.Equal(retryable, error.Retryable);
            clock.Advance(ShortWindows.TerminalWrite);
            await AssertClosedAsync(client, test.Token);
            using NamedPipeClientStream waiting = NewClient(fixture.Names, endpoint);
            await Assert.ThrowsAsync<TimeoutException>(() => waiting.ConnectAsync(100, test.Token));
            Assert.Equal(1, Volatile.Read(ref calls));
            release.TrySetResult();
            using NamedPipeClientStream reused = await fixture.ConnectAsync(endpoint, test.Token);
            await OpenAsync(reused, endpoint, test.Token);
            Assert.Equal(1, Volatile.Read(ref binds));
        }
        finally
        {
            release.TrySetResult();
            peers.ForEach(static peer => peer.Dispose());
        }

        async ValueTask<PipeReply> SlowAsync(PipeRequestContext context, IpcRequest _, CancellationToken __)
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task;
            return context.Endpoint == IpcEndpoint.Query ? QueryResult() : ControlResult();
        }
    }

    [WindowsFact]
    public async Task StopCancelsPartialReadsAndReplyBackpressure()
    {
        TaskCompletionSource large = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Fixture fixture = new(Authenticated with { Query = LargeReply });
        using CancellationTokenSource test = new(Limit);
        using NamedPipeClientStream stalled = await fixture.ConnectAsync(IpcEndpoint.Query, test.Token);
        using NamedPipeClientStream partial = await fixture.ConnectAsync(IpcEndpoint.Control, test.Token);
        await partial.WriteAsync(new byte[] { 10 }, test.Token);
        await OpenAsync(stalled, IpcEndpoint.Query, test.Token);
        await SendAsync(stalled, QueryOperations.ReadFile, new ReadFileRequest { FileId = 1 }, test.Token);
        await large.Task.WaitAsync(test.Token);
        await stalled.ReadExactlyAsync(new byte[IpcLimits.FramePrefixBytes], test.Token);
        await fixture.StopAsync().WaitAsync(test.Token);

        ValueTask<PipeReply> LargeReply(PipeRequestContext _, IpcRequest __, CancellationToken ___)
        {
            large.TrySetResult();
            return ValueTask.FromResult<PipeReply>(new PipeReply.Result<ReadFileResult>(new()
            {
                FileId = 1,
                Revision = 1,
                Encoding = TextEncoding.Utf8,
                BytesRead = 65_536,
                Text = new string('x', 65_536),
            })
            { Scope = new(PipeScopeKind.File, [new(1, Content: true)]) });
        }
    }

    internal static NamedPipeClientStream NewClient(PipeNames names, IpcEndpoint endpoint) =>
        new(".", endpoint == IpcEndpoint.Query ? names.Query : names.Control, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);

    internal static async Task<Guid> OpenAsync(NamedPipeClientStream pipe, IpcEndpoint endpoint, CancellationToken token,
        IpcProtocolVersion? offered = null, IpcProtocolVersion? negotiated = null)
    {
        IpcProtocolVersion expected = negotiated ?? IpcProtocolVersion.Current;
        string operation = endpoint == IpcEndpoint.Query ? QueryOperations.OpenSession : ControlOperations.OpenSession;
        Guid id = await SendAsync(pipe, operation, Handshake(endpoint), token, offered);
        if (endpoint == IpcEndpoint.Query)
        {
            var reply = await ReplyAsync<OpenSessionResult>(pipe, endpoint, operation, id, token);
            Assert.Equal(expected, reply.ProtocolVersion);
            return Assert.IsType<OpenSessionResult>(reply.Result).SessionId;
        }

        var control = await ReplyAsync<OpenControlSessionResult>(pipe, endpoint, operation, id, token);
        Assert.Equal(expected, control.ProtocolVersion);
        return Assert.IsType<OpenControlSessionResult>(control.Result).SessionId;
    }

    internal static async Task<Guid> SendAsync<T>(Stream pipe, string operation, T payload, CancellationToken token,
        IpcProtocolVersion? version = null, Guid? requestId = null) where T : class
    {
        Guid id = requestId ?? Guid.NewGuid();
        var request = new IpcRequest<T>(version ?? IpcProtocolVersion.Current, id, operation, payload);
        await IpcFrames.WriteAsync(pipe, IpcJson.WriteRequest(request, version.HasValue ? new(version.Value) : null), token);
        return id;
    }

    private static Task<Guid> SendRequestAsync(Stream pipe, IpcEndpoint endpoint, CancellationToken token,
        IpcProtocolVersion? version = null) =>
        endpoint == IpcEndpoint.Query
            ? SendAsync(pipe, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), token, version)
            : SendAsync(pipe, ControlOperations.ListManagedRoots, new ListManagedRootsRequest(), token, version);

    internal static async Task<IpcResponse<T>> ReplyAsync<T>(
        Stream pipe, IpcEndpoint endpoint, string operation, Guid id, CancellationToken token) where T : class
    {
        byte[] body = Assert.IsType<byte[]>(await IpcFrames.ReadAsync(pipe, token, () => token));
        return IpcJson.ReadResponse<T>(body, endpoint, operation, id);
    }

    internal static async Task<IpcError> ErrorAsync(Stream pipe, IpcEndpoint endpoint, Guid id, CancellationToken token) =>
        Assert.IsType<IpcError>(endpoint == IpcEndpoint.Query
            ? (await ReplyAsync<ListIndexRootsResult>(pipe, endpoint, QueryOperations.ListIndexRoots, id, token)).Error
            : (await ReplyAsync<ListManagedRootsResult>(pipe, endpoint, ControlOperations.ListManagedRoots, id, token)).Error);

    private static async Task AssertQueryServedAsync(Fixture fixture, CancellationToken token)
    {
        using NamedPipeClientStream client = await fixture.ConnectAsync(IpcEndpoint.Query, token);
        await OpenAsync(client, IpcEndpoint.Query, token);
        Guid id = await SendAsync(client, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), token);
        Assert.NotNull((await ReplyAsync<ListIndexRootsResult>(client, IpcEndpoint.Query, QueryOperations.ListIndexRoots,
            id, token)).Result);
    }

    internal static async Task AssertClosedAsync(Stream pipe, CancellationToken token)
    {
        try
        {
            Assert.Equal(0, await pipe.ReadAsync(new byte[1], token));
        }
        catch (IOException error) when (WindowsPipeHandles.IsDisconnected(WindowsPipeHandles.ErrorCode(error)))
        {
        }
    }

    private static async Task WaitForTimerAsync(Channel<TimeSpan> timers, TimeSpan budget, CancellationToken token)
    {
        while (await timers.Reader.ReadAsync(token) != budget)
        {
        }
    }

    internal static PipeReply QueryResult() =>
        new PipeReply.Result<ListIndexRootsResult>(new() { Roots = [] }) { Scope = new(PipeScopeKind.Aggregate, []) };
    private static PipeReply ControlResult() => new PipeReply.Result<ListManagedRootsResult>(new() { Roots = [], NextAfterRootId = null });

    private static PipeServerTiming ShortWindows { get; } = new()
    {
        Handshake = TimeSpan.FromSeconds(8),
        Idle = TimeSpan.FromSeconds(7),
        Query = TimeSpan.FromSeconds(3),
        Control = TimeSpan.FromSeconds(4),
    };

    internal static void AssertPool(NamedPipeClientStream client, uint count)
    {
        Assert.True(GetNamedPipeInfo(client.SafePipeHandle, out uint flags, 0, 0, out uint maxInstances));
        Assert.Equal(0u, flags & 4u);
        Assert.Equal(count, maxInstances);
        Assert.True(GetNamedPipeHandleStateW(client.SafePipeHandle, 0, out uint currentInstances, 0, 0, 0, 0));
        Assert.Equal(count, currentInstances);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeInfo(SafePipeHandle pipe, out uint flags, nint outBuffer, nint inBuffer, out uint maxInstances);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeHandleStateW(SafePipeHandle pipe, nint state, out uint instances,
        nint maxCollectionCount, nint collectDataTimeout, nint userName, uint maxUserNameSize);

    internal sealed record UnencodableReply : PipeReply
    {
        internal override byte[] Encode(IpcEndpoint endpoint, IpcRequest request, Guid correlationId,
            IpcProtocolVersion version, IpcVersionPolicy policy) =>
            throw new NotSupportedException("private-synthetic-encode-error");
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Channel<PipeObservation> _observations = Channel.CreateUnbounded<PipeObservation>();
        private readonly Task _loop;

        internal Fixture(PipeDispatch dispatch, PipeServerTiming? timing = null, TimeProvider? clock = null,
            PipeTransportHooks? hooks = null, PipeCodecHooks? codec = null, IIpcAuthorizationReader? reader = null,
            bool authorizationUnavailable = false, Func<NamedPipeServerStream, string?>? readPeerSid = null)
        {
            OwnerSid = WindowsServiceTokenFactsReader.ReadPrimaryUserSid();
            Instance = Guid.NewGuid();
            Names = PipeNames.For(OwnerSid, Instance);
            timing ??= PipeServerTiming.Default;
            clock ??= TimeProvider.System;
            PipeAuthorization? authorization = authorizationUnavailable
                ? null : new(OwnerSid, reader ?? new FixturePipeAuthorizationReader(), readPeerSid);
            PipeSessionDispatcher handler = new(timing, clock, Observe, authorization, dispatch, codec);
            _loop = new NamedPipeEndpoint(OwnerSid, Names, timing, clock, Observe, hooks).RunAsync(handler.RunAsync, _stop.Token);
        }

        internal string OwnerSid { get; }
        internal Guid Instance { get; }
        internal PipeNames Names { get; }
        internal bool HasPendingObservation => _observations.Reader.TryPeek(out _);
        internal ValueTask<PipeObservation> NextAsync(CancellationToken token) => _observations.Reader.ReadAsync(token);

        private void Observe(PipeObservation observation) => _observations.Writer.TryWrite(observation);

        internal async Task<NamedPipeClientStream> ConnectAsync(IpcEndpoint endpoint, CancellationToken token)
        {
            NamedPipeClientStream client = NewClient(Names, endpoint);
            try
            {
                await client.ConnectAsync(token);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        internal async Task StopAsync()
        {
            await _stop.CancelAsync();
            try
            {
                await _loop.WaitAsync(Limit);
            }
            catch (OperationCanceledException error) when (error.CancellationToken == _stop.Token)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await StopAsync();
            }
            finally
            {
                _stop.Dispose();
            }
        }
    }
}
