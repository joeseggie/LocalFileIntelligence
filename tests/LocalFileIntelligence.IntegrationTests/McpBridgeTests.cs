using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using System.Text.Json;
using Json.Schema;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Search;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.McpServer.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService.Ipc;
using static LocalFileIntelligence.IntegrationTests.NamedPipeClientTests;
using static LocalFileIntelligence.IntegrationTests.NamedPipeEndpointTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using TestClock = LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests.TestClock;

namespace LocalFileIntelligence.IntegrationTests;

[Collection(nameof(WorkerHostCollection))]
[SupportedOSPlatform("windows")]
public sealed class McpBridgeTests
{
    private const string GenericMcpError = "The local indexing service could not complete the request.";
    private const string UnavailableMcpError = "The local indexing service is unavailable.";
    private const string BusyMcpError = "The index is busy or has changed. Retry within the deadline or restart paging.";
    private const string DeniedMcpError = "Access is denied.";
    private const string SizeMcpError = "The request or result exceeds a size limit. Narrow the request.";
    private const string VerificationFailedDiagnostic = "SERVER_VERIFICATION_FAILED";
    private const string VerificationUnavailableDiagnostic = "SERVER_VERIFICATION_UNAVAILABLE";
    private static readonly Lazy<JsonSchema> SearchOutputSchema = new(() =>
    {
        using JsonDocument catalogue = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tools.json")));
        JsonElement tool = Assert.Single(catalogue.RootElement.GetProperty("tools").EnumerateArray(),
            tool => tool.GetProperty("name").ValueEquals(QueryOperations.SearchFiles));
        return JsonSchema.Build(tool.GetProperty("outputSchema").Clone(), new BuildOptions
        {
            Dialect = Dialect.Draft202012,
            SchemaRegistry = new(),
        });
    });

