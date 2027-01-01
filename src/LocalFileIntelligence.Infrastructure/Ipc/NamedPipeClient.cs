using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using LocalFileIntelligence.Contracts.V1;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Ipc;

[SupportedOSPlatform("windows")]
internal sealed record PipeClientHooks(
    TimeProvider? Clock = null,
    TimeSpan? ConnectBudget = null,
    TimeSpan? HandshakeBudget = null,
    TimeSpan? RequestBudget = null,
    Func<NamedPipeClientStream, SecurityIdentifier, CancellationToken, ValueTask<PipeServerVerification>>? VerifyServer = null,
    Func<IpcEndpoint, CancellationToken, ValueTask<OpenSessionRequest>>? ReadCapability = null,
    Action? ReplyDecoded = null,
    Func<NamedPipeClientStream, CancellationToken, Task>? ConnectPipe = null,
    IpcVersionPolicy? VersionPolicy = null);

[SupportedOSPlatform("windows")]
public sealed class NamedPipeClient : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly SecurityIdentifier _expectedOwner;
    private readonly IpcEndpoint _endpoint;
    private readonly string _name;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _connectBudget;
    private readonly TimeSpan _handshakeBudget;
    private readonly TimeSpan _requestBudget;
    private readonly IpcVersionPolicy _versionPolicy;
    private readonly PipeClientHooks? _hooks;
    private readonly bool _foreground;
    private readonly Func<IpcEndpoint, CancellationToken, ValueTask<OpenSessionRequest>>? _readCapability;
    private readonly SafeProcessHandle? _trustedProcess;
    private Connection? _connection;
    private IpcClientFailureKind _retiredReason = IpcClientFailureKind.NotConnected;
    private bool _disposed;

    internal bool IsForeground => _foreground;
    internal bool IsQueryEndpoint => _endpoint == IpcEndpoint.Query;

    internal static NamedPipeClient? CreateInstalledControlForCurrentUser()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User is { } owner ? new(owner, IpcEndpoint.Control) : null;
    }

    internal static NamedPipeClient? CreateInstalledControl() => CreateInstalledControlForCurrentUser();

    public NamedPipeClient(SecurityIdentifier expectedOwner, IpcEndpoint endpoint, Guid? foregroundInstance = null)
        : this(expectedOwner, endpoint, foregroundInstance, hooks: null)
    {
    }

    /// <summary>Creates an unconnected client for the installed query endpoint only.</summary>
    /// <param name="expectedOwner">The expected owner SID from trusted local composition.</param>
    /// <param name="readCapability">Reads the query capability only after the client verifies the server.</param>
    public static NamedPipeClient CreateInstalledQuery(SecurityIdentifier expectedOwner,
        Func<CancellationToken, ValueTask<OpenSessionRequest>> readCapability)
    {
        ArgumentNullException.ThrowIfNull(readCapability);
        return new(expectedOwner, IpcEndpoint.Query, (_, token) => readCapability(token));
    }

    internal NamedPipeClient(SecurityIdentifier expectedOwner, IpcEndpoint endpoint, Guid? foregroundInstance, PipeClientHooks? hooks)
        : this(expectedOwner, endpoint, foregroundInstance, hooks, null, null)
    {
    }

    internal NamedPipeClient(SecurityIdentifier expectedOwner, IpcEndpoint endpoint,
        Func<IpcEndpoint, CancellationToken, ValueTask<OpenSessionRequest>> readCapability)
        : this(expectedOwner, endpoint, null, null, readCapability, null)
    {
    }

    // The launcher owns this handle and must keep it open until the client is disposed.
    internal NamedPipeClient(SecurityIdentifier expectedOwner, IpcEndpoint endpoint, Guid foregroundInstance,
        SafeProcessHandle trustedProcess, Func<IpcEndpoint, CancellationToken, ValueTask<OpenSessionRequest>> readCapability)
        : this(expectedOwner, endpoint, foregroundInstance, null, readCapability, trustedProcess)
    {
    }

    private NamedPipeClient(SecurityIdentifier expectedOwner, IpcEndpoint endpoint, Guid? foregroundInstance, PipeClientHooks? hooks,
        Func<IpcEndpoint, CancellationToken, ValueTask<OpenSessionRequest>>? readCapability, SafeProcessHandle? trustedProcess)
    {
        ArgumentNullException.ThrowIfNull(expectedOwner);
        if (endpoint is not (IpcEndpoint.Query or IpcEndpoint.Control))
        {
            throw new ArgumentOutOfRangeException(nameof(endpoint));
        }

        if (foregroundInstance == Guid.Empty)
        {
            throw new ArgumentException("A foreground instance ID must not be empty.", nameof(foregroundInstance));
        }

        PipeNames names = PipeNames.For(expectedOwner.Value, foregroundInstance);
        _expectedOwner = expectedOwner;
        _endpoint = endpoint;
        _foreground = foregroundInstance.HasValue;
        _readCapability = hooks?.ReadCapability ?? readCapability;
        _trustedProcess = trustedProcess;
        _name = endpoint == IpcEndpoint.Query ? names.Query : names.Control;
        _clock = hooks?.Clock ?? TimeProvider.System;
        _connectBudget = hooks?.ConnectBudget ?? TimeSpan.FromSeconds(10);
        _handshakeBudget = hooks?.HandshakeBudget ?? TimeSpan.FromSeconds(10);
        _requestBudget = hooks?.RequestBudget ?? TimeSpan.FromSeconds(endpoint == IpcEndpoint.Query
            ? IpcLimits.QueryDeadlineSeconds : IpcLimits.ControlDeadlineSeconds);
        _versionPolicy = hooks?.VersionPolicy ?? IpcVersionPolicy.Default;
        _hooks = hooks;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        Connection connection;
        while (true)
        {
            Task closing;
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                if (_connection is not { } current)
                {
                    connection = new(new NamedPipeClientStream(".", _name, PipeDirection.InOut, PipeOptions.Asynchronous,
                        TokenImpersonationLevel.Identification, HandleInheritability.None))
                    {
                        Operation = new(TaskCreationOptions.RunContinuationsAsynchronously),
                    };
                    _connection = connection;
                    break;
                }

                if (current.Operation is not null)
                {
                    throw new IpcClientException(IpcClientFailureKind.OperationInProgress);
                }

                closing = current.Closing ?? throw new IpcClientException(IpcClientFailureKind.AlreadyConnected);
            }

            await closing.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        bool keep = false;
        try
        {
            using CancellationTokenSource deadline = new(_connectBudget, _clock);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, connection.Stop.Token, deadline.Token);
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                await (_hooks?.ConnectPipe is { } connect ? connect(connection.Pipe, linked.Token)
                    : connection.Pipe.ConnectAsync(Timeout.Infinite, linked.Token)).ConfigureAwait(false);
                connection.HandshakeDeadline = new(_handshakeBudget, _clock);
                connection.HandshakeExpiry = connection.HandshakeDeadline.Token.UnsafeRegister(
                    _ => ExpireIdleHandshake(connection), null);
                lock (_gate)
                {
                    CheckCompletionLocked(connection, cancellationToken, deadline.Token);
                    connection.Stage = Stage.Connected;
                    keep = true;
                }
            }
            catch (Exception error) when (IsTransportFailure(error))
            {
                throw Classify(error, connection, cancellationToken, deadline.Token, IpcClientFailureKind.ConnectUnavailable);
            }
        }
        finally
        {
            await FinishOperation(connection, keep).ConfigureAwait(false);
        }
    }

    public Task<IpcResponse<OpenSessionResult>> OpenQuerySessionAsync(CancellationToken cancellationToken = default) =>
        ExchangeAsync<OpenSessionRequest, OpenSessionResult>(
            QueryOperations.OpenSession, ReadHandshakeAsync, opensSession: true, cancellationToken);

    public Task<IpcResponse<OpenControlSessionResult>> OpenControlSessionAsync(CancellationToken cancellationToken = default) =>
        ExchangeAsync<OpenSessionRequest, OpenControlSessionResult>(
            ControlOperations.OpenSession, ReadHandshakeAsync, opensSession: true, cancellationToken);

    public Task<IpcResponse<TResult>> SendAsync<TRequest, TResult>(
        string operation, TRequest payload, CancellationToken cancellationToken = default)
        where TRequest : class where TResult : class
    {
        ArgumentNullException.ThrowIfNull(payload);
        return ExchangeAsync<TRequest, TResult>(operation, (_, _) => ValueTask.FromResult(payload),
            opensSession: false, cancellationToken);
    }

    public Task DisconnectAsync()
    {
        lock (_gate)
        {
            return _connection is { } connection ? StartCloseLocked(connection, IpcClientFailureKind.NotConnected) : Task.CompletedTask;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            return _connection is { } connection ? new(StartCloseLocked(connection, IpcClientFailureKind.NotConnected)) : default;
        }
    }

    private async Task<IpcResponse<TResult>> ExchangeAsync<TRequest, TResult>(
        string operation, Func<Connection, CancellationToken, ValueTask<TRequest>> readPayload,
        bool opensSession, CancellationToken cancellationToken)
        where TRequest : class where TResult : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        IpcOperation definition = ValidateOperation<TRequest, TResult>(operation, opensSession);
        Connection connection = AdmitExchange(operation, definition, opensSession, out IpcProtocolVersion version);
        bool keep = false;
        bool controlBodyIssued = false;
        try
        {
            using CancellationTokenSource? requestDeadline = opensSession ? null : new(_requestBudget, _clock);
            CancellationToken deadline = (requestDeadline ?? connection.HandshakeDeadline
                ?? throw new InvalidOperationException("The IPC connection has no handshake deadline.")).Token;
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, connection.Stop.Token, deadline);
            CancellationToken token = linked.Token;
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                token.ThrowIfCancellationRequested();
                TRequest payload = await readPayload(connection, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                Guid requestId = Guid.NewGuid();
                Action? issuingBody = !opensSession && _endpoint == IpcEndpoint.Control
                    && !definition.IsReadOnly ? () => controlBodyIssued = true : null;
                byte[] request;
                try
                {
                    request = IpcJson.WriteRequest(new IpcRequest<TRequest>(version, requestId, operation, payload), _versionPolicy);
                }
                catch (IpcProtocolException error)
                {
                    throw opensSession ? new IpcClientException(IpcClientFailureKind.CapabilityUnavailable)
                        : new IpcClientException(IpcClientFailureKind.InvalidRequest, protocolCode: error.Code);
                }

                try
                {
                    await IpcFrames.WriteAsync(connection.Pipe, request, token, issuingBody).ConfigureAwait(false);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(request);
                }

                byte[] response = await IpcFrames.ReadAsync(connection.Pipe, token, () => token).ConfigureAwait(false)
                    ?? throw new IOException("The IPC connection closed before the reply.");
                IpcResponse<TResult> reply;
                try
                {
                    token.ThrowIfCancellationRequested();
                    reply = IpcJson.ReadResponse<TResult>(response, _endpoint, operation, requestId, _versionPolicy,
                        opensSession ? null : version);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(response);
                }

                _hooks?.ReplyDecoded?.Invoke();
                if (reply.Error is null)
                {
                    lock (_gate)
                    {
                        if (opensSession)
                        {
                            CheckCompletionLocked(connection, cancellationToken, deadline);
                            connection.Version = reply.ProtocolVersion;
                            connection.Stage = Stage.Session;
                            keep = true;
                        }
                        else
                        {
                            // Late cancellation cannot undo an established session's reply, but prevents reuse.
                            keep = connection.Closing is null && !cancellationToken.IsCancellationRequested
                                && !deadline.IsCancellationRequested;
                        }
                    }
                }

                return reply;
            }
            catch (Exception error) when (IsTransportFailure(error) || error is InvalidDataException or IpcProtocolException or IpcClientException)
            {
                Exception failure = Classify(error, connection, cancellationToken, deadline,
                    opensSession ? IpcClientFailureKind.HandshakeDeadline : IpcClientFailureKind.RequestDeadline, controlBodyIssued);
                keep = failure is IpcClientException { Kind: IpcClientFailureKind.InvalidRequest };
                throw failure;
            }
        }
        finally
        {
            await FinishOperation(connection, keep).ConfigureAwait(false);
        }
    }

    private Connection AdmitExchange(string operation, IpcOperation definition, bool opensSession, out IpcProtocolVersion version)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_connection is not { } connection || connection.Closing is not null)
            {
                throw new IpcClientException(_retiredReason);
            }

            if (connection.Operation is not null)
            {
                throw new IpcClientException(IpcClientFailureKind.OperationInProgress);
            }

            if (HasExpiredHandshake(connection))
            {
                _ = StartCloseLocked(connection, IpcClientFailureKind.HandshakeDeadline);
                throw new IpcClientException(IpcClientFailureKind.HandshakeDeadline);
            }

            if (opensSession == (connection.Stage == Stage.Session))
            {
                throw new IpcClientException(opensSession
                    ? IpcClientFailureKind.SessionAlreadyOpen : IpcClientFailureKind.SessionRequired);
            }

            version = opensSession ? _versionPolicy.Maximum : connection.Version;
            if (!_versionPolicy.SupportsOperation(operation, definition, version))
            {
                throw new IpcClientException(IpcClientFailureKind.InvalidOperation);
            }

            connection.Operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return connection;
        }
    }

    private IpcOperation ValidateOperation<TRequest, TResult>(string operation, bool opensSession)
    {
        if (opensSession != (operation is QueryOperations.OpenSession or ControlOperations.OpenSession)
            || IpcOperation.Find(operation) is not { } definition || definition.Endpoint != _endpoint
            || definition.RequestType != typeof(TRequest) || definition.ResultType != typeof(TResult))
        {
            throw new IpcClientException(IpcClientFailureKind.InvalidOperation);
        }

        return definition;
    }

    private async ValueTask<OpenSessionRequest> ReadHandshakeAsync(Connection connection, CancellationToken token)
    {
        PipeServerVerification verification;
        try
        {
            verification = _hooks?.VerifyServer is { } verify
                ? await verify(connection.Pipe, _expectedOwner, token).ConfigureAwait(false)
                : WindowsPipeIdentity.VerifyServer(connection.Pipe, _expectedOwner, _foreground, _trustedProcess, token);
        }
        catch (Exception error) when (IsHandshakeDependencyFailure(error))
        {
            throw new IpcClientException(IpcClientFailureKind.ServerVerificationFailed);
        }

        token.ThrowIfCancellationRequested();
        if (verification != PipeServerVerification.Verified)
        {
            throw new IpcClientException(verification == PipeServerVerification.Unavailable
                ? IpcClientFailureKind.ServerVerificationUnavailable : IpcClientFailureKind.ServerVerificationFailed);
        }

        if (_readCapability is not { } read)
        {
            throw new IpcClientException(IpcClientFailureKind.CapabilityUnavailable);
        }

        try
        {
            return await read(_endpoint, token).ConfigureAwait(false);
        }
        catch (Exception error) when (IsHandshakeDependencyFailure(error))
        {
            throw new IpcClientException(IpcClientFailureKind.CapabilityUnavailable);
        }
    }

    private static bool HasExpiredHandshake(Connection connection) => connection.Stage == Stage.Connected
        && connection.HandshakeDeadline?.IsCancellationRequested == true;

    private void ExpireIdleHandshake(Connection connection)
    {
        lock (_gate)
        {
            if (_connection == connection && connection.Operation is null && HasExpiredHandshake(connection))
            {
                _ = StartCloseLocked(connection, IpcClientFailureKind.HandshakeDeadline);
            }
        }
    }

    private Task FinishOperation(Connection connection, bool keep)
    {
        lock (_gate)
        {
            bool expired = HasExpiredHandshake(connection);
            if (connection.Closing is null && (!keep || expired))
            {
                _ = StartCloseLocked(connection, expired ? IpcClientFailureKind.HandshakeDeadline : IpcClientFailureKind.NotConnected);
            }

            connection.Operation?.SetResult();
            connection.Operation = null;
            return connection.Closing ?? Task.CompletedTask;
        }
    }

    private Task StartCloseLocked(Connection connection, IpcClientFailureKind retiredReason)
    {
        if (connection.Closing is null)
        {
            _retiredReason = retiredReason;
            connection.Closing = CloseAsync(connection, connection.Stop.CancelAsync(), connection.Operation?.Task,
                connection.Stage == Stage.Connecting);
        }

        return connection.Closing;
    }

    private async Task CloseAsync(Connection connection, Task cancellation, Task? drain, bool connecting)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            try
            {
                await cancellation.ConfigureAwait(false);
            }
            finally
            {
                // ConnectAsync can still attach a handle after cancellation. Let it settle before disposing its stream.
                if (!connecting)
                {
                    connection.Pipe.Dispose();
                }

                if (drain is not null)
                {
                    await drain.ConfigureAwait(false);
                }

                if (connecting)
                {
                    connection.Pipe.Dispose();
                }

                await connection.HandshakeExpiry.DisposeAsync().ConfigureAwait(false);
                connection.HandshakeDeadline?.Dispose();
                connection.Stop.Dispose();
            }
        }
        finally
        {
            lock (_gate)
            {
                if (_connection == connection)
                {
                    _connection = null;
                }
            }
        }
    }

    private static void CheckCompletionLocked(Connection connection, CancellationToken caller, CancellationToken deadline)
    {
        caller.ThrowIfCancellationRequested();
        if (connection.Closing is not null)
        {
            throw new OperationCanceledException();
        }

        deadline.ThrowIfCancellationRequested();
    }

    private Exception Classify(Exception error, Connection connection, CancellationToken caller,
        CancellationToken deadline, IpcClientFailureKind expiry, bool outcomeUnknown = false)
    {
        lock (_gate)
        {
            if (caller.IsCancellationRequested)
            {
                return outcomeUnknown ? new IpcControlCanceledException(caller) : new OperationCanceledException(caller);
            }

            if (connection.Closing is not null)
            {
                return new IpcClientException(IpcClientFailureKind.Disconnected, outcomeUnknown);
            }

            if (deadline.IsCancellationRequested)
            {
                return new IpcClientException(expiry, outcomeUnknown);
            }
        }

        return error switch
        {
            UnauthorizedAccessException => new IpcClientException(IpcClientFailureKind.ConnectionAccessDenied, outcomeUnknown),
            IpcProtocolException protocol => new IpcClientException(IpcClientFailureKind.ProtocolError, outcomeUnknown, protocol.Code),
            InvalidDataException => new IpcClientException(
                IpcClientFailureKind.ProtocolError, outcomeUnknown, IpcErrorCodes.InvalidRequest),
            IpcClientException local => local,
            _ => new IpcClientException(expiry == IpcClientFailureKind.ConnectUnavailable
                ? IpcClientFailureKind.ConnectUnavailable : IpcClientFailureKind.Disconnected, outcomeUnknown),
        };
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new IpcClientException(IpcClientFailureKind.Disposed);
        }
    }

    private static bool IsTransportFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException;

    private static bool IsHandshakeDependencyFailure(Exception error) =>
        error is Win32Exception or SecurityException or IOException or InvalidDataException or UnauthorizedAccessException
            or CryptographicException or JsonException or InvalidOperationException or FormatException;

    private enum Stage { Connecting, Connected, Session }

    private sealed class Connection(NamedPipeClientStream pipe)
    {
        internal NamedPipeClientStream Pipe { get; } = pipe;
        internal CancellationTokenSource Stop { get; } = new();
        internal Stage Stage { get; set; }
        internal IpcProtocolVersion Version { get; set; }
        internal TaskCompletionSource? Operation { get; set; }
        internal Task? Closing { get; set; }
        internal CancellationTokenSource? HandshakeDeadline { get; set; }
        internal CancellationTokenRegistration HandshakeExpiry { get; set; }
    }
}
