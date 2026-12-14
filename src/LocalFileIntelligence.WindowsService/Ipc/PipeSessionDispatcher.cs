using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.WindowsService.Ipc;

internal sealed record PipeSession(IpcEndpoint Endpoint, Guid Id, VerifiedPipeClient Client);

internal sealed record PipeDispatch(
    Func<PipeRequestContext, IpcRequest, CancellationToken, ValueTask<PipeReply>>? Query = null,
    Func<PipeRequestContext, IpcRequest, CancellationToken, ValueTask<PipeReply>>? Control = null);

internal sealed record PipeCodecHooks(
    Func<ReadOnlyMemory<byte>, IpcEndpoint, bool, Guid, IpcRequestReadResult>? ReadRequest = null,
    Func<IpcRequestReadResult.Rejected, IpcEndpoint, Guid, byte[]>? WriteRejection = null);

internal abstract record PipeReply
{
    internal PipeReplyScope? Scope { get; init; }
    internal bool Committed { get; init; }

    internal abstract byte[] Encode(IpcEndpoint endpoint, IpcRequest request, Guid correlationId);

    internal sealed record Result<T>(T Value) : PipeReply where T : class
    {
        internal override byte[] Encode(IpcEndpoint endpoint, IpcRequest request, Guid correlationId) =>
            IpcJson.WriteResponse(IpcResponse<T>.Success(IpcProtocolVersion.Current, request.RequestId, Value),
                endpoint, request.Operation, correlationId);
    }

    internal sealed record Failure(string Code, bool Retryable = false) : PipeReply
    {
        internal override byte[] Encode(IpcEndpoint endpoint, IpcRequest request, Guid correlationId) =>
            IpcJson.WriteRejection(new(request.RequestId, IpcError.Create(Code, correlationId, Retryable)), endpoint, correlationId);
    }
}

