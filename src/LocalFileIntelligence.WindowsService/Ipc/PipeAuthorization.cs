using System.Buffers.Text;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.WindowsService.Ipc;

internal sealed record VerifiedPipeClient(IpcCredential Credential, DeclaredLocality Locality);

internal sealed class PipeRequestContext(Guid sessionId, IpcCredential credential, IpcEndpoint endpoint,
    IReadOnlyList<IpcRootGrant> grants, Guid correlationId, Func<TimeSpan> admissionBudget, Action enteringCommit,
    IpcVersionPolicy? versionPolicy = null)
{
    internal PipeRequestContext(Guid sessionId, long clientId, IpcEndpoint endpoint, IReadOnlyList<IpcRootGrant> grants,
        IpcCredential credential, IpcVersionPolicy versionPolicy)
        : this(sessionId, credential, endpoint, grants, Guid.Empty, static () => TimeSpan.Zero, static () => { }, versionPolicy)
    {
        if (clientId != credential.Id)
        {
            throw new ArgumentException("The client ID does not match the credential.", nameof(clientId));
        }
    }

    internal Guid SessionId { get; } = sessionId;
    internal long ClientId => Credential.Id;
    internal IReadOnlyList<IpcRootGrant> Grants { get; } = grants;
    internal IpcEndpoint Endpoint { get; } = endpoint;
    internal IpcCredential Credential { get; } = credential;
    internal IpcVersionPolicy VersionPolicy { get; } = versionPolicy ?? IpcVersionPolicy.Default;
    internal Guid CorrelationId { get; } = correlationId;
    internal IpcCredential ControlCredential => Endpoint == IpcEndpoint.Control
        ? Credential : throw new InvalidOperationException("The session is not an owner control session.");
    internal Func<TimeSpan> AdmissionBudget { get; } = admissionBudget;
    internal Action EnteringCommit { get; } = enteringCommit;
}

internal enum PipeScopeKind { Root, File, Aggregate }
internal readonly record struct PipeRootAccess(long RootId, bool Content = false);
internal sealed record PipeReplyScope(PipeScopeKind Kind, IReadOnlyList<PipeRootAccess> Roots)
{
    internal bool IsValid => Enum.IsDefined(Kind) && Roots.Count <= IpcRootGrant.MaximumPerClient
        && (Kind == PipeScopeKind.Aggregate || Roots.Count > 0) && (Kind != PipeScopeKind.File || Roots.Count == 1)
        && Roots.All(static root => root.RootId > 0) && Roots.Select(static root => root.RootId).Distinct().Count() == Roots.Count;

    internal string? Check(IReadOnlyList<IpcRootGrant> grants)
    {
        bool missing = false, disabled = false, contentDenied = false;
        foreach (PipeRootAccess root in Roots)
        {
            IpcRootGrant grant = grants.FirstOrDefault(grant => grant.RootId == root.RootId);
            missing |= grant.RootId == 0;
            disabled |= !grant.RootEnabled;
            contentDenied |= root.Content && !grant.AllowsContent;
        }

        return (Kind, missing, disabled, contentDenied) switch
        {
            (_, false, false, false) => null,
            (PipeScopeKind.Aggregate, _, _, _) => IpcErrorCodes.IndexBusy,
            (PipeScopeKind.File, _, _, _) => IpcErrorCodes.FileNotFound,
            (_, true, _, _) => IpcErrorCodes.RootNotFound,
            (_, _, true, _) => IpcErrorCodes.RootDisabled,
            _ => IpcErrorCodes.AccessDenied,
        };
    }
}

internal readonly record struct PipeRejection(PipeReason Reason, string Code, bool Retryable = false)
{
    internal static PipeRejection Denied(PipeReason reason) => new(reason, IpcErrorCodes.AccessDenied);
    internal static PipeRejection Unavailable(PipeReason reason) => new(reason, IpcErrorCodes.ServiceUnavailable);
}

internal sealed class PipeAuthorizationStoreException()
    : Exception("The IPC authorization store could not be read.");

[SupportedOSPlatform("windows")]
internal sealed class PipeAuthorization(string ownerSid, IIpcAuthorizationReader reader,
    Func<NamedPipeServerStream, string?>? readPeerSid = null)
{
    private static readonly byte[] DummyDigest = new byte[32];

    internal async Task<(VerifiedPipeClient? Client, PipeRejection? Rejection)> AuthenticateAsync(
        NamedPipeServerStream stream, IpcEndpoint endpoint, OpenSessionRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsOwnerPeer(stream))
        {
            return (null, PipeRejection.Denied(PipeReason.PeerRejected));
        }

        token.ThrowIfCancellationRequested();
        byte[]? digest = HashCapability(request.Capability);
        if (digest is null)
        {
            return (null, PipeRejection.Denied(PipeReason.AuthenticationFailed));
        }

        try
        {
            IpcCredential? credential = await ReadStoreAsync(ct => reader.FindCredentialAsync(request.ProfileId, ct), token)
                .ConfigureAwait(false);
            bool matches = CryptographicOperations.FixedTimeEquals(digest, credential?.Digest ?? DummyDigest);
            IpcCredentialKind kind = endpoint == IpcEndpoint.Query ? IpcCredentialKind.Query : IpcCredentialKind.Control;
            if (!matches || credential is not { Enabled: true } || credential.Kind != kind)
            {
                return (null, PipeRejection.Denied(PipeReason.AuthenticationFailed));
            }

            DeclaredLocality locality = credential.Locality switch
            {
                "local" => DeclaredLocality.Local,
                "cloud" => DeclaredLocality.Cloud,
                "unknown" => DeclaredLocality.Unknown,
                _ => throw new PipeAuthorizationStoreException(),
            };
            return (new(credential, locality), null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    internal Task<IReadOnlyList<IpcRootGrant>?> ReadGrantsAsync(PipeSession session, CancellationToken token) =>
        ReadStoreAsync(ct => reader.ReadCurrentGrantsAsync(session.Client.Credential, ct), token);

    private bool IsOwnerPeer(NamedPipeServerStream stream)
    {
        try
        {
            return (readPeerSid ?? WindowsPipeIdentity.ReadPeerSid)(stream) == ownerSid;
        }
        catch (Exception error) when (error is Win32Exception or UnauthorizedAccessException or IOException
            or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static byte[]? HashCapability(string capability)
    {
        Span<byte> raw = stackalloc byte[32];
        try
        {
            return Base64Url.TryDecodeFromChars(capability, raw, out int written) && written == raw.Length
                ? SHA256.HashData(raw) : null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    private static async Task<T> ReadStoreAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            return await read(token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException
            or InvalidDataException or ObjectDisposedException || error is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new PipeAuthorizationStoreException();
        }
    }
}
