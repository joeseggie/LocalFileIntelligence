using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class SqliteMigrationRunnerTests
{
    [Fact]
    public async Task CredentialGenerationAndGrantsHaveIndependentLifetimes()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        await SeedCredentialAsync(factory, IpcEndpoint.Query);
        await SeedCredentialAsync(factory, IpcEndpoint.Control);
        await ExecuteAsync(factory, """
            INSERT INTO index_roots (path, path_key, display_name, enabled, status, volume_identity, directory_identity,
                created_at, updated_at)
            VALUES ('C:\Synthetic', 'C:\SYNTHETIC', 'Synthetic', 1, 'ready', 'volume', 'directory',
                '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
            INSERT INTO client_root_grants VALUES (1, 1, 1, 1, '2026-01-01T00:00:00.000Z');
            """);

        SqliteIpcAuthorizationReader reader = new(factory);
        IpcCredential query = Assert.IsType<IpcCredential>(await reader.FindCredentialAsync(QueryProfile, default));
        IpcCredential control = Assert.IsType<IpcCredential>(await reader.FindCredentialAsync(ControlProfile, default));
        Assert.Equal(new IpcRootGrant(1, true, true), Assert.Single((await reader.ReadCurrentGrantsAsync(query, default))!));
        Assert.Empty((await reader.ReadCurrentGrantsAsync(control, default))!);
        Assert.Null(await reader.FindCredentialAsync("synthetic-absent", default));

        await ConstraintAsync("UPDATE mcp_clients SET ipc_endpoint = 'query' WHERE id = 2;");
        await ConstraintAsync("UPDATE mcp_clients SET locality = 'cloud' WHERE id = 2;");
        await ConstraintAsync("""
            INSERT INTO mcp_clients (profile_id, display_name, capability_sha256, created_at, ipc_endpoint)
            SELECT 'synthetic-duplicate', 'Synthetic', capability_sha256, created_at, 'control'
            FROM mcp_clients WHERE id = 1;
            """);
        await ConstraintAsync("INSERT INTO client_root_grants VALUES (2, 1, 1, 0, '2026-01-01T00:00:00.000Z');");
        await ConstraintAsync("UPDATE client_root_grants SET client_id = 2 WHERE client_id = 1;");
        await ConstraintAsync("""
            UPDATE mcp_clients SET capability_sha256 = randomblob(32), credential_generation = credential_generation
            WHERE id = 1;
            """);

        await ExecuteAsync(factory, """
            UPDATE mcp_clients SET display_name = 'Renamed', enabled = enabled, locality = 'cloud' WHERE id = 1;
            UPDATE client_root_grants SET allow_content = 0 WHERE client_id = 1;
            UPDATE index_roots SET enabled = 0 WHERE id = 1;
            """);
        Assert.Equal(new IpcRootGrant(1, false, false), Assert.Single((await reader.ReadCurrentGrantsAsync(query, default))!));

        await ExecuteAsync(factory, "DELETE FROM index_roots WHERE id = 1;");
        Assert.Empty((await reader.ReadCurrentGrantsAsync(query, default))!);
        await ExecuteAsync(factory, """
            UPDATE mcp_clients SET capability_sha256 = randomblob(32), credential_generation = credential_generation + 1
            WHERE id = 1;
            """);
        Assert.Null(await reader.ReadCurrentGrantsAsync(query, default));
        IpcCredential rotated = Assert.IsType<IpcCredential>(await reader.FindCredentialAsync(QueryProfile, default));
        Assert.True(rotated.Generation > query.Generation);
        await ExecuteAsync(factory, "UPDATE mcp_clients SET enabled = 0 WHERE id = 1; UPDATE mcp_clients SET enabled = 1 WHERE id = 1;");
        Assert.Null(await reader.ReadCurrentGrantsAsync(rotated, default));
        await ExecuteAsync(factory, "DELETE FROM mcp_clients WHERE id = 2;");
        Assert.Null(await reader.ReadCurrentGrantsAsync(control, default));

        async Task ConstraintAsync(string sql)
        {
            SqliteException error = await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(factory, sql));
            Assert.Equal(19, error.SqliteErrorCode);
        }
    }

    [Fact]
    public async Task OversizedAuthorizationSnapshotIsRejectedRatherThanTruncated()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        await SeedCredentialAsync(factory, IpcEndpoint.Query);
        await ExecuteAsync(factory, """
            WITH RECURSIVE roots(n) AS (VALUES (1) UNION ALL SELECT n + 1 FROM roots WHERE n < 33)
            INSERT INTO index_roots (path, path_key, display_name, enabled, status, volume_identity, directory_identity,
                created_at, updated_at)
            SELECT 'C:\Synthetic' || n, 'C:\SYNTHETIC' || n, 'Synthetic', 1, 'ready', 'volume', 'directory' || n,
                '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z' FROM roots;
            INSERT INTO client_root_grants
            SELECT 1, id, 1, 0, '2026-01-01T00:00:00.000Z' FROM index_roots;
            """);

        SqliteIpcAuthorizationReader reader = new(factory);
        IpcCredential credential = Assert.IsType<IpcCredential>(await reader.FindCredentialAsync(QueryProfile, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadCurrentGrantsAsync(credential, default));
        await ExecuteAsync(factory, "DELETE FROM client_root_grants WHERE root_id = 33;");
        Assert.Equal(32, Assert.IsAssignableFrom<IReadOnlyList<IpcRootGrant>>(
            await reader.ReadCurrentGrantsAsync(credential, default)).Count);
    }

    private static async Task ExecuteAsync(SqliteConnectionFactory factory, string sql)
    {
        await using SqliteConnectionLease lease = await factory.OpenWriterAsync();
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
