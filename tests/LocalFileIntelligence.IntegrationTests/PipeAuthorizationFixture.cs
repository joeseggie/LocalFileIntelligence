using System.Buffers.Text;
using System.Security.Cryptography;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Storage;

namespace LocalFileIntelligence.IntegrationTests;

internal sealed class FixturePipeAuthorizationReader(
    Func<string, CancellationToken, Task<IpcCredential?>>? find = null,
    Func<IpcCredential, CancellationToken, Task<IReadOnlyList<IpcRootGrant>?>>? read = null)
    : IIpcAuthorizationReader
{
    private int _finds, _reads;
    internal int Finds => Volatile.Read(ref _finds);
    internal int Reads => Volatile.Read(ref _reads);

    public Task<IpcCredential?> FindCredentialAsync(string profileId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _finds);
        return find?.Invoke(profileId, cancellationToken) ?? Task.FromResult(Find(profileId));
    }

    public Task<IReadOnlyList<IpcRootGrant>?> ReadCurrentGrantsAsync(IpcCredential credential, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _reads);
        return read?.Invoke(credential, cancellationToken)
            ?? Task.FromResult<IReadOnlyList<IpcRootGrant>?>(credential.Kind == IpcCredentialKind.Query ? [new(1, true, true)] : []);
    }

    internal static IpcCredential? Find(string profileId) => profileId switch
    {
        PipeAuthorizationFixture.QueryProfile => PipeAuthorizationFixture.Credential(IpcEndpoint.Query),
        PipeAuthorizationFixture.ControlProfile => PipeAuthorizationFixture.Credential(IpcEndpoint.Control),
        _ => null,
    };
}

internal static class PipeAuthorizationFixture
{
    internal const string QueryProfile = "synthetic-client";
    internal const string ControlProfile = "synthetic-control";
    internal const string QueryCapability = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    internal static OpenSessionRequest Handshake(IpcEndpoint endpoint = IpcEndpoint.Query) => new()
    {
        ProfileId = endpoint == IpcEndpoint.Query ? QueryProfile : ControlProfile,
        Capability = endpoint == IpcEndpoint.Query ? QueryCapability : "BAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
    };

    internal static IpcCredential Credential(IpcEndpoint endpoint) => endpoint == IpcEndpoint.Query
        ? new(1, IpcCredentialKind.Query, Digest(Handshake(endpoint)), 1, true, "local")
        : new(2, IpcCredentialKind.Control, Digest(Handshake(endpoint)), 1, true, "unknown");

    internal static byte[] Digest(OpenSessionRequest request) => SHA256.HashData(Base64Url.DecodeFromChars(request.Capability));

    internal static Task SeedCredentialAsync(SqliteConnectionFactory factory, IpcEndpoint endpoint, CancellationToken token = default) =>
        InsertCredentialAsync(factory, Handshake(endpoint), endpoint == IpcEndpoint.Query ? "query" : "control", token);

    internal static async Task InsertCredentialAsync(SqliteConnectionFactory factory, OpenSessionRequest request, string endpoint,
        CancellationToken token)
    {
        await using SqliteConnectionLease lease = await factory.OpenWriterAsync(token);
        await using var command = lease.Connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO mcp_clients (profile_id, display_name, capability_sha256, enabled, locality, created_at, ipc_endpoint)
            VALUES ($profile, 'Synthetic pipe fixture', $digest, 1, $locality, '2026-01-01T00:00:00.000Z', $endpoint);
            """;
        command.Parameters.AddWithValue("$profile", request.ProfileId);
        command.Parameters.AddWithValue("$digest", Digest(request));
        command.Parameters.AddWithValue("$locality", endpoint == "query" ? "local" : "unknown");
        command.Parameters.AddWithValue("$endpoint", endpoint);
        await command.ExecuteNonQueryAsync(token);
    }
}
