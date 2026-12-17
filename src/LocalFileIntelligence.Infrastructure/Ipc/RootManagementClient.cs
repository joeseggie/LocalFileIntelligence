using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security;
using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.Infrastructure.Ipc;

public enum RootControlState
{
    Succeeded,
    Busy,
    Offline,
    TimedOut,
    Denied,
    IdentityUnverified,
    CapabilityUnavailable,
    Incompatible,
    Rejected,
    InvalidMessage,
    Uncertain,
}

public sealed record RootControlOutcome<T>(RootControlState State, T? Result = null,
    Guid? CorrelationId = null, string? Code = null, bool Authenticated = false) where T : class;

public interface IRootManagementClient
{
    Task<RootControlOutcome<ListManagedRootsResult>> ListAsync(ListManagedRootsRequest request, CancellationToken token);
    Task<RootControlOutcome<ManagedRoot>> EnrollAsync(EnrollRootRequest request, CancellationToken token);
    Task<RootControlOutcome<ManagedRoot>> SetEnabledAsync(SetRootEnabledRequest request, CancellationToken token);
    Task<RootControlOutcome<RemoveRootResult>> RemoveAsync(RootIdRequest request, CancellationToken token);
    Task<RootControlOutcome<ReindexRootResult>> ReindexAsync(RootIdRequest request, CancellationToken token);
}

[SupportedOSPlatform("windows")]
public sealed class RootManagementClient : IRootManagementClient
{
    private readonly Func<NamedPipeClient?> _createClient;

    public RootManagementClient() : this(NamedPipeClient.CreateInstalledControl) { }

    internal RootManagementClient(Func<NamedPipeClient?> createClient) => _createClient = createClient;

    public Task<RootControlOutcome<ListManagedRootsResult>> ListAsync(ListManagedRootsRequest request, CancellationToken token) =>
        SendAsync<ListManagedRootsRequest, ListManagedRootsResult>(ControlOperations.ListManagedRoots, request, mutation: false, token);

    public Task<RootControlOutcome<ManagedRoot>> EnrollAsync(EnrollRootRequest request, CancellationToken token) =>
        SendAsync<EnrollRootRequest, ManagedRoot>(ControlOperations.EnrollRoot, request, mutation: true, token);

    public Task<RootControlOutcome<ManagedRoot>> SetEnabledAsync(SetRootEnabledRequest request, CancellationToken token) =>
        SendAsync<SetRootEnabledRequest, ManagedRoot>(ControlOperations.SetRootEnabled, request, mutation: true, token);

    public Task<RootControlOutcome<RemoveRootResult>> RemoveAsync(RootIdRequest request, CancellationToken token) =>
        SendAsync<RootIdRequest, RemoveRootResult>(ControlOperations.RemoveRoot, request, mutation: true, token);

    public Task<RootControlOutcome<ReindexRootResult>> ReindexAsync(RootIdRequest request, CancellationToken token) =>
        SendAsync<RootIdRequest, ReindexRootResult>(ControlOperations.ReindexRoot, request, mutation: true, token);

    private async Task<RootControlOutcome<TResult>> SendAsync<TRequest, TResult>(
        string operation, TRequest request, bool mutation, CancellationToken token)
        where TRequest : class where TResult : class
    {
        token.ThrowIfCancellationRequested();
        NamedPipeClient? client;
        try
        {
            client = _createClient();
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or Win32Exception)
        {
            return new(RootControlState.IdentityUnverified);
        }

        if (client is null)
        {
            return new(RootControlState.IdentityUnverified);
        }

        await using (client.ConfigureAwait(false))
        {
            bool authenticated = false;
            try
            {
                await client.ConnectAsync(token).ConfigureAwait(false);
                IpcResponse<OpenControlSessionResult> session = await client.OpenControlSessionAsync(token).ConfigureAwait(false);
                if (session.Error is { } denial)
                {
                    return FromError<TResult>(denial, mutation: false, authenticated);
                }

                authenticated = true;
                IpcResponse<TResult> response = await client.SendAsync<TRequest, TResult>(operation, request, token).ConfigureAwait(false);
                return response.Error is { } error
                    ? FromError<TResult>(error, mutation, authenticated)
                    : response.Result is { } result ? new(RootControlState.Succeeded, result, Authenticated: true)
                    : new(mutation ? RootControlState.Uncertain : RootControlState.InvalidMessage, Authenticated: true);
            }
            catch (IpcControlCanceledException)
            {
                return new(RootControlState.Uncertain, Authenticated: authenticated);
            }
            catch (IpcClientException error)
            {
                RootControlState state = error.OutcomeUnknown && mutation ? RootControlState.Uncertain : error.Kind switch
                {
                    IpcClientFailureKind.ConnectUnavailable or IpcClientFailureKind.Disconnected => RootControlState.Offline,
                    IpcClientFailureKind.HandshakeDeadline or IpcClientFailureKind.RequestDeadline => RootControlState.TimedOut,
                    IpcClientFailureKind.ConnectionAccessDenied => RootControlState.Denied,
                    IpcClientFailureKind.CapabilityUnavailable => RootControlState.CapabilityUnavailable,
                    IpcClientFailureKind.ServerVerificationUnavailable or IpcClientFailureKind.ServerVerificationFailed =>
                        RootControlState.IdentityUnverified,
                    IpcClientFailureKind.ProtocolError when error.ProtocolCode == IpcErrorCodes.ProtocolVersionMismatch =>
                        RootControlState.Incompatible,
                    IpcClientFailureKind.InvalidRequest => RootControlState.Rejected,
                    _ => RootControlState.InvalidMessage,
                };
                return new(state, Code: state == RootControlState.Rejected ? error.ProtocolCode : null,
                    Authenticated: authenticated);
            }
        }
    }

    private static RootControlOutcome<T> FromError<T>(IpcError error, bool mutation, bool authenticated) where T : class
    {
        RootControlState state = error.Code switch
        {
            IpcErrorCodes.IndexBusy => RootControlState.Busy,
            IpcErrorCodes.ServiceUnavailable => RootControlState.Offline,
            IpcErrorCodes.ControlTimeout => mutation ? RootControlState.Uncertain : RootControlState.TimedOut,
            IpcErrorCodes.AccessDenied => RootControlState.Denied,
            IpcErrorCodes.ProtocolVersionMismatch or IpcErrorCodes.UnknownOperation => RootControlState.Incompatible,
            IpcErrorCodes.RootNotFound or IpcErrorCodes.RootDisabled or IpcErrorCodes.RootStateConflict
                or IpcErrorCodes.RootPathUnsupported or IpcErrorCodes.RootVerificationFailed
                or IpcErrorCodes.RootOverlap or IpcErrorCodes.RootStorageOverlap or IpcErrorCodes.SizeLimitExceeded
                or IpcErrorCodes.InvalidRequest => RootControlState.Rejected,
            _ => mutation && authenticated ? RootControlState.Uncertain : RootControlState.InvalidMessage,
        };
        return new(state, CorrelationId: error.CorrelationId, Code: state == RootControlState.Rejected ? error.Code : null,
            Authenticated: authenticated && state != RootControlState.Denied);
    }
}
