using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.WindowsService.Ipc;

internal sealed record VerifiedPipeClient(DeclaredLocality Locality);
internal sealed record PipeSession(IpcEndpoint Endpoint, Guid Id, VerifiedPipeClient Client);

internal sealed record PipeDispatch(
    Func<NamedPipeServerStream, IpcEndpoint, OpenSessionRequest, CancellationToken, ValueTask<VerifiedPipeClient?>>? Authenticate = null,
    Func<PipeSession, IpcRequest, CancellationToken, ValueTask<PipeReply>>? Query = null,
    Func<PipeSession, IpcRequest, CancellationToken, ValueTask<PipeReply>>? Control = null);

internal abstract record PipeReply
{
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
            Reject(endpoint, request.RequestId, Code, correlationId, Retryable);
    }

    internal static byte[] Reject(IpcEndpoint endpoint, Guid id, string code, Guid correlationId, bool retryable = false) =>
        IpcJson.WriteRejection(new(id, IpcError.Create(code, correlationId, retryable)), endpoint, correlationId);
}

[SupportedOSPlatform("windows")]
internal sealed class PipeSessionDispatcher(
    PipeServerTiming timing, TimeProvider clock, Action<PipeObservation> observe, PipeDispatch? dispatch = null)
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
            Task<DispatchResult>? outstanding = null;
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

                IpcRequestReadResult read;
                try
                {
                    read = IpcJson.ReadRequest(body, endpoint, session is not null, correlationId);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(body);
                }

                if (read is IpcRequestReadResult.Rejected rejection)
                {
                    Report(ReasonFor(rejection.Error.Code));
                    if (rejection.RequestId.HasValue)
                    {
                        await WriteTerminalAsync(IpcJson.WriteRejection(rejection, endpoint, correlationId)).ConfigureAwait(false);
                    }

                    return;
                }

                IpcRequest accepted = ((IpcRequestReadResult.Accepted)read).Request;
                requestId = accepted.RequestId;
                CancellationToken token = request?.Token ?? throw new InvalidOperationException("The IPC frame has no deadline.");
                token.ThrowIfCancellationRequested();
                DispatchResult result;
                try
                {
                    outstanding = DispatchAsync(stream, endpoint, session, accepted, token);
                    result = await outstanding.WaitAsync(token).ConfigureAwait(false);
                    outstanding = null;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    token.ThrowIfCancellationRequested();
                    throw;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    outstanding = null;
                    token.ThrowIfCancellationRequested();
                    await RejectAsync(PipeReason.HandlerFailed, IpcErrorCodes.ServiceUnavailable).ConfigureAwait(false);
                    return;
                }

                if (session is null && result.Session is null)
                {
                    await RejectAsync(PipeReason.AuthenticationUnavailable, IpcErrorCodes.AccessDenied).ConfigureAwait(false);
                    return;
                }

                byte[]? reply;
                try
                {
                    reply = result.Reply?.Encode(endpoint, accepted, correlationId);
                }
                catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
                {
                    reply = null;
                }

                token.ThrowIfCancellationRequested();
                if (reply is null)
                {
                    await RejectAsync(PipeReason.InvalidReply, IpcErrorCodes.ServiceUnavailable).ConfigureAwait(false);
                    return;
                }

                writeStarted = true;
                if (!await WriteAsync(reply, token).ConfigureAwait(false))
                {
                    return;
                }

                session ??= result.Session;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (request?.IsCancellationRequested == true || idle.IsCancellationRequested)
            {
                if (requestId.HasValue && !writeStarted)
                {
                    bool retryable = endpoint == IpcEndpoint.Query;
                    await RejectAsync(PipeReason.RequestDeadline,
                        retryable ? IpcErrorCodes.IndexBusy : IpcErrorCodes.ControlTimeout, retryable).ConfigureAwait(false);
                }
                else
                {
                    Report(deadline is null
                        ? session is null ? PipeReason.HandshakeTimeout : PipeReason.IdleTimeout
                        : PipeReason.RequestDeadline);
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
                        // Retain this instance until a timed-out handler (including its commit, if any) settles.
                        try
                        {
                            await outstanding.ConfigureAwait(false);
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

            async Task RejectAsync(PipeReason reason, string code, bool retryable = false)
            {
                Report(reason);
                if (requestId is { } id && !stop.IsCancellationRequested)
                {
                    byte[] rejection;
                    try
                    {
                        rejection = PipeReply.Reject(endpoint, id, code, correlationId, retryable);
                    }
                    catch (IpcProtocolException)
                    {
                        Report(PipeReason.InvalidReply);
                        return;
                    }

                    await WriteTerminalAsync(rejection).ConfigureAwait(false);
                }
            }

            async Task WriteTerminalAsync(byte[] reply)
            {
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

    private async Task<DispatchResult> DispatchAsync(NamedPipeServerStream stream, IpcEndpoint endpoint,
        PipeSession? session, IpcRequest request, CancellationToken token)
    {
        if (session is null)
        {
            if (request is not IpcRequest<OpenSessionRequest> handshake)
            {
                throw new InvalidOperationException("An IPC session must start with a handshake.");
            }

            if (dispatch?.Authenticate is not { } authenticate
                || await authenticate(stream, endpoint, handshake.Payload, token).ConfigureAwait(false) is not { } client)
            {
                return new(new PipeReply.Failure(IpcErrorCodes.AccessDenied));
            }

            PipeSession opened = new(endpoint, Guid.NewGuid(), client);
            PipeReply reply = endpoint == IpcEndpoint.Query
                ? new PipeReply.Result<OpenSessionResult>(new() { SessionId = opened.Id, Locality = client.Locality })
                : new PipeReply.Result<OpenControlSessionResult>(new() { SessionId = opened.Id });
            return new(reply, opened);
        }

        var handler = endpoint == IpcEndpoint.Query ? dispatch?.Query : dispatch?.Control;
        return new(handler is null
            ? new PipeReply.Failure(IpcErrorCodes.ServiceUnavailable)
            : await handler(session, request, token).ConfigureAwait(false));
    }

    private static bool IsStreamFailure(Exception error) => error is IOException or InvalidOperationException;

    private static PipeReason ReasonFor(string code) => code switch
    {
        IpcErrorCodes.SizeLimitExceeded => PipeReason.PayloadTooLarge,
        IpcErrorCodes.UnknownOperation => PipeReason.UnknownOperation,
        IpcErrorCodes.ProtocolVersionMismatch => PipeReason.VersionMismatch,
        IpcErrorCodes.AccessDenied => PipeReason.AccessDenied,
        _ => PipeReason.InvalidRequest,
    };

    private readonly record struct DispatchResult(PipeReply Reply, PipeSession? Session = null);
}