    [WindowsFact]
    public async Task McpBridgeRejectsInvalidArgumentsAndUnsupportedPairsBeforeCreatingAClient()
    {
        using CancellationTokenSource test = new(Limit);
        int factoryCalls = 0;
        McpQueryClient bridge = new(() =>
        {
            factoryCalls++;
            return UnexpectedClient();
        });
        Assert.IsType<McpQueryOutcome.InvalidArguments>(await SearchBridgeAsync(bridge, test.Token, new() { Query = " " }));
        Assert.IsType<McpQueryOutcome.InvalidArguments>(
            await SearchBridgeAsync(bridge, test.Token, new() { Query = "synthetic", RootIds = [] }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            bridge.QueryAsync<GetIndexStatusRequest, GetIndexStatusResult>(QueryOperations.GetIndexStatus, new(), test.Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            bridge.QueryAsync<SearchFilesRequest, SearchContentResult>(QueryOperations.SearchFiles, new() { Query = "synthetic" }, test.Token));
        Assert.Equal(0, factoryCalls);
    }

    [WindowsTheory]
    [InlineData(nameof(Win32Exception), 6, IpcErrorCodes.ServiceUnavailable, UnavailableMcpError)]
    [InlineData(nameof(Win32Exception), 5, IpcErrorCodes.AccessDenied, DeniedMcpError)]
    [InlineData(nameof(SecurityException), null, IpcErrorCodes.AccessDenied, DeniedMcpError)]
    [InlineData(nameof(UnauthorizedAccessException), null, IpcErrorCodes.AccessDenied, DeniedMcpError)]
    public async Task McpBridgeRedactsClientSetupFailuresAndPreservesCallerCancellation(
        string kind, int? nativeError, string code, string message)
    {
        const string detail = "private synthetic Windows identity detail";
        using CancellationTokenSource test = new(Limit);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        TestClock clock = new();
        bool cancel = false;
        McpQueryClient bridge = new(() =>
        {
            clock.Advance(Budget);
            if (cancel)
            {
                caller.Cancel();
            }

            throw kind switch
            {
                nameof(Win32Exception) when nativeError is int error => new Win32Exception(error, detail),
                nameof(SecurityException) => new SecurityException(detail),
                nameof(UnauthorizedAccessException) => new UnauthorizedAccessException(detail),
                _ => new ArgumentOutOfRangeException(nameof(kind)),
            };
        }, clock, Budget);

        var result = Assert.IsType<McpQueryOutcome.Completed>(await SearchBridgeAsync(bridge, caller.Token));
        AssertBridgeError(result, code, message: message);
        Assert.Equal("CLIENT_SETUP_FAILED", result.DiagnosticCode);
        Assert.DoesNotContain(detail, result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("CLIENT_SETUP_FAILED", result.Text, StringComparison.Ordinal);

        cancel = true;
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SearchBridgeAsync(bridge, caller.Token));
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    [WindowsFact]
    public async Task McpBridgeChecksEncodedRequestsBeforeProcessWideAdmission()
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        McpQueryClient bridge = new(() => peer.CreateClient(Verified));
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<McpQueryOutcome> pending = SearchBridgeAsync(bridge, test.Token);
        IpcRequest admitted = await AcceptBridgeSearchAsync(peer, accept, test.Token);

        int factoryCalls = 0;
        McpQueryClient other = new(() =>
        {
            factoryCalls++;
            return UnexpectedClient();
        });
        string ampersands = string.Join('\\', Enumerable.Repeat(new string('&', 220), 50));
        string supplementary = string.Join('\\', Enumerable.Repeat(string.Concat(Enumerable.Repeat("\U0001F642", 100)), 60));
        AssertBridgeError(await other.QueryAsync<ListDirectoryRequest, ListDirectoryResult>(
            QueryOperations.ListDirectory, new() { RootId = 1, RelativePath = ampersands }, test.Token), IpcErrorCodes.SizeLimitExceeded);
        AssertBridgeError(await other.QueryAsync<GetDirectoryTreeRequest, GetDirectoryTreeResult>(
            QueryOperations.GetDirectoryTree, new() { RootId = 1, RelativePath = supplementary }, test.Token), IpcErrorCodes.SizeLimitExceeded);
        AssertBridgeError(await SearchBridgeAsync(other, test.Token), IpcErrorCodes.IndexBusy, retryable: true);
        Assert.Equal(0, factoryCalls);

        await peer.ReplyAsync(admitted, new PipeReply.Result<SearchFilesResult>(EmptyMetadataPage()), test.Token);
        AssertBridgeOutput(await pending, isError: false);
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsTheory]
    [InlineData(IpcErrorCodes.ProtocolVersionMismatch, IpcErrorCodes.ServiceUnavailable, true, false, GenericMcpError)]
    [InlineData(IpcErrorCodes.AccessDenied, IpcErrorCodes.AccessDenied, true, false, DeniedMcpError)]
    [InlineData(IpcErrorCodes.InvalidRequest, IpcErrorCodes.ServiceUnavailable, false, false, GenericMcpError)]
    [InlineData(IpcErrorCodes.UnknownOperation, IpcErrorCodes.ServiceUnavailable, false, false, GenericMcpError)]
    [InlineData("SYNTHETIC_PRIVATE_CODE", IpcErrorCodes.ServiceUnavailable, false, false, GenericMcpError)]
    [InlineData(IpcErrorCodes.ControlTimeout, IpcErrorCodes.ServiceUnavailable, false, false, UnavailableMcpError)]
    [InlineData(IpcErrorCodes.IndexBusy, IpcErrorCodes.IndexBusy, false, true, BusyMcpError)]
    [InlineData(IpcErrorCodes.ServiceUnavailable, IpcErrorCodes.ServiceUnavailable, false, true, UnavailableMcpError)]
    public async Task McpBridgeProjectsWireErrorsWithOnlyApprovedDetails(string wireCode, string projectedCode, bool handshake,
        bool retryable, string message)
    {
        const string peerMessage = @"private synthetic C:\outside\secret.txt";
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        McpQueryClient bridge = new(() => peer.CreateClient(Verified));
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<McpQueryOutcome> pending = SearchBridgeAsync(bridge, test.Token);
        await accept;
        IpcRequest request = await peer.ReadAsync(hasSession: false, test.Token);
        if (!handshake)
        {
            await peer.ReplyToHandshakeAsync(request, test.Token);
            request = await peer.ReadAsync(hasSession: true, test.Token);
        }

        Guid correlationId = Guid.NewGuid();
        bool versionMismatch = wireCode == IpcErrorCodes.ProtocolVersionMismatch;
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            protocolVersion = new { major = versionMismatch ? 2 : 1, minor = IpcProtocolVersion.Current.Minor },
            requestId = request.RequestId,
            error = new { code = wireCode, message = peerMessage, retryable = true, correlationId },
        });
        await IpcFrames.WriteAsync(peer.Pipe, body, test.Token);
        var result = Assert.IsType<McpQueryOutcome.Completed>(await pending);
        AssertBridgeError(result, projectedCode, retryable, correlationId, message);
        Assert.Equal(versionMismatch ? IpcErrorCodes.ProtocolVersionMismatch : null, result.DiagnosticCode);
        Assert.DoesNotContain("private synthetic", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("SYNTHETIC_PRIVATE_CODE", result.Text, StringComparison.Ordinal);
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsTheory]
    [InlineData(IpcClientFailureKind.ConnectUnavailable, null, IpcErrorCodes.ServiceUnavailable, true, UnavailableMcpError, null)]
    [InlineData(IpcClientFailureKind.Disconnected, null, IpcErrorCodes.ServiceUnavailable, true, UnavailableMcpError, null)]
    [InlineData(IpcClientFailureKind.HandshakeDeadline, null, IpcErrorCodes.IndexBusy, true, BusyMcpError, null)]
    [InlineData(IpcClientFailureKind.RequestDeadline, null, IpcErrorCodes.IndexBusy, true, BusyMcpError, null)]
    [InlineData(IpcClientFailureKind.ConnectionAccessDenied, null, IpcErrorCodes.AccessDenied, false, DeniedMcpError, null)]
    [InlineData(IpcClientFailureKind.CapabilityUnavailable, null, IpcErrorCodes.AccessDenied, false, DeniedMcpError, null)]
    [InlineData(IpcClientFailureKind.ServerVerificationFailed, null, IpcErrorCodes.ServiceUnavailable, false, UnavailableMcpError,
        VerificationFailedDiagnostic)]
    [InlineData(IpcClientFailureKind.ServerVerificationUnavailable, null, IpcErrorCodes.ServiceUnavailable, false, UnavailableMcpError,
        VerificationUnavailableDiagnostic)]
    [InlineData(IpcClientFailureKind.ProtocolError, IpcErrorCodes.ProtocolVersionMismatch, IpcErrorCodes.ServiceUnavailable, false,
        GenericMcpError, IpcErrorCodes.ProtocolVersionMismatch)]
    [InlineData(IpcClientFailureKind.ProtocolError, IpcErrorCodes.InvalidRequest, IpcErrorCodes.ServiceUnavailable, false,
        GenericMcpError, null)]
    [InlineData(IpcClientFailureKind.InvalidRequest, IpcErrorCodes.SizeLimitExceeded, IpcErrorCodes.SizeLimitExceeded, false,
        SizeMcpError, null)]
    [InlineData(IpcClientFailureKind.InvalidRequest, IpcErrorCodes.InvalidRequest, IpcErrorCodes.ServiceUnavailable, false,
        GenericMcpError, null)]
    [InlineData(IpcClientFailureKind.Disposed, null, IpcErrorCodes.ServiceUnavailable, false, GenericMcpError, null)]
    public async Task McpBridgeProjectsClassifiedClientFailures(IpcClientFailureKind kind, string? protocolCode, string projectedCode,
        bool retryable, string message, string? diagnosticCode)
    {
        using CancellationTokenSource test = new(Limit);
        Guid first = await AssertProjectionAsync(deadlineElapsed: false);
        Assert.NotEqual(first, await AssertProjectionAsync(deadlineElapsed: !retryable));

        async Task<Guid> AssertProjectionAsync(bool deadlineElapsed)
        {
            TestClock clock = new();
            McpQueryClient bridge = new(() =>
            {
                IpcClientException failure = new(kind, protocolCode: protocolCode);
                if (deadlineElapsed)
                {
                    // Advance after classification, before the bridge observes the failure.
                    clock.Advance(Budget);
                }

                throw failure;
            }, clock, Budget);
            var result = Assert.IsType<McpQueryOutcome.Completed>(await SearchBridgeAsync(bridge, test.Token));
            Assert.Equal(diagnosticCode, result.DiagnosticCode);
            return AssertBridgeError(result, projectedCode, retryable, message: message);
        }
    }

    [WindowsFact]
    public async Task McpBridgeRejectsReplyVersionDriftWithoutUsingItsCorrelation()
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        McpQueryClient bridge = new(() => peer.CreateClient(Verified));
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<McpQueryOutcome> pending = SearchBridgeAsync(bridge, test.Token);
        IpcRequest request = await AcceptBridgeSearchAsync(peer, accept, test.Token, new(1, 0));
        Assert.Equal(new(1, 0), request.ProtocolVersion);
        Guid peerId = Guid.NewGuid();
        var error = IpcResponse<SearchFilesResult>.Failure(IpcProtocolVersion.Current, request.RequestId,
            IpcError.Create(IpcErrorCodes.IndexBusy, peerId, retryable: true));
        await IpcFrames.WriteAsync(peer.Pipe, IpcJson.WriteResponse(error, IpcEndpoint.Query, request.Operation, peerId), test.Token);

        var result = Assert.IsType<McpQueryOutcome.Completed>(await pending);
        Assert.NotEqual(peerId, AssertBridgeError(result, IpcErrorCodes.ServiceUnavailable, message: GenericMcpError));
        Assert.Equal(IpcErrorCodes.ProtocolVersionMismatch, result.DiagnosticCode);
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsFact]
    public async Task McpBridgeDoesNotReplayABrokenReplyOnTheNextCall()
    {
        using CancellationTokenSource test = new(Limit);
        using Peer broken = new(IpcEndpoint.Query);
        using Peer fresh = new(IpcEndpoint.Query);
        int factories = 0;
        McpQueryClient bridge = new(() => (++factories == 1 ? broken : fresh).CreateClient(Verified));
        Task accept = broken.Pipe.WaitForConnectionAsync(test.Token);
        Task<McpQueryOutcome> pending = SearchBridgeAsync(bridge, test.Token, new() { Query = "first synthetic request" });
        IpcRequest first = await AcceptBridgeSearchAsync(broken, accept, test.Token);
        await broken.Pipe.WriteAsync(new byte[] { 16, 0, 0, 0, (byte)'{' }, test.Token);
        broken.Pipe.Dispose();
        AssertBridgeError(await pending, IpcErrorCodes.ServiceUnavailable, retryable: true);
        Assert.Equal(1, factories);

        accept = fresh.Pipe.WaitForConnectionAsync(test.Token);
        pending = SearchBridgeAsync(bridge, test.Token, new() { Query = "next synthetic request" });
        IpcRequest next = await AcceptBridgeSearchAsync(fresh, accept, test.Token);
        Assert.NotEqual(first.RequestId, next.RequestId);
        Assert.Equal("next synthetic request", Assert.IsType<IpcRequest<SearchFilesRequest>>(next).Payload.Query);
        await fresh.ReplyAsync(next, new PipeReply.Result<SearchFilesResult>(EmptyMetadataPage()), test.Token);
        AssertBridgeOutput(await pending, isError: false);
        Assert.Equal(2, factories);
        await AssertClosedAsync(fresh.Pipe, test.Token);
    }

