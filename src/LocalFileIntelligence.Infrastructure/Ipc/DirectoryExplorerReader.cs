using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.Infrastructure.Ipc;

public enum ExplorerReadState
{
    Ready, Busy, Disconnected, Unavailable, Unprovisioned, IdentityUnverified, AccessDenied, Incompatible,
    InvalidMessage, InvalidPath, RootUnavailable, RootDisabled, RootOffline, EntryUnavailable, SizeLimit, ClientStateError,
}

public sealed record ExplorerReadResult<T>(ExplorerReadState State, T? Value = null, Guid? CorrelationId = null) where T : class;

public interface IDirectoryExplorerReader
{
    Task<ExplorerReadResult<ListIndexRootsResult>> RootsAsync(CancellationToken token);
    Task<ExplorerReadResult<ListDirectoryResult>> PageAsync(ListDirectoryRequest request, CancellationToken token);
    Task<ExplorerReadResult<GetDirectoryTreeResult>> TreeAsync(GetDirectoryTreeRequest request, CancellationToken token);
    Task<ExplorerReadResult<GetFileMetadataResult>> MetadataAsync(GetFileMetadataRequest request, CancellationToken token);
}

public interface ISearchReader
{
    Task<ExplorerReadResult<ListIndexRootsResult>> RootsAsync(CancellationToken token);
    Task<ExplorerReadResult<SearchFilesResult>> SearchFilesAsync(SearchFilesRequest request, CancellationToken token);
    Task<ExplorerReadResult<SearchContentResult>> SearchContentAsync(SearchContentRequest request, CancellationToken token);
}

[SupportedOSPlatform("windows")]
public sealed class DirectoryExplorerReader : IDirectoryExplorerReader, ISearchReader
{
    private readonly Func<NamedPipeClient?> _createClient;

    public DirectoryExplorerReader() : this(CreateInstalledClient) { }

    internal DirectoryExplorerReader(Func<NamedPipeClient?> createClient) => _createClient = createClient;

    public Task<ExplorerReadResult<ListIndexRootsResult>> RootsAsync(CancellationToken token) =>
        ReadAsync<ListIndexRootsRequest, ListIndexRootsResult>(QueryOperations.ListIndexRoots, new(), token);

    public Task<ExplorerReadResult<ListDirectoryResult>> PageAsync(ListDirectoryRequest request, CancellationToken token) =>
        ReadAsync<ListDirectoryRequest, ListDirectoryResult>(QueryOperations.ListDirectory, request, token);

    public Task<ExplorerReadResult<GetDirectoryTreeResult>> TreeAsync(GetDirectoryTreeRequest request, CancellationToken token) =>
        ReadAsync<GetDirectoryTreeRequest, GetDirectoryTreeResult>(QueryOperations.GetDirectoryTree, request, token);

    public Task<ExplorerReadResult<GetFileMetadataResult>> MetadataAsync(GetFileMetadataRequest request, CancellationToken token) =>
        ReadAsync<GetFileMetadataRequest, GetFileMetadataResult>(QueryOperations.GetFileMetadata, request, token);

    public Task<ExplorerReadResult<SearchFilesResult>> SearchFilesAsync(SearchFilesRequest request, CancellationToken token) =>
        ReadAsync<SearchFilesRequest, SearchFilesResult>(QueryOperations.SearchFiles, request, token);

    public Task<ExplorerReadResult<SearchContentResult>> SearchContentAsync(SearchContentRequest request, CancellationToken token) =>
        ReadAsync<SearchContentRequest, SearchContentResult>(QueryOperations.SearchContent, request, token);

    private async Task<ExplorerReadResult<TResult>> ReadAsync<TRequest, TResult>(string operation, TRequest request, CancellationToken token)
        where TRequest : class where TResult : class
    {
        token.ThrowIfCancellationRequested();
        NamedPipeClient? client;
        try
        {
            client = _createClient();
        }
        catch (Exception error) when (error is ArgumentException or SecurityException or UnauthorizedAccessException or Win32Exception)
        {
            return new(ExplorerReadState.ClientStateError);
        }

        if (client is null)
        {
            return new(ExplorerReadState.ClientStateError);
        }

        await using (client.ConfigureAwait(false))
        {
            try
            {
                await client.ConnectAsync(token).ConfigureAwait(false);
                var session = await client.OpenQuerySessionAsync(token).ConfigureAwait(false);
                if (session.Error is { } denied)
                {
                    return FromError<TResult>(denied);
                }

                var reply = await client.SendAsync<TRequest, TResult>(operation, request, token).ConfigureAwait(false);
                return reply.Error is { } error ? FromError<TResult>(error)
                    : reply.Result is { } value ? new(ExplorerReadState.Ready, value) : new(ExplorerReadState.InvalidMessage);
            }
            catch (IpcClientException error)
            {
                return new(error.Kind switch
                {
                    IpcClientFailureKind.ConnectUnavailable => ExplorerReadState.Disconnected,
                    IpcClientFailureKind.HandshakeDeadline or IpcClientFailureKind.RequestDeadline => ExplorerReadState.Busy,
                    IpcClientFailureKind.Disconnected => ExplorerReadState.Disconnected,
                    IpcClientFailureKind.CapabilityUnavailable => ExplorerReadState.Unprovisioned,
                    IpcClientFailureKind.ServerVerificationFailed or IpcClientFailureKind.ServerVerificationUnavailable =>
                        ExplorerReadState.IdentityUnverified,
                    IpcClientFailureKind.ConnectionAccessDenied => ExplorerReadState.AccessDenied,
                    IpcClientFailureKind.ProtocolError when error.ProtocolCode == IpcErrorCodes.ProtocolVersionMismatch =>
                        ExplorerReadState.Incompatible,
                    IpcClientFailureKind.ProtocolError or IpcClientFailureKind.InvalidOperation or IpcClientFailureKind.InvalidRequest =>
                        ExplorerReadState.InvalidMessage,
                    _ => ExplorerReadState.ClientStateError,
                });
            }
        }
    }

    private static NamedPipeClient? CreateInstalledClient()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User is { } owner ? new(owner, IpcEndpoint.Query) : null;
    }

    private static ExplorerReadResult<T> FromError<T>(IpcError error) where T : class => new(error.Code switch
    {
        IpcErrorCodes.IndexBusy when error.Retryable => ExplorerReadState.Busy,
        IpcErrorCodes.ServiceUnavailable when error.Retryable => ExplorerReadState.Disconnected,
        IpcErrorCodes.ServiceUnavailable => ExplorerReadState.Unavailable,
        IpcErrorCodes.AccessDenied => ExplorerReadState.AccessDenied,
        IpcErrorCodes.RootNotFound => ExplorerReadState.RootUnavailable,
        IpcErrorCodes.RootDisabled => ExplorerReadState.RootDisabled,
        IpcErrorCodes.FileNotFound => ExplorerReadState.EntryUnavailable,
        IpcErrorCodes.PathOutsideRoot => ExplorerReadState.InvalidPath,
        IpcErrorCodes.SizeLimitExceeded => ExplorerReadState.SizeLimit,
        IpcErrorCodes.ProtocolVersionMismatch or IpcErrorCodes.UnknownOperation => ExplorerReadState.Incompatible,
        IpcErrorCodes.InvalidRequest => ExplorerReadState.InvalidMessage,
        _ => ExplorerReadState.Unavailable,
    }, CorrelationId: error.CorrelationId);
}
