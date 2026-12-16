namespace LocalFileIntelligence.Application.Persistence;

public enum IpcCredentialKind { Query, Control }

public sealed record IpcCredential(
    long Id, IpcCredentialKind Kind, byte[] Digest, long Generation, bool Enabled, string Locality);

// Membership means metadata is granted, even if the root is currently disabled.
public readonly record struct IpcRootGrant(long RootId, bool AllowsContent, bool RootEnabled)
{
    public const int MaximumPerClient = 32;
}

public interface IIpcAuthorizationReader
{
    Task<IpcCredential?> FindCredentialAsync(string profileId, CancellationToken cancellationToken);

    // null means the bound credential is no longer current; an empty list is a valid credential with no root grants.
    Task<IReadOnlyList<IpcRootGrant>?> ReadCurrentGrantsAsync(IpcCredential credential, CancellationToken cancellationToken);
}
