using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.Infrastructure.Ipc;

public static class McpQueryWire
{
    public static string GenericFailureMessage => IpcErrorCodes.GenericMessage;

    public static void Preflight<TRequest, TResult>(string operation, TRequest request)
        where TRequest : class where TResult : class
    {
        if (operation == QueryOperations.OpenSession || IpcOperation.Find(operation) is not { Endpoint: IpcEndpoint.Query } definition
            || definition.RequestType != typeof(TRequest) || definition.ResultType != typeof(TResult))
        {
            throw new ArgumentException("The operation and DTO types must identify a query.", nameof(operation));
        }

        CryptographicOperations.ZeroMemory(IpcJson.WriteRequest(
            new IpcRequest<TRequest>(IpcProtocolVersion.Current, Guid.NewGuid(), operation, request)));
    }

    [SupportedOSPlatform("windows")]
    public static void RequireQueryClient(NamedPipeClient client)
    {
        if (!client.IsQueryEndpoint)
        {
            throw new IpcClientException(IpcClientFailureKind.InvalidOperation);
        }
    }

    public static bool TryWriteEnvelope<T>(T payload, bool isError, [NotNullWhen(true)] out byte[]? json) where T : class
    {
        byte[] data = IpcJson.SerializeResult(payload);
        try
        {
            if (McpResultCopies.EnvelopeSize(data, isError) > IpcLimits.MaxMcpResultCopiesBytes)
            {
                json = null;
                return false;
            }

            ReadOnlySpan<byte> prefix = McpResultCopies.Prefix(isError), suffix = McpResultCopies.Suffix;
            json = new byte[prefix.Length + data.Length + suffix.Length];
            prefix.CopyTo(json);
            data.CopyTo(json.AsSpan(prefix.Length));
            suffix.CopyTo(json.AsSpan(prefix.Length + data.Length));
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }
}