[SupportedOSPlatform("windows")]
internal sealed class PipeSessionDispatcher(
    PipeServerTiming timing, TimeProvider clock, Action<PipeObservation> observe, PipeAuthorization? authorization,
    PipeDispatch? dispatch = null, PipeCodecHooks? codec = null)
{
    internal async Task RunAsync(NamedPipeServerStream stream, IpcEndpoint endpoint, Action disconnect, CancellationToken stop)
    {
        PipeSession? session = null;
        while (!stop.IsCancellationRequested)
        {
            Guid correlationId = Guid.NewGuid();
            Guid? requestId = null;
            bool writeStarted = false;
            using CancellationTokenSource idleBudget = new(session is null ? timing.Handshake : timing.Idle, clock);
            using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(stop, idleBudget.Token);
            CancellationTokenSource? deadline = null;
            CancellationTokenSource? request = null;
            Task<PreparedReply>? outstanding = null;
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

                IpcRequestReadResult? read;
                try
                {
                    read = (codec?.ReadRequest ?? IpcJson.ReadRequest)(body, endpoint, session is not null, correlationId);
                }
                catch (Exception error) when (IsCodecFailure(error))
                {
                    read = null;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(body);
                }

                if (read is null)
                {
                    Report(PipeReason.CodecFailed);
                    return;
                }

                if (read is IpcRequestReadResult.Rejected rejection)
                {
                    await WriteRejectionAsync(ReasonFor(rejection.Error.Code), rejection.RequestId, () => rejection.Error)
                        .ConfigureAwait(false);
                    return;
                }

                IpcRequest accepted = ((IpcRequestReadResult.Accepted)read).Request;
                requestId = accepted.RequestId;
                CancellationToken token = request?.Token ?? throw new InvalidOperationException("The IPC frame has no deadline.");
                token.ThrowIfCancellationRequested();
                outstanding = PrepareAsync(stream, endpoint, session, accepted, correlationId, token);
                using PreparedReply result = await outstanding.WaitAsync(token).ConfigureAwait(false);
                outstanding = null;
                token.ThrowIfCancellationRequested();
                if (result.Rejection is { } denial)
                {
                    if (result.Committed)
                    {
                        Report(denial.Reason);
                    }
                    else
                    {
                        await RejectAsync(denial.Reason, denial.Code, denial.Retryable).ConfigureAwait(false);
                    }
                    return;
                }

                writeStarted = true;
                if (!await WriteAsync(result.Body ?? throw new InvalidOperationException("The IPC reply is missing."), token)
                    .ConfigureAwait(false))
                {
                    return;
                }

                session ??= result.Session;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (request?.IsCancellationRequested ?? idle.IsCancellationRequested)
            {
                if (session is null)
                {
                    Report(PipeReason.HandshakeTimeout);
                }
                else if (requestId.HasValue && !writeStarted)
                {
                    bool retryable = endpoint == IpcEndpoint.Query;
                    await RejectAsync(PipeReason.RequestDeadline,
                        retryable ? IpcErrorCodes.IndexBusy : IpcErrorCodes.ControlTimeout, retryable).ConfigureAwait(false);
                }
                else
                {
                    Report(deadline is null ? PipeReason.IdleTimeout : PipeReason.RequestDeadline);
                }

                return;
            }
            finally
            {
                try
                {
                    if (outstanding is not null)
                    {
                        disconnect();
                        // Retain the instance until the timed-out handler and authorization I/O settle.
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
                }
            }

            CancellationToken BeginFrame()
            {
                deadline = new(endpoint == IpcEndpoint.Query ? timing.Query : timing.Control, clock);
                request = session is null
                    ? CancellationTokenSource.CreateLinkedTokenSource(stop, deadline.Token, idleBudget.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(stop, deadline.Token);
                return request.Token;
            }

            void Report(PipeReason reason, int? nativeError = null)
            {
                if (!stop.IsCancellationRequested)
                {
                    observe(new(PipeEvent.RequestFailed, reason, endpoint, correlationId, nativeError));
                }
            }

            Task RejectAsync(PipeReason reason, string code, bool retryable = false) =>
                WriteRejectionAsync(reason, requestId, () => IpcError.Create(code, correlationId, retryable));

            async Task WriteRejectionAsync(PipeReason reason, Guid? id, Func<IpcError> createError)
            {
                if (stop.IsCancellationRequested)
                {
                    return;
                }

                if (id is null)
                {
                    Report(reason);
                    return;
                }

                byte[] reply;
                try
                {
                    reply = (codec?.WriteRejection ?? IpcJson.WriteRejection)(new(id, createError()), endpoint, correlationId);
                }
                catch (Exception error) when (IsCodecFailure(error))
                {
                    Report(PipeReason.InvalidReply);
                    return;
                }

                Report(reason);
                using CancellationTokenSource budget = new(timing.TerminalWrite, clock);
                using CancellationTokenSource terminal = CancellationTokenSource.CreateLinkedTokenSource(stop, budget.Token);
                try
                {
                    if (await WriteAsync(reply, terminal.Token).ConfigureAwait(false))
                    {
                        // DisconnectNamedPipe discards unread bytes. Give the peer the remaining budget to read.
                        await Task.Delay(Timeout.InfiniteTimeSpan, terminal.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (terminal.IsCancellationRequested)
                {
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

    private async Task<PreparedReply> PrepareAsync(NamedPipeServerStream stream, IpcEndpoint endpoint,
        PipeSession? session, IpcRequest request, Guid correlationId, CancellationToken token)
    {
        byte[]? body = null;
        bool committed = false;
        try
        {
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
                    client ?? throw new InvalidOperationException("The IPC authorizer did not bind a credential."));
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

                var handler = endpoint == IpcEndpoint.Query ? dispatch?.Query : dispatch?.Control;
                if (handler is null)
                {
                    return Rejected(PipeRejection.Unavailable(PipeReason.HandlerFailed));
                }

                reply = await handler(new(session.Id, session.Client.Credential.Id, session.Endpoint, admitted), request, token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            if (reply is null)
            {
                return Rejected(PipeRejection.Unavailable(PipeReason.InvalidReply));
            }

            committed = endpoint == IpcEndpoint.Control && reply.Committed;
            try
            {
                body = reply.Encode(endpoint, request, correlationId);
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

            PreparedReply prepared = new(body, opened);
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
            if (body is not null)
            {
                CryptographicOperations.ZeroMemory(body);
            }
        }

        PreparedReply Rejected(PipeRejection rejection) => new(Rejection: rejection, Committed: committed);
    }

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
        PipeRejection? Rejection = null, bool Committed = false) : IDisposable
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
