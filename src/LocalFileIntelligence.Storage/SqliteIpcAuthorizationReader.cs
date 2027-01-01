using LocalFileIntelligence.Application.Persistence;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

internal sealed class SqliteIpcAuthorizationReader(SqliteConnectionFactory factory) : IIpcAuthorizationReader
{
    private const string CurrentCredential =
        """
        c.id = $id AND c.ipc_endpoint = $endpoint AND c.enabled = 1
        AND c.credential_generation = $generation AND c.capability_sha256 = $digest
        """;

    internal static async Task<bool> IsCurrentControlAsync(SqliteTransaction tx, IpcCredential credential, CancellationToken token)
    {
        if (credential.Kind != IpcCredentialKind.Control)
        {
            return false;
        }

        await using SqliteCommand command = (tx.Connection ?? throw new InvalidOperationException("The writer is closed.")).CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT 1 FROM mcp_clients c WHERE {CurrentCredential};";
        BindCredential(command, credential);
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is 1L;
    }
    public async Task<IpcCredential?> FindCredentialAsync(string profileId, CancellationToken cancellationToken)
    {
        await using SqliteConnectionLease lease = await OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, ipc_endpoint, capability_sha256, credential_generation, enabled, locality
            FROM mcp_clients WHERE profile_id = $profile;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        await using var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        IpcCredentialKind kind = rows.GetString(1) switch
        {
            "query" => IpcCredentialKind.Query,
            "control" => IpcCredentialKind.Control,
            _ => throw new InvalidDataException("An IPC credential has an invalid endpoint."),
        };
        byte[] digest = rows.GetFieldValue<byte[]>(2);
        if (rows.GetInt64(0) <= 0 || digest.Length != 32 || rows.GetInt64(3) <= 0)
        {
            throw new InvalidDataException("An IPC credential is invalid.");
        }

        return new(rows.GetInt64(0), kind, digest, rows.GetInt64(3), rows.GetBoolean(4), rows.GetString(5));
    }

    public async Task<IReadOnlyList<IpcRootGrant>?> ReadCurrentGrantsAsync(
        IpcCredential credential, CancellationToken cancellationToken)
    {
        await using SqliteConnectionLease lease = await OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        return await ReadCurrentGrantsAsync(lease.Connection, null, credential, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<IpcRootGrant>?> ReadCurrentGrantsAsync(SqliteConnection connection,
        SqliteTransaction? transaction, IpcCredential credential, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // One statement observes the credential and its grants in the same SQLite snapshot.
        command.CommandText =
            $"""
            SELECT g.root_id, g.allow_content, r.enabled
            FROM mcp_clients c
            LEFT JOIN client_root_grants g ON c.ipc_endpoint = 'query' AND g.client_id = c.id AND g.allow_metadata = 1
            LEFT JOIN index_roots r ON r.id = g.root_id
            WHERE {CurrentCredential}
            ORDER BY g.root_id
            LIMIT $limit;
            """;
        BindCredential(command, credential);
        command.Parameters.AddWithValue("$limit", IpcRootGrant.MaximumPerClient + 1);

        await using var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        if (rows.IsDBNull(0))
        {
            return Array.Empty<IpcRootGrant>();
        }

        List<IpcRootGrant> grants = [];
        do
        {
            if (grants.Count == IpcRootGrant.MaximumPerClient || rows.IsDBNull(2))
            {
                throw new InvalidDataException("The IPC grant snapshot is invalid or exceeds its limit.");
            }

            grants.Add(new(rows.GetInt64(0), rows.GetBoolean(1), rows.GetBoolean(2)));
        }
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false));

        return grants.AsReadOnly();
    }

    private static void BindCredential(SqliteCommand command, IpcCredential credential)
    {
        command.Parameters.AddWithValue("$id", credential.Id);
        command.Parameters.AddWithValue("$endpoint", credential.Kind switch
        {
            IpcCredentialKind.Query => "query",
            IpcCredentialKind.Control => "control",
            _ => throw new ArgumentOutOfRangeException(nameof(credential)),
        });
        command.Parameters.AddWithValue("$generation", credential.Generation);
        command.Parameters.AddWithValue("$digest", credential.Digest);
    }

    private async Task<SqliteConnectionLease> OpenReaderAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await factory.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteConnectionFactory.ConnectionSettingsException error)
        {
            throw new InvalidDataException("Could not verify the SQLite authorization reader settings.", error);
        }
    }
}
