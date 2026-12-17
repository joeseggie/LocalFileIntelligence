using System.Security.Cryptography;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.WindowsService.Ipc;

internal sealed class ManagedRootsHandler(IIndexRootRepository roots)
{
    internal async ValueTask<PipeReply> ReadAsync(PipeRequestContext context, IpcRequest request, CancellationToken token)
    {
        if (request is not IpcRequest<ListManagedRootsRequest> list)
        {
            throw new InvalidOperationException("The root listing handler received a different request.");
        }
        var candidates = (await roots.ListAsync(token).ConfigureAwait(false)).Where(root => root.Id > list.Payload.AfterRootId)
            .OrderBy(static root => root.Id).Select(ToManagedRoot).ToArray();
        for (int count = Math.Min(candidates.Length, list.Payload.Limit); ; count--)
        {
            token.ThrowIfCancellationRequested();
            ListManagedRootsResult page = new()
            {
                Roots = candidates[..count],
                NextAfterRootId = count < candidates.Length ? candidates[count - 1].RootId : null,
            };
            try
            {
                byte[] encoded = IpcJson.WriteResponse(IpcResponse<ListManagedRootsResult>.Success(
                    request.ProtocolVersion, request.RequestId, page), context.Endpoint, request.Operation,
                    request.RequestId, context.VersionPolicy, allowSizeFallback: false);
                CryptographicOperations.ZeroMemory(encoded);
                return new PipeReply.Result<ListManagedRootsResult>(page);
            }
            catch (IpcProtocolException error) when (error.Code == IpcErrorCodes.SizeLimitExceeded)
            {
                if (count <= 1)
                {
                    return new PipeReply.Failure(IpcErrorCodes.SizeLimitExceeded);
                }
            }
        }
    }

    private static ManagedRoot ToManagedRoot(IndexRoot root) =>
        new()
        {
            RootId = root.Id,
            CanonicalPath = root.Path,
            DisplayName = root.DisplayName,
            Enabled = root.Enabled,
            Status = RootStatusMapping.FromDomain(root.Status),
            PolicyRevision = root.PolicyRevision,
            IndexRevision = root.IndexRevision,
            LastScanAt = root.LastScanAt,
        };
}

internal static class RootStatusMapping
{
    internal static RootStatus FromDomain(IndexRootStatus status) => status switch
    {
        IndexRootStatus.Pending => RootStatus.Pending,
        IndexRootStatus.Scanning => RootStatus.Scanning,
        IndexRootStatus.Ready => RootStatus.Ready,
        IndexRootStatus.Paused => RootStatus.Paused,
        IndexRootStatus.Offline => RootStatus.Offline,
        IndexRootStatus.AccessDenied => RootStatus.AccessDenied,
        IndexRootStatus.Error => RootStatus.Error,
        _ => throw new InvalidOperationException("Invalid managed root status."),
    };
}
