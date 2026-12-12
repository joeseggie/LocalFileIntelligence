namespace LocalFileIntelligence.Infrastructure.Ipc;

public enum IpcClientFailureKind
{
    NotConnected,
    AlreadyConnected,
    SessionRequired,
    SessionAlreadyOpen,
    OperationInProgress,
    Disposed,
    ConnectUnavailable,
    ConnectionAccessDenied,
    Disconnected,
    HandshakeDeadline,
    RequestDeadline,
    ServerVerificationUnavailable,
    ServerVerificationFailed,
    InvalidOperation,
    ProtocolError,
    InvalidRequest,
    CapabilityUnavailable,
}

public sealed class IpcClientException : Exception
{
    internal const string UnknownOutcomeMessage = "The control outcome is unknown. Refresh the managed roots before trying again.";

    internal IpcClientException(IpcClientFailureKind kind, bool outcomeUnknown = false, string? protocolCode = null)
        : base(outcomeUnknown ? $"{Describe(kind)} {UnknownOutcomeMessage}" : Describe(kind))
    {
        Kind = kind;
        OutcomeUnknown = outcomeUnknown;
        ProtocolCode = protocolCode;
    }

    public IpcClientFailureKind Kind { get; }
    public bool OutcomeUnknown { get; }
    public string? ProtocolCode { get; }

    private static string Describe(IpcClientFailureKind kind) => kind switch
    {
        IpcClientFailureKind.NotConnected => "Connect to the local indexing service first.",
        IpcClientFailureKind.AlreadyConnected => "The IPC client is already connected.",
        IpcClientFailureKind.SessionRequired => "Open an IPC session before sending requests.",
        IpcClientFailureKind.SessionAlreadyOpen => "An IPC session is already open on this connection.",
        IpcClientFailureKind.OperationInProgress => "An IPC operation or disconnect is already in progress.",
        IpcClientFailureKind.Disposed => "The IPC client has been disposed.",
        IpcClientFailureKind.ConnectUnavailable => "The local indexing service endpoint is unavailable.",
        IpcClientFailureKind.ConnectionAccessDenied => "Windows denied access to the local indexing service endpoint.",
        IpcClientFailureKind.Disconnected => "The IPC connection closed.",
        IpcClientFailureKind.HandshakeDeadline => "The IPC handshake deadline elapsed. Connect again to open a session.",
        IpcClientFailureKind.RequestDeadline => "The IPC request deadline elapsed.",
        IpcClientFailureKind.ServerVerificationUnavailable => "IPC server identity verification is unavailable.",
        IpcClientFailureKind.ServerVerificationFailed => "The IPC server identity could not be verified.",
        IpcClientFailureKind.InvalidOperation => "The IPC operation or its types are not valid for this endpoint.",
        IpcClientFailureKind.InvalidRequest => "The IPC request payload is invalid or exceeds a size limit.",
        IpcClientFailureKind.CapabilityUnavailable => "The IPC session capability is unavailable.",
        _ => "The IPC message violates the v1 protocol.",
    };
}

public sealed class IpcControlCanceledException : OperationCanceledException
{
    internal IpcControlCanceledException(CancellationToken caller)
        : base(IpcClientException.UnknownOutcomeMessage, caller)
    {
    }

    public bool OutcomeUnknown => true;
}
