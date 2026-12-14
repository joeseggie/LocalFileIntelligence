using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.WindowsService.Ipc;
using static LocalFileIntelligence.IntegrationTests.NamedPipeEndpointTests;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class NamedPipeAuthorizationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private const string SyntheticLabel = "synthetic-withheld-reply";

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedPeerCannotReachTheCredentialStore(bool tokenFault)
    {
        FixturePipeAuthorizationReader store = new();
        await using Fixture fixture = new(new(), reader: store, readPeerSid: _ => tokenFault
            ? throw new Win32Exception(5) : "S-1-5-18");
        using CancellationTokenSource timeout = new(Limit);
        using NamedPipeClientStream pipe = await fixture.ConnectAsync(IpcEndpoint.Query, timeout.Token);

        Guid id = await SendAsync(pipe, QueryOperations.OpenSession, Handshake(), timeout.Token);
        await AssertRejectionAsync(pipe, IpcEndpoint.Query, id, IpcErrorCodes.AccessDenied, false, timeout.Token);
        Assert.Equal(PipeReason.PeerRejected, (await fixture.NextAsync(timeout.Token)).Reason);
        Assert.Equal(0, store.Finds);
        Assert.Equal(0, store.Reads);
    }

    [WindowsTheory]
    [InlineData(IpcEndpoint.Query)]
    [InlineData(IpcEndpoint.Control)]
    public async Task ACapabilityCannotOpenTheOtherEndpoint(IpcEndpoint endpoint)
    {
        await using Fixture fixture = new(new());
        using CancellationTokenSource timeout = new(Limit);
        using NamedPipeClientStream pipe = await fixture.ConnectAsync(endpoint, timeout.Token);
        string operation = endpoint == IpcEndpoint.Query ? QueryOperations.OpenSession : ControlOperations.OpenSession;
        IpcEndpoint wrong = endpoint == IpcEndpoint.Query ? IpcEndpoint.Control : IpcEndpoint.Query;
        Guid id = await SendAsync(pipe, operation, Handshake(wrong), timeout.Token);
        await AssertRejectionAsync(pipe, endpoint, id, IpcErrorCodes.AccessDenied, false, timeout.Token);
        Assert.Equal(PipeReason.AuthenticationFailed, (await fixture.NextAsync(timeout.Token)).Reason);
    }

    [WindowsTheory]
    [InlineData("root", IpcErrorCodes.RootNotFound, false)]
    [InlineData("disabled", IpcErrorCodes.RootDisabled, false)]
    [InlineData("missing-and-disabled", IpcErrorCodes.RootNotFound, false)]
    [InlineData("file", IpcErrorCodes.FileNotFound, false)]
    [InlineData("content", IpcErrorCodes.AccessDenied, false)]
    [InlineData("aggregate", IpcErrorCodes.IndexBusy, true)]
    [InlineData("credential-and-grant", IpcErrorCodes.AccessDenied, false)]
    [InlineData("missing-declaration", IpcErrorCodes.ServiceUnavailable, false)]
    public async Task ReplyUsesFreshGrantsAndNeverExposesARevokedPayload(string change, string code, bool retryable)
    {
        TaskCompletionSource atRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource proceed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        FixturePipeAuthorizationReader store = new(read: async (_, token) =>
        {
            if (Interlocked.Increment(ref checks) != 2)
            {
                return [new(1, true, true), new(2, true, true)];
            }

            atRelease.TrySetResult();
            await proceed.Task.WaitAsync(token);
            return change switch
            {
                "credential-and-grant" => null,
                "disabled" or "missing-and-disabled" => [new(1, true, false)],
                "content" => [new(1, false, true)],
                "missing-declaration" => [new(1, true, true)],
                _ => [],
            };
        });
        PipeReplyScope? scope = change == "missing-declaration" ? null : new(change switch
        {
            "file" => PipeScopeKind.File,
            "aggregate" => PipeScopeKind.Aggregate,
            _ => PipeScopeKind.Root,
        }, change == "missing-and-disabled" ? [new(1), new(2)] : [new(1, Content: true)]);

        int controlCalls = 0;
        await using Fixture fixture = new(new(Query: (_, _, _) => ValueTask.FromResult(SyntheticReply(scope)),
            Control: (_, _, _) =>
            {
                Interlocked.Increment(ref controlCalls);
                return ValueTask.FromResult<PipeReply>(new PipeReply.Failure(IpcErrorCodes.ServiceUnavailable));
            }), reader: store);
        using CancellationTokenSource timeout = new(Limit);
        using NamedPipeClientStream pipe = await fixture.ConnectAsync(IpcEndpoint.Query, timeout.Token);
        await OpenAsync(pipe, IpcEndpoint.Query, timeout.Token);
        Guid id = await SendAsync(pipe, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), timeout.Token);
        await atRelease.Task.WaitAsync(timeout.Token);
        proceed.TrySetResult();

        IpcError error = await AssertRejectionAsync(pipe, IpcEndpoint.Query, id, code, retryable, timeout.Token);
        Assert.DoesNotContain(SyntheticLabel, error.Message);
        PipeObservation observation = await fixture.NextAsync(timeout.Token);
        Assert.Equal(error.CorrelationId, observation.CorrelationId);
        Assert.Equal(change switch
        {
            "credential-and-grant" => PipeReason.AuthenticationFailed,
            "missing-declaration" => PipeReason.InvalidReply,
            _ => PipeReason.GrantRevoked,
        }, observation.Reason);
        Assert.Equal(1, store.Finds);
        Assert.Equal(2, store.Reads);
        Assert.Equal(0, controlCalls);
    }

    [WindowsTheory]
    [InlineData(IpcErrorCodes.IndexBusy, false, true)]
    [InlineData(IpcErrorCodes.ServiceUnavailable, false, true)]
    [InlineData(IpcErrorCodes.RootNotFound, false, true)]
    [InlineData(IpcErrorCodes.FileNotFound, false, true)]
    [InlineData(IpcErrorCodes.PathOutsideRoot, false, true)]
    [InlineData(IpcErrorCodes.RootDisabled, false, false)]
    [InlineData(IpcErrorCodes.AccessDenied, false, false)]
    [InlineData(IpcErrorCodes.ContentNotAvailable, false, false)]
    [InlineData(IpcErrorCodes.RootDisabled, true, false)]
    [InlineData(IpcErrorCodes.UnsupportedFileType, true, false)]
    public async Task OnlyNonDisclosingQueryFailuresCanOmitRootDependencies(string code, bool emptyAggregate, bool allowed)
    {
        int calls = 0;
        PipeReply failure = new PipeReply.Failure(code) { Scope = emptyAggregate ? new(PipeScopeKind.Aggregate, []) : null };
        await using Fixture fixture = new(new(Query: (_, _, _) =>
            ValueTask.FromResult(Interlocked.Increment(ref calls) == 1 ? failure : QueryResult())));
        using CancellationTokenSource timeout = new(Limit);
        using NamedPipeClientStream pipe = await fixture.ConnectAsync(IpcEndpoint.Query, timeout.Token);
        await OpenAsync(pipe, IpcEndpoint.Query, timeout.Token);

        Guid id = await SendAsync(pipe, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), timeout.Token);
        if (allowed)
        {
            Assert.Equal(code, (await ErrorAsync(pipe, IpcEndpoint.Query, id, timeout.Token)).Code);
            // The raw client can verify the server has not retired the session on a handler error.
            Guid next = await SendAsync(pipe, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), timeout.Token);
            Assert.NotNull((await ReplyAsync<ListIndexRootsResult>(pipe, IpcEndpoint.Query, QueryOperations.ListIndexRoots,
                next, timeout.Token)).Result);
        }
        else
        {
            IpcError reply = await AssertRejectionAsync(pipe, IpcEndpoint.Query, id, IpcErrorCodes.ServiceUnavailable, false, timeout.Token);
            PipeObservation observation = await fixture.NextAsync(timeout.Token);
            Assert.Equal(PipeReason.InvalidReply, observation.Reason);
            Assert.Equal(reply.CorrelationId, observation.CorrelationId);
        }
    }

    [WindowsTheory]
    [InlineData(IpcErrorCodes.RootDisabled, false, false, IpcErrorCodes.RootDisabled)]
    [InlineData(IpcErrorCodes.RootDisabled, false, true, IpcErrorCodes.RootDisabled)]
    [InlineData(IpcErrorCodes.RootDisabled, false, null, IpcErrorCodes.RootNotFound)]
    [InlineData(IpcErrorCodes.RootDisabled, null, false, IpcErrorCodes.ServiceUnavailable)]
    [InlineData(IpcErrorCodes.ContentNotAvailable, true, true, IpcErrorCodes.ContentNotAvailable)]
    [InlineData(IpcErrorCodes.ContentNotAvailable, true, null, IpcErrorCodes.FileNotFound)]
    public async Task ScopedQueryFailureUsesBothGrantSnapshots(
        string code, bool? enabledAtAdmission, bool? enabledAtRelease, string expected)
    {
        TaskCompletionSource atRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource proceed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        FixturePipeAuthorizationReader store = new(read: async (_, token) =>
        {
            if (Interlocked.Increment(ref checks) == 1)
            {
                return Grants(enabledAtAdmission);
            }

            atRelease.TrySetResult();
            await proceed.Task.WaitAsync(token);
            return Grants(enabledAtRelease);
        });
        bool file = code == IpcErrorCodes.ContentNotAvailable;
        PipeReply failure = new PipeReply.Failure(code) { Scope = new(file ? PipeScopeKind.File : PipeScopeKind.Root, [new(1, Content: file)]) };
        await using Fixture fixture = new(new(Query: (_, _, _) => ValueTask.FromResult(failure)), reader: store);
        using CancellationTokenSource timeout = new(Limit);
        using NamedPipeClientStream pipe = await fixture.ConnectAsync(IpcEndpoint.Query, timeout.Token);
        await OpenAsync(pipe, IpcEndpoint.Query, timeout.Token);
        Guid id = file
            ? await SendAsync(pipe, QueryOperations.ReadFile, new ReadFileRequest { FileId = 1 }, timeout.Token)
            : await SendAsync(pipe, QueryOperations.ListDirectory, new ListDirectoryRequest { RootId = 1, RelativePath = "" }, timeout.Token);
        await atRelease.Task.WaitAsync(timeout.Token);
        proceed.TrySetResult();

        IpcError reply = await ErrorAsync(pipe, IpcEndpoint.Query, id, timeout.Token);
        Assert.Equal(expected, reply.Code);
        Assert.False(reply.Retryable);
        if (code != expected)
        {
            await AssertClosedAsync(pipe, timeout.Token);
            PipeObservation observation = await fixture.NextAsync(timeout.Token);
            Assert.Equal(enabledAtAdmission is null ? PipeReason.InvalidReply : PipeReason.GrantRevoked, observation.Reason);
            Assert.Equal(reply.CorrelationId, observation.CorrelationId);
        }

        Assert.Equal(1, store.Finds);
        Assert.Equal(2, store.Reads);

        static IReadOnlyList<IpcRootGrant> Grants(bool? enabled) => enabled is { } value ? [new(1, true, value)] : [];
    }

    [WindowsTheory]
    [InlineData("denied")]
    [InlineData("store-failure")]
    [InlineData("deadline")]
    [InlineData("encode-failure")]
    public async Task CommittedControlWithWithheldReplyHasUnknownOutcome(string state)
    {
        using CancellationTokenSource timeout = new(Limit);
        using Process self = Process.GetCurrentProcess();
        TaskCompletionSource atRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Guid> requestCorrelation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        FixturePipeAuthorizationReader store = new(read: async (_, token) =>
        {
            if (Interlocked.Increment(ref checks) == 1)
            {
                return [];
            }

            switch (state)
            {
                case "denied":
                    return null;
                case "store-failure":
                    throw new IOException(SyntheticLabel);
                case "deadline":
                    atRelease.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    throw new InvalidOperationException("The test did not cancel the release read.");
                default:
                    throw new InvalidOperationException("The test did not expect a release read.");
            }
        });
        TestClock clock = new();
        PipeServerTiming timing = PipeServerTiming.Default with { Control = TimeSpan.FromSeconds(2) };
        PipeReply reply = state == "encode-failure" ? new UnencodableReply { Committed = true }
            : new PipeReply.Result<RemoveRootResult>(new() { RootId = 1 }) { Committed = true };
        await using Fixture fixture = new(new(Control: (_, _, _) => ValueTask.FromResult(reply)), timing, clock, reader: store,
            codec: new(ReadRequest: (body, endpoint, pinned, correlationId, policy) =>
            {
                if (endpoint == IpcEndpoint.Control && pinned.HasValue)
                {
                    requestCorrelation.TrySetResult(correlationId);
                }

                return IpcJson.ReadRequest(body, endpoint, pinned, correlationId, policy);
            }));
        await using NamedPipeClient client = new(new(fixture.OwnerSid), IpcEndpoint.Control, fixture.Instance, self.SafeHandle,
            static (endpoint, _) => ValueTask.FromResult(Handshake(endpoint)));
        await client.ConnectAsync(timeout.Token);
        Assert.NotNull((await client.OpenControlSessionAsync(timeout.Token)).Result);
        Task<IpcResponse<RemoveRootResult>> remove = client.SendAsync<RootIdRequest, RemoveRootResult>(
            ControlOperations.RemoveRoot, new() { RootId = 1 }, timeout.Token);
        if (state == "deadline")
        {
            await atRelease.Task.WaitAsync(timeout.Token);
            clock.Advance(timing.Control);
            IpcError error = Assert.IsType<IpcError>((await remove).Error);
            Assert.Equal(IpcErrorCodes.ControlTimeout, error.Code);
            Assert.False(error.Retryable);
            Assert.Contains("outcome is unknown", error.Message);
            Assert.Equal(await requestCorrelation.Task.WaitAsync(timeout.Token), error.CorrelationId);
            clock.Advance(timing.TerminalWrite);
        }
        else
        {
            IpcClientException unavailable = await Assert.ThrowsAsync<IpcClientException>(() => remove);
            Assert.Equal(IpcClientFailureKind.Disconnected, unavailable.Kind);
            Assert.True(unavailable.OutcomeUnknown);
            Assert.DoesNotContain(SyntheticLabel, unavailable.Message);
        }

        PipeObservation observation = await fixture.NextAsync(timeout.Token);
        Assert.Equal(PipeEvent.RequestFailed, observation.Event);
        Assert.Equal(IpcEndpoint.Control, observation.Endpoint);
        Assert.Equal(await requestCorrelation.Task.WaitAsync(timeout.Token), observation.CorrelationId);
        Assert.Equal(state switch
        {
            "denied" => PipeReason.AuthenticationFailed,
            "store-failure" => PipeReason.AuthorizationStoreFailed,
            "deadline" => PipeReason.RequestDeadline,
            "encode-failure" => PipeReason.InvalidReply,
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        }, observation.Reason);
        Assert.Equal(1, store.Finds);
        Assert.Equal(state == "encode-failure" ? 1 : 2, store.Reads);
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleaseReadCancellationDrainsBeforeTheSlotCanAcceptAgain(bool peerCloses)
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        FixturePipeAuthorizationReader store = new(read: async (_, token) =>
        {
            if (Interlocked.Increment(ref checks) == 2)
            {
                using CancellationTokenRegistration registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await release.Task;
            }

            return [];
        });
        Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();
        TestClock clock = new() { TimerCreated = due => timers.Writer.TryWrite(due) };
        PipeServerTiming timing = PipeServerTiming.Default with
        {
            Query = TimeSpan.FromSeconds(2),
            TerminalWrite = TimeSpan.FromSeconds(1),
        };
        using CancellationTokenSource timeout = new(Limit);
        await using Fixture fixture = new(new(Query: static (_, _, _) => ValueTask.FromResult(QueryResult())), timing, clock, reader: store);
        List<NamedPipeClientStream> occupied = [];
        try
        {
            for (int slot = 0; slot < 3; slot++)
            {
                occupied.Add(await fixture.ConnectAsync(IpcEndpoint.Query, timeout.Token));
            }

            using NamedPipeClientStream pipe = await fixture.ConnectAsync(IpcEndpoint.Query, timeout.Token);
            await OpenAsync(pipe, IpcEndpoint.Query, timeout.Token);
            while (timers.Reader.TryRead(out _))
            {
            }

            Guid id = await SendAsync(pipe, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), timeout.Token);
            await entered.Task.WaitAsync(timeout.Token);
            if (peerCloses)
            {
                while (await timers.Reader.ReadAsync(timeout.Token) != timing.PeerProbe)
                {
                }

                pipe.Dispose();
                clock.Advance(timing.PeerProbe);
                Assert.Equal(PipeReason.ConnectionFailed, (await fixture.NextAsync(timeout.Token)).Reason);
            }
            else
            {
                clock.Advance(timing.Query);
                IpcError error = await ErrorAsync(pipe, IpcEndpoint.Query, id, timeout.Token);
                Assert.Equal(IpcErrorCodes.IndexBusy, error.Code);
                Assert.True(error.Retryable);
                clock.Advance(timing.TerminalWrite);
                await AssertClosedAsync(pipe, timeout.Token);
            }

            await cancelled.Task.WaitAsync(timeout.Token);
            using NamedPipeClientStream waiting = NewClient(fixture.Names, IpcEndpoint.Query);
            await Assert.ThrowsAsync<TimeoutException>(() => waiting.ConnectAsync(100, timeout.Token));
            release.TrySetResult();
            using NamedPipeClientStream next = await fixture.ConnectAsync(IpcEndpoint.Query, timeout.Token);
            await OpenAsync(next, IpcEndpoint.Query, timeout.Token);
        }
        finally
        {
            release.TrySetResult();
            occupied.ForEach(static pipe => pipe.Dispose());
        }
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingHandshakeStoreReadClosesWithoutAReplyAndDrains(bool stop)
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FixturePipeAuthorizationReader reader = new(find: async (profile, token) =>
        {
            using CancellationTokenRegistration registration = token.Register(() => canceled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
            token.ThrowIfCancellationRequested();
            return FixturePipeAuthorizationReader.Find(profile);
        });
        TestClock clock = new();
        PipeServerTiming timing = PipeServerTiming.Default with { Handshake = TimeSpan.FromSeconds(2) };
        await using Fixture fixture = new(new(), timing, clock, reader: reader);
        using CancellationTokenSource timeout = new(Limit);
        using NamedPipeClientStream pipe = await fixture.ConnectAsync(IpcEndpoint.Query, timeout.Token);
        try
        {
            await SendAsync(pipe, QueryOperations.OpenSession, Handshake(), timeout.Token);
            await entered.Task.WaitAsync(timeout.Token);
            Task? stopping = null;
            if (stop)
            {
                stopping = fixture.StopAsync();
            }
            else
            {
                clock.Advance(timing.Handshake);
                Assert.Equal(PipeReason.HandshakeTimeout, (await fixture.NextAsync(timeout.Token)).Reason);
            }

            await canceled.Task.WaitAsync(timeout.Token);
            await AssertClosedAsync(pipe, timeout.Token);
            if (stopping is not null)
            {
                Assert.False(stopping.IsCompleted);
                release.TrySetResult();
                await stopping;
            }

            Assert.Equal(0, reader.Reads);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    internal static async Task<IpcError> AssertRejectionAsync(
        Stream stream, IpcEndpoint endpoint, Guid id, string code, bool retryable, CancellationToken token)
    {
        IpcError error = await ErrorAsync(stream, endpoint, id, token);
        Assert.Equal(code, error.Code);
        Assert.Equal(retryable, error.Retryable);
        await AssertClosedAsync(stream, token);
        return error;
    }

    internal static PipeReply SyntheticReply(PipeReplyScope? scope, long rootId = 1) =>
        new PipeReply.Result<ListIndexRootsResult>(new()
        {
            Roots = [new() { RootId = rootId, DisplayName = SyntheticLabel, Status = RootStatus.Ready, ContentAllowed = true, Enabled = true }],
        })
        { Scope = scope };
}
