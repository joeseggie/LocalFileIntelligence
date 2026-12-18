using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.WindowsService.Ipc;

internal sealed record PipeSession(IpcEndpoint Endpoint, Guid Id, VerifiedPipeClient Client, IpcProtocolVersion Version);

internal sealed record PipeDispatch(
    Func<PipeRequestContext, IpcRequest, CancellationToken, ValueTask<PipeReply>>? Query = null,
    Func<PipeRequestContext, IpcRequest, CancellationToken, ValueTask<PipeReply>>? Control = null,
    Func<PipeRequestContext, IpcRequest, CancellationToken, ValueTask<PipeReply>>? Dashboard = null,
    Func<PipeRequestContext, IpcRequest, CancellationToken, ValueTask<PipeReply>>? ManagedRoots = null,
    Func<PipeRequestContext, IpcRequest, CancellationToken, ValueTask<PipeReply>>? Settings = null,
    Func<PipeRequestContext, IpcRequest, CancellationToken, ValueTask<PipeReply>>? Activity = null,
    Func<PipeRequestContext, IpcRequest, CancellationToken, ValueTask<PipeReply>>? Roots = null,
    Func<RootSettlementTicket>? RegisterRootSettlement = null);

internal sealed record PipeCodecHooks(
    Func<ReadOnlyMemory<byte>, IpcEndpoint, IpcProtocolVersion?, Guid, IpcVersionPolicy, IpcDecodedRequest>? ReadRequest = null,
    Func<IpcRequestReadResult.Rejected, IpcEndpoint, Guid, IpcProtocolVersion, IpcVersionPolicy, byte[]>? WriteRejection = null,
    IpcVersionPolicy? VersionPolicy = null);

internal abstract record PipeReply
{
    internal PipeReplyScope? Scope { get; init; }
    internal bool Committed { get; init; }

    internal abstract byte[] Encode(IpcEndpoint endpoint, IpcRequest request, Guid correlationId,
        IpcProtocolVersion version, IpcVersionPolicy policy);

    internal sealed record Result<T>(T Value) : PipeReply where T : class
    {
        internal override byte[] Encode(IpcEndpoint endpoint, IpcRequest request, Guid correlationId,
            IpcProtocolVersion version, IpcVersionPolicy policy) =>
            IpcJson.WriteResponse(IpcResponse<T>.Success(version, request.RequestId, Value),
                endpoint, request.Operation, correlationId, policy, allowSizeFallback: !Committed || endpoint != IpcEndpoint.Control);
    }

    internal sealed record Failure(string Code, bool Retryable = false, ExclusionRuleError? Rule = null) : PipeReply
    {
        internal PipeReason? DiagnosticReason { get; init; }

        internal override byte[] Encode(IpcEndpoint endpoint, IpcRequest request, Guid correlationId,
            IpcProtocolVersion version, IpcVersionPolicy policy) =>
            IpcJson.WriteOperationError(version, request.RequestId, IpcError.Create(Code, correlationId, Retryable, Rule),
                endpoint, request.Operation, correlationId, policy);
    }
}

