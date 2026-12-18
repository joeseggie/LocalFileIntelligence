using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security;
using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.Infrastructure.Ipc;

public enum OwnerActivityReadState
{
    Ready, NotReady, Stopping, Busy, Deadline, Unreadable, ServiceUnavailable, Disconnected, TimedOut,
    AccessDenied, CapabilityUnavailable, IdentityUnverified, Incompatible, InvalidMessage, ClientStateError,
    StartupSchemaFailure, StartupPermissionFailure,
}

public sealed record OwnerActivityReadOutcome(OwnerActivityReadState State, OwnerActivityPage? Page = null, Guid? CorrelationId = null)
{
    public bool IsTransient => State is OwnerActivityReadState.NotReady or OwnerActivityReadState.Stopping
        or OwnerActivityReadState.Busy or OwnerActivityReadState.Deadline or OwnerActivityReadState.ServiceUnavailable
        or OwnerActivityReadState.Disconnected or OwnerActivityReadState.TimedOut;
}

[SupportedOSPlatform("windows")]
public sealed class OwnerActivityReader
{
    private readonly Func<NamedPipeClient?> _createClient;
    private readonly Func<CancellationToken, ServiceStartupStatus?>? _startupStatus;

    public OwnerActivityReader()
        : this(NamedPipeClient.CreateInstalledControlForCurrentUser, WindowsPipeIdentity.ObserveStartupStatus) { }

    internal OwnerActivityReader(Func<NamedPipeClient?> createClient, Func<CancellationToken, ServiceStartupStatus?>? startupStatus = null)
    {
        _createClient = createClient;
        _startupStatus = startupStatus;
    }

    public async Task<OwnerActivityReadOutcome> ReadAsync(GetOwnerActivityRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IpcPayloadValidation.IsRequest(request))
        {
            return new(OwnerActivityReadState.InvalidMessage);
        }

        NamedPipeClient? client;
        try
        {
            client = _createClient();
        }
        catch (Exception error) when (error is ArgumentException or SecurityException or UnauthorizedAccessException or Win32Exception)
        {
            return new(OwnerActivityReadState.ClientStateError);
        }

        if (client is null)
        {
            return new(OwnerActivityReadState.ClientStateError);
        }

        await using (client.ConfigureAwait(false))
        {
            try
            {
                await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (IpcClientException error) when (error.Kind == IpcClientFailureKind.ConnectUnavailable && !client.IsForeground)
            {
                return FromStartup(cancellationToken);
            }
            catch (IpcClientException error)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return FromTransport(error);
            }

            try
            {
                IpcResponse<OpenControlSessionResult> session = await client.OpenControlSessionAsync(cancellationToken).ConfigureAwait(false);
                if (session.Error is { } denied)
                {
                    return FromError(denied);
                }

                if (session.ProtocolVersion is not { Major: 1, Minor: >= 2 })
                {
                    return new(OwnerActivityReadState.Incompatible);
                }

                var reply = await client.SendAsync<GetOwnerActivityRequest, GetOwnerActivityResult>(
                    ControlOperations.GetOwnerActivity, request, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (reply.Error is { } failure)
                {
                    return FromError(failure);
                }

                return reply.Result is { } result && IpcPayloadValidation.MatchesOwnerActivityRequest(request, result)
                    ? FromResult(result) : new(OwnerActivityReadState.InvalidMessage);
            }
            catch (IpcClientException error)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return FromTransport(error);
            }
        }
    }

    private OwnerActivityReadOutcome FromStartup(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ServiceStartupStatus? status = _startupStatus?.Invoke(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new(status switch
        {
            { IsStoppedOwnProcess: true, Win32ExitCode: 13 } => OwnerActivityReadState.StartupSchemaFailure,
            { IsStoppedOwnProcess: true, Win32ExitCode: 5 } => OwnerActivityReadState.StartupPermissionFailure,
            _ => OwnerActivityReadState.ServiceUnavailable,
        });
    }

    private static OwnerActivityReadOutcome FromTransport(IpcClientException error) => new(error.Kind switch
    {
        IpcClientFailureKind.ConnectUnavailable => OwnerActivityReadState.ServiceUnavailable,
        IpcClientFailureKind.Disconnected => OwnerActivityReadState.Disconnected,
        IpcClientFailureKind.HandshakeDeadline or IpcClientFailureKind.RequestDeadline => OwnerActivityReadState.TimedOut,
        IpcClientFailureKind.ConnectionAccessDenied => OwnerActivityReadState.AccessDenied,
        IpcClientFailureKind.CapabilityUnavailable => OwnerActivityReadState.CapabilityUnavailable,
        IpcClientFailureKind.ServerVerificationUnavailable or IpcClientFailureKind.ServerVerificationFailed =>
            OwnerActivityReadState.IdentityUnverified,
        IpcClientFailureKind.ProtocolError when error.ProtocolCode == IpcErrorCodes.ProtocolVersionMismatch =>
            OwnerActivityReadState.Incompatible,
        IpcClientFailureKind.ProtocolError or IpcClientFailureKind.InvalidOperation or IpcClientFailureKind.InvalidRequest =>
            OwnerActivityReadState.InvalidMessage,
        _ => OwnerActivityReadState.ClientStateError,
    });

    private static OwnerActivityReadOutcome FromResult(GetOwnerActivityResult result) => result switch
    {
        { Page: { } page } => new(OwnerActivityReadState.Ready, page),
        { Unavailable: OwnerActivityIssue.NotReady } => new(OwnerActivityReadState.NotReady),
        { Unavailable: OwnerActivityIssue.Stopping } => new(OwnerActivityReadState.Stopping),
        { Unavailable: OwnerActivityIssue.Busy } => new(OwnerActivityReadState.Busy),
        { Unavailable: OwnerActivityIssue.Deadline } => new(OwnerActivityReadState.Deadline),
        { Unavailable: OwnerActivityIssue.Unreadable } => new(OwnerActivityReadState.Unreadable),
        _ => new(OwnerActivityReadState.InvalidMessage),
    };

    private static OwnerActivityReadOutcome FromError(IpcError error) => new(error.Code switch
    {
        IpcErrorCodes.IndexBusy when error.Retryable => OwnerActivityReadState.Busy,
        IpcErrorCodes.IndexBusy or IpcErrorCodes.ServiceUnavailable => OwnerActivityReadState.Unreadable,
        IpcErrorCodes.ControlTimeout => OwnerActivityReadState.TimedOut,
        IpcErrorCodes.AccessDenied => OwnerActivityReadState.AccessDenied,
        IpcErrorCodes.ProtocolVersionMismatch or IpcErrorCodes.UnknownOperation => OwnerActivityReadState.Incompatible,
        _ => OwnerActivityReadState.InvalidMessage,
    }, CorrelationId: error.CorrelationId);
}
