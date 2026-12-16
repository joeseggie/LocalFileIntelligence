using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.Infrastructure.Ipc;

public enum DashboardReadState
{
    Connecting,
    Ready,
    Starting,
    Stopping,
    StatusBusy,
    CountsDeadline,
    StatusUnreadable,
    ServiceBusyOrUnavailable,
    ServiceNotReachable,
    TimedOut,
    AccessDenied,
    CapabilityUnavailable,
    IdentityUnverified,
    Incompatible,
    InvalidMessage,
    ClientStateError,
    UnexpectedResponse,
}

public sealed record DashboardReadOutcome(
    DashboardReadState State, DashboardServicePhase? Phase = null,
    DashboardSnapshot? Snapshot = null, Guid? CorrelationId = null)
{
    public bool IsTransient => State is DashboardReadState.Starting or DashboardReadState.Stopping
        or DashboardReadState.StatusBusy or DashboardReadState.CountsDeadline
        or DashboardReadState.ServiceBusyOrUnavailable or DashboardReadState.ServiceNotReachable
        or DashboardReadState.TimedOut;
}

[SupportedOSPlatform("windows")]
public sealed class DashboardStatusReader
{
    private readonly Func<NamedPipeClient?> _createClient;

    public DashboardStatusReader() : this(CreateInstalledClient) { }

    internal DashboardStatusReader(Func<NamedPipeClient?> createClient) => _createClient = createClient;

    public async Task<DashboardReadOutcome> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NamedPipeClient? client;
        try
        {
            client = _createClient();
        }
        catch (Exception error) when (error is ArgumentException or SecurityException or UnauthorizedAccessException or Win32Exception)
        {
            return new(DashboardReadState.ClientStateError);
        }

        if (client is null)
        {
            return new(DashboardReadState.ClientStateError);
        }

        await using (client.ConfigureAwait(false))
        {
            try
            {
                await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
                IpcResponse<OpenControlSessionResult> session = await client.OpenControlSessionAsync(cancellationToken).ConfigureAwait(false);
                if (session.Error is { } denied)
                {
                    return FromError(denied);
                }

                if (session.ProtocolVersion is not { Major: 1, Minor: >= 1 })
                {
                    return new(DashboardReadState.Incompatible);
                }

                IpcResponse<GetDashboardStatusResult> reply = await client.SendAsync<GetDashboardStatusRequest, GetDashboardStatusResult>(
                    ControlOperations.GetDashboardStatus, new(), cancellationToken).ConfigureAwait(false);
                return reply.Error is { } error ? FromError(error) : FromResult(reply.Result);
            }
            catch (IpcClientException error)
            {
                return new(error.Kind switch
                {
                    IpcClientFailureKind.ConnectUnavailable => DashboardReadState.ServiceBusyOrUnavailable,
                    IpcClientFailureKind.Disconnected => DashboardReadState.ServiceNotReachable,
                    IpcClientFailureKind.HandshakeDeadline or IpcClientFailureKind.RequestDeadline => DashboardReadState.TimedOut,
                    IpcClientFailureKind.ConnectionAccessDenied => DashboardReadState.AccessDenied,
                    IpcClientFailureKind.CapabilityUnavailable => DashboardReadState.CapabilityUnavailable,
                    IpcClientFailureKind.ServerVerificationUnavailable or IpcClientFailureKind.ServerVerificationFailed =>
                        DashboardReadState.IdentityUnverified,
                    IpcClientFailureKind.ProtocolError when error.ProtocolCode == IpcErrorCodes.ProtocolVersionMismatch =>
                        DashboardReadState.Incompatible,
                    IpcClientFailureKind.ProtocolError or IpcClientFailureKind.InvalidOperation or IpcClientFailureKind.InvalidRequest =>
                        DashboardReadState.InvalidMessage,
                    _ => DashboardReadState.ClientStateError,
                });
            }
        }
    }

    private static NamedPipeClient? CreateInstalledClient()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User is { } owner ? new(owner, IpcEndpoint.Control, foregroundInstance: null) : null;
    }

    private static DashboardReadOutcome FromResult(GetDashboardStatusResult? result) => result switch
    {
        { Snapshot: { } snapshot } => new(DashboardReadState.Ready, result.Phase, snapshot),
        { SnapshotUnavailable: DashboardSnapshotIssue.NotReady } => new(DashboardReadState.Starting, result.Phase),
        { SnapshotUnavailable: DashboardSnapshotIssue.Stopping } => new(DashboardReadState.Stopping, result.Phase),
        { SnapshotUnavailable: DashboardSnapshotIssue.Busy } => new(DashboardReadState.StatusBusy, result.Phase),
        { SnapshotUnavailable: DashboardSnapshotIssue.Deadline } => new(DashboardReadState.CountsDeadline, result.Phase),
        { SnapshotUnavailable: DashboardSnapshotIssue.Unreadable } => new(DashboardReadState.StatusUnreadable, result.Phase),
        _ => new(DashboardReadState.InvalidMessage),
    };

    private static DashboardReadOutcome FromError(IpcError error) => new(error.Code switch
    {
        IpcErrorCodes.IndexBusy when error.Retryable => DashboardReadState.StatusBusy,
        IpcErrorCodes.IndexBusy or IpcErrorCodes.ServiceUnavailable => DashboardReadState.StatusUnreadable,
        // The dashboard is a read, even when the shared control transport times out.
        IpcErrorCodes.ControlTimeout => DashboardReadState.TimedOut,
        IpcErrorCodes.AccessDenied => DashboardReadState.AccessDenied,
        IpcErrorCodes.ProtocolVersionMismatch or IpcErrorCodes.UnknownOperation => DashboardReadState.Incompatible,
        IpcErrorCodes.InvalidRequest or IpcErrorCodes.SizeLimitExceeded => DashboardReadState.InvalidMessage,
        _ => DashboardReadState.UnexpectedResponse,
    }, CorrelationId: error.CorrelationId);
}
