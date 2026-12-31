using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Search;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;

namespace LocalFileIntelligence.IntegrationTests;

internal sealed class ContentSearchFixture : IDisposable
{
    internal const string Stamp = "2026-01-01T00:00:00.000Z";
    private static readonly DateTimeOffset Now = UtcTimestamp.Parse(Stamp);
    internal static readonly IpcCredential QueryCredential = Credential(IpcEndpoint.Query);
    internal readonly string Path = Directory.CreateDirectory(System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"lfi-search-{Guid.NewGuid():N}")).FullName;

    internal async Task<SqliteConnectionFactory> OpenAsync()
    {
        var factory = await SqliteConnectionFactory.CreateAsync(System.IO.Path.Combine(Path, "data"));
        try
        {
            await SqliteMigrationRunner.ApplyAsync(factory);
            await SeedCredentialAsync(factory, IpcEndpoint.Query);
            return factory;
        }
        catch
        {
            factory.Dispose();
            throw;
        }
    }

    internal static async Task<IndexRoot> AddRootAsync(SqliteConnectionFactory factory, string name, bool? content = true)
    {
        SqliteIndexRootRepository roots = new(factory);
        IndexRoot initial = await roots.AddAsync(new($@"C:\lfi-synthetic-search\{name}", name, "synthetic-volume", name, Now));
        IndexRoot root = Assert.IsType<IndexRoot>(await roots.UpdateStateAsync(initial.Id, true, IndexRootStatus.Ready, Now));
        if (content is { } granted)
        {
            await GrantAsync(factory, root.Id, granted);
        }

        return root;
    }

    internal static Task GrantAsync(SqliteConnectionFactory factory, long root, bool content) =>
        ExecuteAsync(factory, """
            INSERT INTO client_root_grants (client_id, root_id, allow_metadata, allow_content, granted_at)
            SELECT id, $root, 1, $content, $stamp FROM mcp_clients WHERE profile_id = $profile;
            """, ("$root", root), ("$content", content), ("$stamp", Stamp), ("$profile", QueryProfile));

    internal static async Task<long> AddFileAsync(SqliteConnectionFactory factory, long root, string relative, string text,
        VerifiedRootMetadata? evidence = null)
    {
        string key = relative.ToUpperInvariant();
        int separator = relative.LastIndexOf('\\');
        await using var lease = await factory.OpenWriterAsync();
        await using var transaction = lease.Connection.BeginTransaction();
        await using var command = lease.Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension, entry_type, size_bytes,
                created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status, volume_file_identity,
                ntfs_change_time_ticks, last_seen_generation)
            VALUES ($root, $path, $key, $parent, $name, '.txt', 'file', $size, $created, $modified, $stamp, 'extracted',
                'indexed', $identity, $change, (SELECT scan_generation FROM index_roots WHERE id = $root));
            INSERT INTO file_contents (file_id, file_revision, extracted_text, extractor, extractor_version, extracted_at, content_length)
            VALUES (last_insert_rowid(), 1, $text, 'synthetic', '1', $stamp, $units);
            UPDATE index_roots SET index_revision = index_revision + 1 WHERE id = $root;
            SELECT last_insert_rowid();
            """;
        Bind(command, [("$root", root), ("$path", relative), ("$key", key), ("$parent", separator < 0 ? "" : key[..separator]),
            ("$name", relative[(separator + 1)..]), ("$size", evidence?.SizeBytes ?? text.Length),
            ("$created", UtcTimestamp.Format(evidence?.CreatedAtFs ?? Now)), ("$modified", UtcTimestamp.Format(evidence?.ModifiedAtFs ?? Now)),
            ("$identity", evidence?.VolumeFileIdentity ?? $"synthetic-{key}"), ("$change", evidence?.NtfsChangeTimeTicks ?? 1),
            ("$stamp", Stamp), ("$text", text), ("$units", text.Length)]);
        long id = Assert.IsType<long>(await command.ExecuteScalarAsync());
        await transaction.CommitAsync();
        return id;
    }

    [SupportedOSPlatform("windows")]
    internal static async Task<long> AddVerifiedFileAsync(SqliteConnectionFactory factory, IndexRoot root, string name, string text)
    {
        await File.WriteAllTextAsync(System.IO.Path.Combine(root.Path, name), text);
        WindowsEnrolledTreeReaderTests.PrimeHashFixture(System.IO.Path.Combine(root.Path, name));
        var lookup = new WindowsVerifiedPathReader().Open(root, new(root.Id, root.PolicyRevision, new RootExclusionRules([])),
            name.ToUpperInvariant(), default);
        using var file = Assert.IsType<VerifiedPathLookup.Opened>(lookup).File;
        Assert.NotNull(file.Observation.File.NtfsChangeTimeTicks);
        return await AddFileAsync(factory, root.Id, name, text, file.Observation.File);
    }

    internal static Task AddBatchAsync(SqliteConnectionFactory factory, long root, int count, string text, int first = 1) =>
        ExecuteAsync(factory, """
            BEGIN IMMEDIATE;
            WITH RECURSIVE seq(n) AS (VALUES ($first) UNION ALL SELECT n + 1 FROM seq WHERE n < $last)
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension, entry_type, size_bytes,
                created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status, volume_file_identity, ntfs_change_time_ticks)
            SELECT $root, printf('bulk-%06d.txt', n), printf('BULK-%06d.TXT', n), '', printf('bulk-%06d.txt', n),
                '.txt', 'file', $units, $stamp, $stamp, $stamp, 'extracted', 'indexed', printf('synthetic-%d', n), 1
            FROM seq;
            INSERT INTO file_contents (file_id, file_revision, extracted_text, extractor, extractor_version, extracted_at, content_length)
            SELECT id, revision, $text, 'synthetic', '1', $stamp, $units
            FROM file_entries WHERE root_id = $root AND name BETWEEN printf('bulk-%06d.txt', $first) AND printf('bulk-%06d.txt', $last);
            UPDATE index_roots SET index_revision = index_revision + 1 WHERE id = $root;
            COMMIT;
            """, ("$root", root), ("$first", first), ("$last", first + count - 1), ("$text", text), ("$units", text.Length), ("$stamp", Stamp));

    internal static async Task ExecuteAsync(SqliteConnectionFactory factory, string sql, params (string Key, object Value)[] parameters)
    {
        await using var lease = await factory.OpenWriterAsync();
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = sql;
        Bind(command, parameters);
        await command.ExecuteNonQueryAsync();
    }

    internal static void Bind(SqliteCommand command, IEnumerable<(string Key, object Value)> parameters)
    {
        foreach (var (key, value) in parameters)
        {
            command.Parameters.AddWithValue(key, value);
        }
    }

    internal static async Task<ContentSearchOutcome> SearchAsync(SqliteConnectionFactory factory, ContentSearchRequest request,
        IBrowsePathVerifier? probe = null, Func<long, Func<ContentSearchMatch, bool>>? sizing = null, CancellationToken token = default)
    {
        var grants = await new SqliteIpcAuthorizationReader(factory).ReadCurrentGrantsAsync(QueryCredential, token);
        ContentSearchQueries queries = new(new SqliteContentSearchReader(factory), probe ?? new Probe(),
            static _ => false, TimeProvider.System, TimeSpan.FromSeconds(5));
        return await queries.SearchAsync(QueryCredential, Assert.IsAssignableFrom<IReadOnlyList<IpcRootGrant>>(grants),
            request, sizing ?? (static _ => static _ => true), token);
    }

    public void Dispose() => Directory.Delete(Path, recursive: true);

    internal sealed class Probe(Func<IndexRoot, IReadOnlyList<BrowsePathComponent>, CancellationToken, Task<BrowseProbeResult>>? verify = null)
        : IBrowsePathVerifier
    {
        public Task<BrowseProbeResult> VerifyAsync(IndexRoot root, IReadOnlyList<BrowsePathComponent> chain, CancellationToken token) =>
            verify?.Invoke(root, chain, token) ?? Task.FromResult(new BrowseProbeResult(BrowseProbeState.Verified, chain.Count));
    }
}
