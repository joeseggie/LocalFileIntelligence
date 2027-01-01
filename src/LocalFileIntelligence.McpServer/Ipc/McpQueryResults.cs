using System.Text;
using System.Text.Json;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.McpServer.Ipc;

internal abstract class McpQueryOutcome
{
    private McpQueryOutcome() { }

    internal sealed class InvalidArguments : McpQueryOutcome;

    internal sealed class Completed(byte[] utf8, bool isError, string? diagnosticCode = null) : McpQueryOutcome
    {
        internal ReadOnlySpan<byte> Utf8 => utf8;
        internal JsonElement StructuredContent { get; } = JsonElement.Parse(utf8);
        internal string Text { get; } = Encoding.UTF8.GetString(utf8);
        internal bool IsError { get; } = isError;
        internal string? DiagnosticCode { get; } = diagnosticCode;
    }
}

internal static class McpQueryResults
{
    internal static McpQueryOutcome.Completed Success<T>(T result) where T : class =>
        McpQueryWire.TryWriteEnvelope(result, isError: false, out byte[]? json)
            ? new(json, isError: false)
            : LocalError(IpcErrorCodes.SizeLimitExceeded);

    internal static McpQueryOutcome.Completed WireError(IpcError error) => error.Code switch
    {
        IpcErrorCodes.RootNotFound or IpcErrorCodes.RootDisabled or IpcErrorCodes.FileNotFound or IpcErrorCodes.PathOutsideRoot
            or IpcErrorCodes.ContentNotAvailable or IpcErrorCodes.UnsupportedFileType or IpcErrorCodes.SizeLimitExceeded
            or IpcErrorCodes.IndexBusy or IpcErrorCodes.ServiceUnavailable or IpcErrorCodes.AccessDenied => SemanticError(error),
        IpcErrorCodes.ProtocolVersionMismatch => GenericError(error.CorrelationId, IpcErrorCodes.ProtocolVersionMismatch),
        _ => GenericError(error.CorrelationId),
    };

    internal static McpQueryOutcome.Completed ClientError(IpcClientException failure) => failure.Kind switch
    {
        IpcClientFailureKind.ConnectUnavailable or IpcClientFailureKind.Disconnected =>
            LocalError(IpcErrorCodes.ServiceUnavailable, retryable: true),
        IpcClientFailureKind.HandshakeDeadline or IpcClientFailureKind.RequestDeadline =>
            LocalError(IpcErrorCodes.IndexBusy, retryable: true),
        IpcClientFailureKind.ConnectionAccessDenied or IpcClientFailureKind.CapabilityUnavailable =>
            LocalError(IpcErrorCodes.AccessDenied),
        IpcClientFailureKind.ServerVerificationUnavailable =>
            LocalError(IpcErrorCodes.ServiceUnavailable, diagnosticCode: "SERVER_VERIFICATION_UNAVAILABLE"),
        IpcClientFailureKind.ServerVerificationFailed =>
            LocalError(IpcErrorCodes.ServiceUnavailable, diagnosticCode: "SERVER_VERIFICATION_FAILED"),
        IpcClientFailureKind.InvalidRequest when failure.ProtocolCode == IpcErrorCodes.SizeLimitExceeded =>
            LocalError(IpcErrorCodes.SizeLimitExceeded),
        IpcClientFailureKind.ProtocolError when failure.ProtocolCode == IpcErrorCodes.ProtocolVersionMismatch =>
            GenericError(Guid.NewGuid(), IpcErrorCodes.ProtocolVersionMismatch),
        _ => GenericError(Guid.NewGuid()),
    };

    internal static McpQueryOutcome.Completed LocalError(string code, bool retryable = false, string? diagnosticCode = null) =>
        SemanticError(IpcError.Create(code, Guid.NewGuid(), retryable), diagnosticCode);

    private static McpQueryOutcome.Completed SemanticError(IpcError error, string? diagnosticCode = null) =>
        Error(new(error.Code, error.Message, error.Retryable, error.CorrelationId), diagnosticCode);

    private static McpQueryOutcome.Completed GenericError(Guid correlationId, string? diagnosticCode = null) =>
        Error(new(IpcErrorCodes.ServiceUnavailable, McpQueryWire.GenericFailureMessage, Retryable: false, correlationId),
            diagnosticCode);

    private static McpQueryOutcome.Completed Error(McpQueryError error, string? diagnosticCode = null) =>
        McpQueryWire.TryWriteEnvelope(error, isError: true, out byte[]? json)
            ? new(json, isError: true, diagnosticCode)
            : throw new InvalidOperationException("The fixed query error exceeds the response budget.");

    private sealed record McpQueryError(string Code, string Message, bool Retryable, Guid CorrelationId);
}
