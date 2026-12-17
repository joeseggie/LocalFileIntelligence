namespace LocalFileIntelligence.Contracts.V1;

public readonly record struct IpcProtocolVersion(int Major, int Minor)
{
    public static IpcProtocolVersion Current => new(1, 2);

    internal bool IsValid => Major > 0 && Minor >= 0;
}

public abstract class IpcRequest
{
    private protected IpcRequest(IpcProtocolVersion protocolVersion, Guid requestId, string operation)
    {
        ProtocolVersion = protocolVersion;
        RequestId = requestId;
        Operation = operation;
    }

    public IpcProtocolVersion ProtocolVersion { get; }
    public Guid RequestId { get; }
    public string Operation { get; }
}

public sealed class IpcRequest<TPayload>(
    IpcProtocolVersion protocolVersion,
    Guid requestId,
    string operation,
    TPayload payload) : IpcRequest(protocolVersion, requestId, operation) where TPayload : class
{
    public TPayload Payload { get; } = payload;
}

public abstract record IpcRequestReadResult
{
    private IpcRequestReadResult() { }

    public sealed record Accepted(IpcRequest Request) : IpcRequestReadResult;

    public sealed record Rejected(Guid? RequestId, IpcError Error) : IpcRequestReadResult;
}

internal readonly record struct IpcDecodedRequest(IpcRequestReadResult Outcome, IpcProtocolVersion? OfferedVersion);

public sealed class IpcResponse<TResult> where TResult : class
{
    private IpcResponse(IpcProtocolVersion protocolVersion, Guid requestId, TResult? result, IpcError? error)
    {
        ProtocolVersion = protocolVersion;
        RequestId = requestId;
        Result = result;
        Error = error;
    }

    public IpcProtocolVersion ProtocolVersion { get; }
    public Guid RequestId { get; }
    public TResult? Result { get; }
    public IpcError? Error { get; }

    public static IpcResponse<TResult> Success(IpcProtocolVersion version, Guid requestId, TResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new(version, requestId, result, null);
    }

    public static IpcResponse<TResult> Failure(IpcProtocolVersion version, Guid requestId, IpcError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(version, requestId, null, error);
    }
}