    [WindowsTheory]
    [InlineData(IpcClientFailureKind.ServerVerificationFailed, IpcErrorCodes.ServiceUnavailable, VerificationFailedDiagnostic)]
    [InlineData(IpcClientFailureKind.ServerVerificationUnavailable, IpcErrorCodes.ServiceUnavailable, VerificationUnavailableDiagnostic)]
    [InlineData(IpcClientFailureKind.CapabilityUnavailable, IpcErrorCodes.AccessDenied, null)]
    public async Task McpBridgeFailsClosedBeforeSendingCredentials(IpcClientFailureKind kind, string expected, string? diagnosticCode)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        PipeClientHooks hooks = kind == IpcClientFailureKind.CapabilityUnavailable ? Verified with { ReadCapability = null } : Verified with
        {
            VerifyServer = (_, _, _) => ValueTask.FromResult(kind == IpcClientFailureKind.ServerVerificationFailed
                ? PipeServerVerification.Failed : PipeServerVerification.Unavailable),
            ReadCapability = static (_, _) => throw new Xunit.Sdk.XunitException("Unverified IPC must not load a capability."),
        };
        McpQueryClient bridge = new(() => peer.CreateClient(hooks));
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<McpQueryOutcome> pending = SearchBridgeAsync(bridge, test.Token);
        await accept;
        var result = Assert.IsType<McpQueryOutcome.Completed>(await pending);
        AssertBridgeError(result, expected);
        Assert.Equal(diagnosticCode, result.DiagnosticCode);
        if (diagnosticCode is not null)
        {
            Assert.DoesNotContain(diagnosticCode, result.Text, StringComparison.Ordinal);
        }

        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsFact]
    public async Task McpBridgeRejectsAControlClientBeforeConnecting()
    {
        PipeClientHooks hooks = Verified with
        {
            ConnectPipe = static (_, _) => throw new Xunit.Sdk.XunitException("The MCP bridge must not connect to owner control."),
        };
        McpQueryClient bridge = new(() => new(CurrentOwner(), IpcEndpoint.Control, Guid.NewGuid(), hooks));
        AssertBridgeError(await SearchBridgeAsync(bridge, CancellationToken.None),
            IpcErrorCodes.ServiceUnavailable, message: GenericMcpError);
    }

    [WindowsFact]
    public async Task McpBridgeDeadlineWhileConnectingToAnAbsentPipeIsUnavailable()
    {
        using CancellationTokenSource test = new(Limit);
        TestClock clock = new();
        TaskCompletionSource connecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PipeClientHooks hooks = new(ConnectPipe: (pipe, token) =>
        {
            Task connect = pipe.ConnectAsync(Timeout.Infinite, token);
            connecting.SetResult();
            return connect;
        });
        McpQueryClient bridge = new(() => new(CurrentOwner(), IpcEndpoint.Query, Guid.NewGuid(), hooks), clock, Budget);
        Task<McpQueryOutcome> pending = SearchBridgeAsync(bridge, test.Token);
        await connecting.Task.WaitAsync(test.Token);
        clock.Advance(Budget);
        AssertBridgeError(await pending.WaitAsync(test.Token), IpcErrorCodes.ServiceUnavailable, retryable: true);
    }

    [WindowsTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task McpBridgeDeadlinesAfterConnectAreBusy(bool send, bool transportDeadline)
    {
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        TestClock clock = new();
        PipeClientHooks hooks = transportDeadline ? Verified with
        {
            Clock = clock,
            HandshakeBudget = send ? null : Budget,
            RequestBudget = send ? Budget : null,
        } : Verified;
        McpQueryClient bridge = new(() => peer.CreateClient(hooks), transportDeadline ? new TestClock() : clock,
            transportDeadline ? Budget * 2 : Budget);
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<McpQueryOutcome> pending = SearchBridgeAsync(bridge, test.Token);
        if (send)
        {
            await AcceptBridgeSearchAsync(peer, accept, test.Token);
        }
        else
        {
            await accept;
            await peer.ReadAsync(hasSession: false, test.Token);
        }

        clock.Advance(Budget);
        AssertBridgeError(await pending.WaitAsync(test.Token), IpcErrorCodes.IndexBusy, retryable: true);
        await AssertClosedAsync(peer.Pipe, test.Token);
    }

    [WindowsFact]
    public async Task McpBridgeCallerCancellationWinsOverItsDeadline()
    {
        using CancellationTokenSource test = new(Limit);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        TestClock clock = new();
        TaskCompletionSource connecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource complete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PipeClientHooks hooks = new(ConnectPipe: async (_, token) =>
        {
            connecting.SetResult();
            await complete.Task.WaitAsync(test.Token);
            token.ThrowIfCancellationRequested();
        });
        McpQueryClient bridge = new(() => new(CurrentOwner(), IpcEndpoint.Query, Guid.NewGuid(), hooks), clock, Budget);
        Task<McpQueryOutcome> pending = SearchBridgeAsync(bridge, caller.Token);
        await connecting.Task.WaitAsync(test.Token);
        clock.Advance(Budget);
        await caller.CancelAsync();
        complete.SetResult();
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(test.Token));
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    [WindowsFact]
    public async Task McpBridgePreservesServiceSizedPagesAndRejectsOversizedCopies()
    {
        using var data = new ContentSearchFixture();
        using var store = await data.OpenAsync();
        var root = await ContentSearchFixture.AddRootAsync(store, "mcp-metadata-size", content: false);
        string part = new string('\u754c', 225) + "&'";
        await MetadataSearchQueriesTests.AddMetadataEntryAsync(store, root.Id, part, directory: true);
        for (int index = 0; index < 60; index++)
        {
            await MetadataSearchQueriesTests.AddMetadataEntryAsync(store, root.Id, $@"{part}\match-{index:D2}-{part}.txt");
        }

        var grants = await MetadataSearchQueriesTests.ReadGrantsAsync(store);
        MetadataSearchHandler handler = new(new MetadataSearchQueries(new SqliteMetadataSearchReader(store),
            new ContentSearchFixture.Probe(), static _ => false, TimeProvider.System, TimeSpan.FromSeconds(5)));
        IpcCredential credential = ContentSearchFixture.QueryCredential;
        PipeRequestContext context = new(Guid.NewGuid(), credential.Id, IpcEndpoint.Query, grants, credential, IpcVersionPolicy.Default);
        SearchFilesRequest search = new() { Query = "match", Limit = 100 };
        using CancellationTokenSource test = new(Limit);
        using Peer peer = new(IpcEndpoint.Query);
        McpQueryClient bridge = new(() => peer.CreateClient(Verified));
        Task accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        Task<McpQueryOutcome> pending = SearchBridgeAsync(bridge, test.Token, search);
        IpcRequest request = await AcceptBridgeSearchAsync(peer, accept, test.Token);
        var reply = Assert.IsType<PipeReply.Result<SearchFilesResult>>(await handler.ReadAsync(context, request, test.Token));
        SearchFilesResult page = reply.Value;
        Assert.NotNull(page.NextOffset);
        await peer.ReplyAsync(request, reply, test.Token);
        var completed = Assert.IsType<McpQueryOutcome.Completed>(await pending);
        JsonElement result = AssertBridgeOutput(completed, isError: false).GetProperty("data");
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(IpcJson.SerializeResult(page)), result));
        Assert.InRange(OriginalEnvelopeSize(IpcJson.SerializeResult(page)), 240 * 1024, IpcLimits.MaxMcpResultCopiesBytes);
        Assert.Equal("file", result.GetProperty("entries")[0].GetProperty("entryType").GetString());
        Assert.Equal(ContentSearchFixture.Stamp, result.GetProperty("entries")[0].GetProperty("modifiedAt").GetString());

        await AssertClosedAsync(peer.Pipe, test.Token);
        peer.Pipe.Disconnect();
        accept = peer.Pipe.WaitForConnectionAsync(test.Token);
        pending = SearchBridgeAsync(bridge, test.Token, search);
        IpcRequest next = await AcceptBridgeSearchAsync(peer, accept, test.Token);
        SearchFilesResult oversized = new()
        {
            Entries = [.. page.Entries, .. page.Entries.Take(3)],
            NextOffset = page.NextOffset,
            IndexRevision = page.IndexRevision,
            Partial = page.Partial,
        };
        Assert.False(BrowseSize.Fits(oversized));
        await peer.ReplyAsync(next, new PipeReply.Result<SearchFilesResult>(oversized), test.Token);
        AssertBridgeError(await pending, IpcErrorCodes.SizeLimitExceeded);
    }

    [Theory]
    [InlineData("ascii")]
    [InlineData("&'")]
    [InlineData("\u754c")]
    [InlineData("\U0001F642")]
    public void McpCopySizeStillMatchesTheOriginalEscapedBudget(string text)
    {
        byte[] utf8 = IpcJson.SerializeResult(new { text });
        Assert.Equal(OriginalEnvelopeSize(utf8), McpResultCopies.EnvelopeSize(utf8));
    }

    [Fact]
    public void McpCopyBudgetStillReservesACommaOnTheFirstMember()
    {
        int remaining = IpcLimits.MaxMcpResultCopiesBytes - OriginalEnvelopeSize("[]"u8);
        const string emptyItem = "\"\"";
        int quoteCost = emptyItem.Length + JsonEncodedText.Encode(emptyItem).EncodedUtf8Bytes.Length;
        string maximum = new('x', (remaining - quoteCost - 2) / 2);
        Assert.True(BrowseSize.Start(Array.Empty<string>()).TryAdd(maximum));
        Assert.True(BrowseSize.Fits(new[] { maximum + "x" }));
        Assert.False(BrowseSize.Start(Array.Empty<string>()).TryAdd(maximum + "x"));
    }

    internal static JsonElement AssertBridgeOutput(McpQueryOutcome outcome, bool isError)
    {
        var result = Assert.IsType<McpQueryOutcome.Completed>(outcome);
        Assert.Equal(isError, result.IsError);
        Assert.Equal(!isError, result.StructuredContent.GetProperty("ok").GetBoolean());
        Assert.Equal(result.Text, result.StructuredContent.GetRawText());
        Assert.Equal(result.Text, Encoding.UTF8.GetString(result.Utf8));
        Assert.True(SearchOutputSchema.Value.Evaluate(result.StructuredContent,
            new EvaluationOptions { RequireFormatValidation = true }).IsValid);
        return result.StructuredContent;
    }

    internal static Guid AssertBridgeError(McpQueryOutcome outcome, string code, bool retryable = false,
        Guid? correlationId = null, string? message = null)
    {
        JsonElement error = AssertBridgeOutput(outcome, isError: true).GetProperty("error");
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.Equal(message ?? IpcErrorCodes.KnownMessage(code), error.GetProperty("message").GetString());
        Assert.Equal(retryable, error.GetProperty("retryable").GetBoolean());
        Guid actual = error.GetProperty("correlationId").GetGuid();
        Assert.NotEqual(Guid.Empty, actual);
        if (correlationId is { } expected)
        {
            Assert.Equal(expected, actual);
        }

        return actual;
    }

    private static Task<McpQueryOutcome> SearchBridgeAsync(McpQueryClient bridge, CancellationToken token,
        SearchFilesRequest? request = null) => bridge.QueryAsync<SearchFilesRequest, SearchFilesResult>(
            QueryOperations.SearchFiles, request ?? new() { Query = "synthetic" }, token);

    private static async Task<IpcRequest> AcceptBridgeSearchAsync(Peer peer, Task accept, CancellationToken token,
        IpcProtocolVersion? pin = null)
    {
        await accept;
        await peer.ReplyToHandshakeAsync(await peer.ReadAsync(hasSession: false, token), token, pin);
        return Assert.IsType<IpcRequest<SearchFilesRequest>>(await peer.ReadAsync(hasSession: true, token));
    }

    private static NamedPipeClient UnexpectedClient() =>
        throw new Xunit.Sdk.XunitException("This MCP request must not create an IPC client.");

    private static SearchFilesResult EmptyMetadataPage() => new()
    {
        Entries = [],
        NextOffset = null,
        IndexRevision = 0,
        Partial = false,
    };

    private static int OriginalEnvelopeSize(ReadOnlySpan<byte> data)
    {
        string json = $"{{\"ok\":true,\"data\":{Encoding.UTF8.GetString(data)}}}";
        return Encoding.UTF8.GetByteCount(json) + JsonEncodedText.Encode(json).EncodedUtf8Bytes.Length + 2;
    }
}