[SupportedOSPlatform("windows")]
internal sealed class PipeSessionDispatcher(
    PipeServerTiming timing, TimeProvider clock, Action<PipeObservation> observe, PipeAuthorization? authorization,
    PipeDispatch? dispatch = null, PipeCodecHooks? codec = null)
{
    private readonly IpcVersionPolicy _versionPolicy = codec?.VersionPolicy ?? IpcVersionPolicy.Default;
    private readonly TimeSpan _peerProbe = timing.PeerProbe > TimeSpan.Zero
        && timing.PeerProbe <= timing.Query && timing.PeerProbe <= timing.Control
        ? timing.PeerProbe : throw new ArgumentOutOfRangeException(nameof(timing), "Invalid IPC peer probe interval.");

    internal async Task RunAsync(NamedPipeServerStream stream, IpcEndpoint endpoint, Action disconnect,
        CancellationToken stop, CancellationToken retire)
    {
        using CancellationTokenSource connection = CancellationTokenSource.CreateLinkedTokenSource(stop, retire);
        PipeSession? session = null;
        while (!connection.IsCancellationRequested)
        {
            Guid correlationId = Guid.NewGuid();
            Guid? requestId = null;
            IpcProtocolVersion replyVersion = session?.Version ?? _versionPolicy.Maximum;
            using CancellationTokenSource idleBudget = new(session is null ? timing.Handshake : timing.Idle, clock);
            using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(connection.Token, idleBudget.Token);
            using CancellationTokenSource peerLost = new();
            CancellationTokenSource? deadline = null;
            long frameStarted = 0;
            CancellationTokenSource? request = null;
            RootSettlementTicket? frameSettlement = null;
            Task<PreparedReply>? outstanding = null;
            Task? peerCancellation = null;
            try
            {
                byte[]? body;
                try
                {
                    body = await IpcFrames.ReadAsync(stream, idle.Token, BeginFrame).ConfigureAwait(false);
                }
                catch (InvalidDataException)
                {
                    Report(PipeReason.InvalidLength);
                    return;
                }
                catch (EndOfStreamException)
                {
                    Report(PipeReason.TruncatedFrame);
                    return;
                }
                catch (Exception error) when (IsStreamFailure(error))
                {
                    Report(PipeReason.ConnectionFailed, WindowsPipeHandles.ErrorCode(error));
                    return;
                }

                if (body is null)
                {
                    return;
                }

                IpcDecodedRequest decoded;
                try
                {
                    decoded = (codec?.ReadRequest ?? IpcJson.ReadRequest)(
                        body, endpoint, session?.Version, correlationId, _versionPolicy);
                }
                catch (Exception error) when (IsCodecFailure(error))
                {
                    Report(PipeReason.CodecFailed);
                    return;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(body);
                }

                if (decoded.Outcome is not { } read)
                {
                    Report(PipeReason.CodecFailed);
                    return;
                }

                requestId = read switch
                {
                    IpcRequestReadResult.Accepted accepted => accepted.Request.RequestId,
                    IpcRequestReadResult.Rejected rejected => rejected.RequestId,
                    _ => throw new InvalidOperationException("The IPC decoder returned no outcome."),
                };
                replyVersion = session?.Version ?? _versionPolicy.SelectReplyVersion(decoded.OfferedVersion);
                CancellationToken token = request?.Token ?? throw new InvalidOperationException("The IPC frame has no deadline.");
                PreparedReply? prepared = null;
                if (read is IpcRequestReadResult.Accepted entry && !token.IsCancellationRequested)
                {
                    outstanding = PrepareAsync(stream, endpoint, session, entry.Request, correlationId, replyVersion,
                        frameStarted, frameSettlement, token);
                    using CancellationTokenSource probeStop = CancellationTokenSource.CreateLinkedTokenSource(token);
                    Task<PeerFailure?> probe = WatchPeerAsync(stream, probeStop.Token);
                    await Task.WhenAny(outstanding, probe).ConfigureAwait(false);
                    await probeStop.CancelAsync().ConfigureAwait(false);
                    if (await probe.ConfigureAwait(false) is { } failed)
                    {
                        peerCancellation = peerLost.CancelAsync();
                        Report(PipeReason.ConnectionFailed, failed.NativeError);
                    }
                    else
                    {
                        try
                        {
                            prepared = await outstanding.WaitAsync(token).ConfigureAwait(false);
                            outstanding = null;
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                        }
                    }
                }

                using (prepared)
                {
                    bool expired = deadline?.IsCancellationRequested == true
                        || session is null && idleBudget.IsCancellationRequested;
                    // Select once from the sources, not the linked token. Stop wins over retirement.
                    bool retiring = retire.IsCancellationRequested;
                    if (peerLost.IsCancellationRequested)
                    {
                        return;
                    }

                    if (stop.IsCancellationRequested)
                    {
                        if (session is not null && endpoint == IpcEndpoint.Query && requestId.HasValue)
                        {
                            await WriteTerminalAsync(IpcError.Create(IpcErrorCodes.ServiceUnavailable, correlationId, retryable: true),
                                reason: null, stopping: true).ConfigureAwait(false);
                        }

                        return;
                    }

                    if (retiring)
                    {
                        return;
                    }

                    if (expired)
                    {
                        if (session is null)
                        {
                            Report(PipeReason.HandshakeTimeout);
                        }
                        else
                        {
                            bool query = endpoint == IpcEndpoint.Query;
                            await WriteTerminalAsync(IpcError.Create(query ? IpcErrorCodes.IndexBusy : IpcErrorCodes.ControlTimeout,
                                correlationId, retryable: query), PipeReason.RequestDeadline).ConfigureAwait(false);
                        }

                        return;
                    }

                    if (read is IpcRequestReadResult.Rejected rejection)
                    {
                        await WriteTerminalAsync(rejection.Error, ReasonFor(rejection.Error.Code)).ConfigureAwait(false);
                        return;
                    }

                    if (prepared?.Rejection is { } denial)
                    {
                        if (prepared.Committed)
                        {
                            Report(denial.Reason);
                        }
                        else
                        {
                            await WriteTerminalAsync(IpcError.Create(denial.Code, correlationId, denial.Retryable), denial.Reason)
                                .ConfigureAwait(false);
                        }

                        return;
                    }

                    if (prepared?.DiagnosticReason is { } reason)
                    {
                        Report(reason);
                    }

                    if (!await WriteAsync(prepared?.Body ?? throw new InvalidOperationException("The IPC reply is missing."), token)
                        .ConfigureAwait(false))
                    {
                        return;
                    }

                    session ??= prepared.Session;
                }
            }
            catch (OperationCanceledException) when (request?.IsCancellationRequested ?? idle.IsCancellationRequested)
            {
                Report(session is null ? PipeReason.HandshakeTimeout
                    : deadline is null ? PipeReason.IdleTimeout : PipeReason.RequestDeadline);

                return;
            }
            finally
            {
                try
                {
                    if (outstanding is not null)
                    {
                        disconnect();
                        // Retain the instance until cancellation, handler and authorization I/O settle.
                        if (peerCancellation is not null)
                        {
                            try
                            {
                                await peerCancellation.ConfigureAwait(false);
                            }
                            catch (AggregateException)
                            {
                                Report(PipeReason.HandlerFailed);
                            }
                        }

                        try
                        {
                            using PreparedReply drained = await outstanding.ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (request?.IsCancellationRequested == true)
                        {
                        }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            Report(PipeReason.HandlerFailed);
                        }
                    }
                }
                finally
                {
                    request?.Dispose();
                    deadline?.Dispose();
                    frameSettlement?.Dispose();
                }
            }

            CancellationToken BeginFrame()
            {
                frameStarted = clock.GetTimestamp();
                deadline = new(endpoint == IpcEndpoint.Query ? timing.Query : timing.Control, clock);
                request = CancellationTokenSource.CreateLinkedTokenSource(connection.Token, deadline.Token, peerLost.Token,
                    session is null ? idleBudget.Token : CancellationToken.None);
                if (session is not null && endpoint == IpcEndpoint.Control
                    && dispatch is { Control: null, Roots: not null, RegisterRootSettlement: { } registerRootSettlement })
                {
                    frameSettlement = registerRootSettlement();
                }

                return request.Token;
            }

            void Report(PipeReason reason, int? nativeError = null)
            {
                if (!connection.IsCancellationRequested)
                {
                    observe(new(PipeEvent.RequestFailed, reason, endpoint, correlationId, nativeError));
                }
            }

            async Task WriteTerminalAsync(IpcError error, PipeReason? reason, bool stopping = false)
            {
                if (requestId is null)
                {
                    if (reason.HasValue)
                    {
                        Report(reason.Value);
                    }
                    return;
                }

                using CancellationTokenSource budget = new(timing.TerminalWrite, clock);
                using CancellationTokenSource terminal = CancellationTokenSource.CreateLinkedTokenSource(
                    budget.Token, stopping ? CancellationToken.None : retire);
                byte[]? reply = null;
                try
                {
                    if (terminal.IsCancellationRequested)
                    {
                        return;
                    }

                    if (ProbePeer(stream) is { } failed)
                    {
                        Report(PipeReason.ConnectionFailed, failed.NativeError);
                        return;
                    }

                    try
                    {
                        reply = (codec?.WriteRejection ?? IpcJson.WriteRejection)(
                            new(requestId, error), endpoint, correlationId, replyVersion, _versionPolicy);
                    }
                    catch (Exception failure) when (IsCodecFailure(failure))
                    {
                        Report(PipeReason.InvalidReply);
                        return;
                    }

                    if (reason.HasValue)
                    {
                        Report(reason.Value);
                    }

                    if (await WriteAsync(reply, terminal.Token).ConfigureAwait(false))
                    {
                        // DisconnectNamedPipe discards unread bytes. Give the peer the remaining budget to read.
                        await WatchPeerAsync(stream, terminal.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (terminal.IsCancellationRequested)
                {
                }
                finally
                {
                    if (reply is not null)
                    {
                        CryptographicOperations.ZeroMemory(reply);
                    }
                }
            }

            async ValueTask<bool> WriteAsync(byte[] reply, CancellationToken token)
            {
                try
                {
                    await IpcFrames.WriteAsync(stream, reply, token).ConfigureAwait(false);
                    return true;
                }
                catch (Exception error) when (IsStreamFailure(error))
                {
                    Report(PipeReason.ConnectionFailed, WindowsPipeHandles.ErrorCode(error));
                    return false;
                }
            }
        }
    }

    private async Task<PeerFailure?> WatchPeerAsync(NamedPipeServerStream stream, CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_peerProbe, clock, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (ProbePeer(stream) is { } failure)
                {
                    return failure;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
    }

    private static PeerFailure? ProbePeer(NamedPipeServerStream stream)
    {
        try
        {
            return WindowsPipeHandles.PeekFailure(stream.SafePipeHandle) is { } error ? new(error) : null;
        }
        catch (ObjectDisposedException)
        {
            return new(null);
        }
    }

    private sealed record PeerFailure(int? NativeError);

    private async Task<PreparedReply> PrepareAsync(NamedPipeServerStream stream, IpcEndpoint endpoint,
        PipeSession? session, IpcRequest request, Guid correlationId, IpcProtocolVersion version,
        long frameStarted, RootSettlementTicket? frameSettlement, CancellationToken token)
    {
        byte[]? body = null;
        bool committed = false;
        IDisposable? rootSettlement = null;
        try
        {
            bool rootSettlementBusy = false;
            if (session is not null && endpoint == IpcEndpoint.Control
                && IsRootManagementRequest(request.Operation)
                && dispatch is { Control: null, Roots: not null }
                && frameSettlement is not null)
            {
                rootSettlementBusy = !await frameSettlement.EnterAsync(AdmissionBudget, token).ConfigureAwait(false);
                if (!rootSettlementBusy)
                {
                    rootSettlement = frameSettlement;
                }
                else
                {
                    frameSettlement.Dispose();
                }
            }
            else
            {
                frameSettlement?.Dispose();
            }

            // SQLite can complete its async calls synchronously; keep the deadline waiter independent.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            token.ThrowIfCancellationRequested();
            if (authorization is null)
            {
                return Rejected(PipeRejection.Denied(PipeReason.AuthenticationUnavailable));
            }

            PipeSession? opened = null;
            IReadOnlyList<IpcRootGrant>? admitted = null;
            PipeReply reply;
            if (session is null)
            {
                if (request is not IpcRequest<OpenSessionRequest> handshake)
                {
                    throw new InvalidOperationException("An IPC session must start with a handshake.");
                }

                (VerifiedPipeClient? client, PipeRejection? rejection) = await authorization
                    .AuthenticateAsync(stream, endpoint, handshake.Payload, token).ConfigureAwait(false);
                if (rejection is { } denied)
                {
                    return Rejected(denied);
                }

                opened = new(endpoint, Guid.NewGuid(),
                    client ?? throw new InvalidOperationException("The IPC authorizer did not bind a credential."), version);
                reply = endpoint == IpcEndpoint.Query
                    ? new PipeReply.Result<OpenSessionResult>(new() { SessionId = opened.Id, Locality = opened.Client.Locality })
                    : new PipeReply.Result<OpenControlSessionResult>(new() { SessionId = opened.Id });
            }
            else
            {
                admitted = await authorization.ReadGrantsAsync(session, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (admitted is null)
                {
                    return Rejected(PipeRejection.Denied(PipeReason.AuthenticationFailed));
                }

                if (rootSettlementBusy)
                {
                    return Rejected(new(PipeReason.RootSettlementBusy, IpcErrorCodes.IndexBusy, Retryable: true));
                }

                var handler = endpoint == IpcEndpoint.Query ? dispatch?.Query : request.Operation switch
                {
                    ControlOperations.GetDashboardStatus => dispatch?.Dashboard ?? dispatch?.Control,
                    ControlOperations.GetOwnerActivity => dispatch?.Activity,
                    ControlOperations.ListManagedRoots => dispatch?.ManagedRoots ?? dispatch?.Control ?? dispatch?.Roots,
                    ControlOperations.GetLocalSettings or ControlOperations.UpdateLocalSettings or
                        ControlOperations.GetRootExclusions or ControlOperations.ReplaceRootExclusions => dispatch?.Settings,
                    ControlOperations.EnrollRoot or ControlOperations.SetRootEnabled
                        or ControlOperations.RemoveRoot or ControlOperations.ReindexRoot => dispatch?.Control ?? dispatch?.Roots,
                    _ => dispatch?.Control,
                };
                if (handler is null)
                {
                    return Rejected(PipeRejection.Unavailable(PipeReason.HandlerFailed));
                }

                reply = await handler(new(session.Id, session.Client.Credential, session.Endpoint, admitted, correlationId,
                    AdmissionBudget, () => committed = endpoint == IpcEndpoint.Control, _versionPolicy),
                    request, token).ConfigureAwait(false);
            }

            committed = endpoint == IpcEndpoint.Control && reply?.Committed == true;
            token.ThrowIfCancellationRequested();
            if (reply is null)
            {
                return Rejected(PipeRejection.Unavailable(PipeReason.InvalidReply));
            }

            committed |= endpoint == IpcEndpoint.Control && reply.Committed;
            try
            {
                body = reply.Encode(endpoint, request, correlationId, version, _versionPolicy);
            }
            catch (Exception error) when (IsCodecFailure(error))
            {
                return Rejected(PipeRejection.Unavailable(PipeReason.InvalidReply));
            }

            token.ThrowIfCancellationRequested();
            if (session is not null && admitted is not null)
            {
                IReadOnlyList<IpcRootGrant>? current = await authorization.ReadGrantsAsync(session, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (current is null)
                {
                    return Rejected(PipeRejection.Denied(PipeReason.AuthenticationFailed));
                }

                string? failureCode = (reply as PipeReply.Failure)?.Code;
                if (reply.Scope is { } scope)
                {
                    if (endpoint != IpcEndpoint.Query || !scope.IsValid
                        || failureCode is not null && !HasRequiredQueryFailureScope(failureCode, scope)
                        || (scope.Check(admitted) is { } atAdmission && atAdmission != failureCode))
                    {
                        return Rejected(PipeRejection.Unavailable(PipeReason.InvalidReply));
                    }

                    if (scope.Check(current) is { } denied && denied != failureCode)
                    {
                        return Rejected(new(PipeReason.GrantRevoked, denied, denied == IpcErrorCodes.IndexBusy));
                    }
                }
                else if (endpoint == IpcEndpoint.Query && !AllowsUnscopedQueryFailure(failureCode))
                {
                    return Rejected(PipeRejection.Unavailable(PipeReason.InvalidReply));
                }
            }

            PreparedReply prepared = new(body, opened, DiagnosticReason: (reply as PipeReply.Failure)?.DiagnosticReason);
            body = null;
            return prepared;
        }
        catch (PipeAuthorizationStoreException)
        {
            return Rejected(PipeRejection.Unavailable(PipeReason.AuthorizationStoreFailed));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Rejected(PipeRejection.Unavailable(PipeReason.HandlerFailed));
        }
        finally
        {
            rootSettlement?.Dispose();
            if (body is not null)
            {
                CryptographicOperations.ZeroMemory(body);
            }
        }

        PreparedReply Rejected(PipeRejection rejection) => new(Rejection: rejection, Committed: committed);

        TimeSpan AdmissionBudget() => TimeSpan.FromTicks(Math.Max(0, (timing.Control - clock.GetElapsedTime(frameStarted)).Ticks / 2));
    }

    private static bool IsRootManagementRequest(string operation) =>
        operation is ControlOperations.ListManagedRoots or ControlOperations.EnrollRoot or ControlOperations.SetRootEnabled
            or ControlOperations.RemoveRoot or ControlOperations.ReindexRoot;

    private static bool HasRequiredQueryFailureScope(string code, PipeReplyScope scope) => code switch
    {
        IpcErrorCodes.RootDisabled => scope.Kind == PipeScopeKind.Root,
        IpcErrorCodes.ContentNotAvailable or IpcErrorCodes.UnsupportedFileType => scope.Kind == PipeScopeKind.File,
        _ => scope.Roots.Count != 0 || AllowsUnscopedQueryFailure(code),
    };

    // These fixed errors reveal no existence or state of an indexed object.
    private static bool AllowsUnscopedQueryFailure(string? code) =>
        code is IpcErrorCodes.IndexBusy or IpcErrorCodes.ServiceUnavailable or IpcErrorCodes.RootNotFound
            or IpcErrorCodes.FileNotFound or IpcErrorCodes.PathOutsideRoot;

    private static bool IsStreamFailure(Exception error) => error is IOException or InvalidOperationException;

    private static bool IsCodecFailure(Exception error) => error is not (OutOfMemoryException or OperationCanceledException);

    private static PipeReason ReasonFor(string code) => code switch
    {
        IpcErrorCodes.SizeLimitExceeded => PipeReason.PayloadTooLarge,
        IpcErrorCodes.UnknownOperation => PipeReason.UnknownOperation,
        IpcErrorCodes.ProtocolVersionMismatch => PipeReason.VersionMismatch,
        IpcErrorCodes.AccessDenied => PipeReason.AccessDenied,
        _ => PipeReason.InvalidRequest,
    };

    private sealed record PreparedReply(byte[]? Body = null, PipeSession? Session = null,
        PipeRejection? Rejection = null, bool Committed = false, PipeReason? DiagnosticReason = null) : IDisposable
    {
        public void Dispose()
        {
            if (Body is not null)
            {
                CryptographicOperations.ZeroMemory(Body);
            }
        }
    }
}
