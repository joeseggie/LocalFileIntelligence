using System.Buffers;
using System.Text;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

internal enum RootSelectionFailure { DifferentIdentity, Overlap, Limit }

internal readonly record struct RootSelection(IndexRoot? Existing = null, RootSelectionFailure? Failure = null);

public sealed partial class SqliteIndexRootRepository : IIndexRootRepository, IOwnerExclusionRepository
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly SqliteConnectionFactory _connectionFactory;

    private const string RegistrationColumns =
        """
        id, path, path_key, display_name, enabled, status, volume_identity, directory_identity,
        policy_revision, index_revision, created_at, updated_at, last_scan_at, last_error, scan_generation
        """;
    internal const string SelectColumns = RegistrationColumns + ", cache_state";

    public SqliteIndexRootRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public async Task<IndexRoot> AddAsync(
        IndexRootRegistration registration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registration);
        cancellationToken.ThrowIfCancellationRequested();
        registration = NormalizeRegistration(registration);

        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        RootSelection selection = await CheckSelectionAsync(transaction, registration, cancellationToken)
            .ConfigureAwait(false);
        if (selection.Failure is { } failure)
        {
            throw new InvalidOperationException(failure switch
            {
                RootSelectionFailure.DifferentIdentity => "The normalized root path is already associated with another directory identity.",
                RootSelectionFailure.Overlap => "The selected directory overlaps an existing root.",
                RootSelectionFailure.Limit => $"At most {IndexingConfiguration.MaximumSelectedFolders} folders may be registered.",
                _ => throw new InvalidOperationException("Unexpected root selection result."),
            });
        }

        IndexRoot root = selection.Existing ?? await InsertAsync(transaction, registration, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return root;
    }

    internal static IndexRootRegistration NormalizeRegistration(IndexRootRegistration registration)
    {
        string path = SelectedFolderPath.Normalize(registration.Path);
        ValidateText(registration.DisplayName, nameof(registration.DisplayName), 256);
        ValidateText(registration.VolumeIdentity, nameof(registration.VolumeIdentity), 1024);
        ValidateText(registration.DirectoryIdentity, nameof(registration.DirectoryIdentity), 1024);
        return registration with { Path = path };
    }

    internal static async Task<IndexRoot> InsertAsync(
        SqliteTransaction transaction, IndexRootRegistration registration, CancellationToken cancellationToken)
    {
        SqliteConnection connection = transaction.Connection ?? throw new InvalidOperationException("The writer is not open.");
        await using SqliteCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            """
            INSERT INTO index_roots (
                path, path_key, display_name, enabled, status, volume_identity, directory_identity,
                policy_revision, index_revision, created_at, updated_at)
            VALUES (
                $path, $path_key, $display_name, 0, 'pending', $volume_identity, $directory_identity,
                1, 0, $created_at, $created_at);
            SELECT last_insert_rowid();
            """;
        insert.Parameters.AddWithValue("$path", registration.Path);
        insert.Parameters.AddWithValue("$path_key", SelectedFolderPath.NormalizeKey(registration.Path));
        insert.Parameters.AddWithValue("$display_name", registration.DisplayName);
        insert.Parameters.AddWithValue("$volume_identity", registration.VolumeIdentity);
        insert.Parameters.AddWithValue("$directory_identity", registration.DirectoryIdentity);
        insert.Parameters.AddWithValue("$created_at", UtcTimestamp.Format(registration.CreatedAt));
        long id = Convert.ToInt64(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);

        return await GetByIdAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The inserted root could not be read back.");
    }

    public async Task<IndexRoot?> GetByIdAsync(long id, CancellationToken cancellationToken = default)
    {
        if (id <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(id), "A root ID must be positive.");
        }

        try
        {
            await using SqliteConnectionLease lease = await _connectionFactory.OpenReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            return await GetByIdAsync(lease.Connection, transaction: null, id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException
            or InvalidDataException or FormatException)
        {
            throw new IndexRootReadException(error);
        }
    }

    public async Task<RootExclusionSnapshot?> GetExclusionsAsync(
        long id, long expectedPolicyRevision, CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedPolicyRevision);
        try
        {
            await using SqliteConnectionLease lease = await _connectionFactory.OpenReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            SqliteConnection connection = lease.Connection;
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
            await using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT 1 FROM index_roots WHERE id = $id AND policy_revision = $revision;";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$revision", expectedPolicyRevision);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                return null;
            }

            RootExclusionRules rules = await ReadExclusionsAsync(connection, transaction, id, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new(id, expectedPolicyRevision, rules);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException
            or InvalidDataException or FormatException)
        {
            throw new IndexRootReadException(error);
        }
    }

    public async Task<IndexRoot> ReplaceExclusionsAsync(
        long id, long expectedPolicyRevision, IReadOnlyList<IndexPathExclusion> exclusions,
        DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedPolicyRevision);
        cancellationToken.ThrowIfCancellationRequested();
        RootExclusionRules replacement = new(exclusions);
        string timestamp = UtcTimestamp.Format(updatedAt);

        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        IndexRoot current = await GetByIdAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The index root does not exist.");
        if (current.PolicyRevision != expectedPolicyRevision)
        {
            throw new InvalidOperationException("The expected exclusion policy revision is no longer current.");
        }

        RootExclusionRules? previous;
        try
        {
            previous = await ReadExclusionsAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            // An explicit replacement can repair malformed policy data, but cannot trust its old key ranges.
            previous = null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (previous is not null && replacement.IsEquivalentTo(previous))
        {
            return current;
        }

        await SaveExclusionsAsync(transaction, id, timestamp, replacement, previous, transitions: null, cancellationToken)
            .ConfigureAwait(false);
        IndexRoot updated = await GetByIdAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The updated root could not be read back.");
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    private static async Task SaveExclusionsAsync(SqliteTransaction transaction, long id, string timestamp,
        RootExclusionRules replacement, RootExclusionRules? previous, ExclusionTransitions? transitions, CancellationToken cancellationToken)
    {
        SqliteConnection connection = transaction.Connection ?? throw new InvalidOperationException("The writer is closed.");
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root_id", id);
        command.CommandText = "DELETE FROM excluded_paths WHERE root_id = $root_id;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await InsertExclusionsAsync(connection, transaction, id, timestamp, replacement, cancellationToken)
            .ConfigureAwait(false);
        if (transitions is null)
        {
            await ApplyExclusionsAsync(connection, transaction, id, replacement, previous, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ApplyTransitionsAsync(transaction, transitions, cancellationToken).ConfigureAwait(false);
        }
        command.CommandText =
            """
            UPDATE index_roots
            SET policy_revision = policy_revision + 1, index_revision = index_revision + 1, updated_at = $updated_at
            WHERE id = $root_id;
            """;
        command.Parameters.AddWithValue("$updated_at", timestamp);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidDataException("The exclusion policy revision was not written.");
        }
        command.CommandText =
            $"""
            UPDATE index_jobs SET status = 'cancelled', completed_at = $updated_at,
                lease_owner = NULL, lease_until = NULL
            WHERE root_id = $root_id AND status IN ('queued', 'running')
              AND {SqliteIndexJobRepository.HasPathPayload("index_jobs")};
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<IndexRoot>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnectionLease lease = await _connectionFactory.OpenReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        return await ReadRootsAsync(lease.Connection, transaction: null, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<IndexRoot>> ReadRootsAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken, bool hasCacheState = true)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        string projection = hasCacheState ? SelectColumns : RegistrationColumns + ", 'current'";
        command.CommandText = $"SELECT {projection} FROM index_roots ORDER BY id LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", IndexingConfiguration.MaximumSelectedFolders + 1);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        List<IndexRoot> roots = [];
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (roots.Count == IndexingConfiguration.MaximumSelectedFolders)
            {
                throw new InvalidDataException("The persisted root count exceeds the supported limit.");
            }

            roots.Add(ReadRoot(reader));
        }

        return roots;
    }

    public async Task<IndexRoot?> UpdateDetailsAsync(
        long id,
        string displayName,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        ValidateText(displayName, nameof(displayName), 256);
        cancellationToken.ThrowIfCancellationRequested();
        string timestamp = UtcTimestamp.Format(updatedAt);

        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        IndexRoot? current = await GetByIdAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (string.Equals(current.DisplayName, displayName, StringComparison.Ordinal))
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return current;
        }

        await using SqliteCommand update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            """
            UPDATE index_roots
            SET display_name = $display_name, updated_at = $updated_at, index_revision = index_revision + 1
            WHERE id = $id;
            """;
        update.Parameters.AddWithValue("$display_name", displayName);
        update.Parameters.AddWithValue("$updated_at", timestamp);
        update.Parameters.AddWithValue("$id", id);
        await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        IndexRoot root = await GetByIdAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The updated root could not be read back.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return root;
    }

    public async Task<IndexRoot?> UpdateStateAsync(
        long id,
        bool enabled,
        IndexRootStatus status,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        _ = ToDatabaseStatus(status);
        cancellationToken.ThrowIfCancellationRequested();

        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        IndexRoot? current = await GetByIdAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (current.Enabled == enabled && current.Status == status)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return current;
        }

        IndexRoot root = await WriteStateAsync(transaction, id, enabled, status, updatedAt, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return root;
    }

    internal static async Task<IndexRoot> WriteStateAsync(
        SqliteTransaction transaction, long id, bool enabled, IndexRootStatus status, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        if (status == IndexRootStatus.Scanning)
        {
            throw new InvalidOperationException("Only a new scan run can put the root into the scanning state.");
        }

        SqliteConnection connection = transaction.Connection ?? throw new InvalidOperationException("The writer is not open.");
        string timestamp = UtcTimestamp.Format(updatedAt);
        await using SqliteCommand update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            """
            UPDATE index_roots
            SET enabled = $enabled, status = $status, updated_at = $updated_at,
                policy_revision = policy_revision + CASE WHEN enabled <> $enabled THEN 1 ELSE 0 END,
                index_revision = index_revision + 1
            WHERE id = $id;
            """;
        update.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
        update.Parameters.AddWithValue("$status", ToDatabaseStatus(status));
        update.Parameters.AddWithValue("$updated_at", timestamp);
        update.Parameters.AddWithValue("$id", id);
        await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        if (status == IndexRootStatus.Paused)
        {
            await using SqliteCommand cancelJobs = connection.CreateCommand();
            cancelJobs.Transaction = transaction;
            cancelJobs.CommandText =
                """
                UPDATE index_jobs
                SET status = 'cancelled', completed_at = $updated_at, lease_owner = NULL, lease_until = NULL
                WHERE root_id = $root_id AND status IN ('queued', 'running');
                """;
            cancelJobs.Parameters.AddWithValue("$root_id", id);
            cancelJobs.Parameters.AddWithValue("$updated_at", timestamp);
            await cancelJobs.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return await GetByIdAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The updated root could not be read back.");
    }

    public async Task<bool> RemoveAsync(long id, CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        cancellationToken.ThrowIfCancellationRequested();

        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        return await DeleteAsync(lease.Connection, null, id, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<bool> DeleteAsync(
        SqliteConnection connection, SqliteTransaction? transaction, long id, CancellationToken cancellationToken)
    {
        await using SqliteCommand delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM index_roots WHERE id = $id;";
        delete.Parameters.AddWithValue("$id", id);
        return await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    internal static async Task<RootExclusionRules> ReadExclusionsAsync(
        SqliteConnection connection, SqliteTransaction transaction, long id, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT CASE WHEN length(CAST(relative_path AS BLOB)) <= $max_bytes THEN CAST(relative_path AS BLOB) END,
                   CASE WHEN length(CAST(path_key AS BLOB)) <= $max_bytes THEN CAST(path_key AS BLOB) END, recursive
            FROM excluded_paths WHERE root_id = $root_id ORDER BY path_key LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$root_id", id);
        command.Parameters.AddWithValue("$limit", RootExclusionRules.MaximumCount + 1);
        command.Parameters.AddWithValue("$max_bytes", RootExclusionRules.MaximumPathCharacters * 3);

        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        List<IndexPathExclusion> exclusions = [];
        int characters = 0;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (exclusions.Count == RootExclusionRules.MaximumCount || reader.IsDBNull(0) || reader.IsDBNull(1))
            {
                throw new InvalidDataException("The stored exclusion policy exceeds its size limit.");
            }

            string relativePath = ReadExclusionText(reader, 0);
            characters += relativePath.Length;
            if (characters > RootExclusionRules.MaximumPathCharacters)
            {
                throw new InvalidDataException("The stored exclusion policy exceeds its size limit.");
            }

            long recursive = reader.GetInt64(2);
            if (recursive is not (0 or 1) || !IsCanonicalPath(relativePath, ReadExclusionText(reader, 1)))
            {
                throw new InvalidDataException("The stored exclusion rule is invalid.");
            }

            exclusions.Add(new(relativePath, recursive == 1));
        }

        return new(exclusions);
    }

    private static bool IsCanonicalPath(string path, string key)
    {
        try
        {
            return IndexEntryPath.Normalize(path) == path && path.ToUpperInvariant() == key;
        }
        catch (FormatException error)
        {
            throw new InvalidDataException("A stored exclusion path is invalid.", error);
        }
    }

    private static string ReadExclusionText(SqliteDataReader reader, int ordinal)
    {
        try
        {
            return StrictUtf8.GetString(reader.GetFieldValue<byte[]>(ordinal));
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("A stored exclusion path is not valid UTF-8.", error);
        }
    }

    private static async Task InsertExclusionsAsync(
        SqliteConnection connection, SqliteTransaction transaction, long rootId, string timestamp,
        RootExclusionRules rules, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO excluded_paths (root_id, relative_path, path_key, recursive, created_at)
            VALUES ($root_id, $path, $key, $recursive, $created_at);
            """;
        command.Parameters.AddWithValue("$root_id", rootId);
        command.Parameters.AddWithValue("$created_at", timestamp);
        SqliteParameter path = command.Parameters.Add("$path", SqliteType.Text);
        SqliteParameter key = command.Parameters.Add("$key", SqliteType.Text);
        SqliteParameter recursive = command.Parameters.Add("$recursive", SqliteType.Integer);
        foreach (RootExclusionRules.Rule rule in rules.Rules)
        {
            path.Value = rule.RelativePath;
            key.Value = rule.PathKey;
            recursive.Value = rule.Recursive ? 1 : 0;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ApplyExclusionsAsync(
        SqliteConnection connection, SqliteTransaction transaction, long rootId,
        RootExclusionRules replacement, RootExclusionRules? previous, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root_id", rootId);
        await UpdateExclusionRowsAsync(command, replacement, SqliteExclusionPolicy.MarkExact,
            SqliteExclusionPolicy.MarkDescendants, cancellationToken).ConfigureAwait(false);

        if (previous is null)
        {
            command.CommandText = SqliteExclusionPolicy.ResetUnmatched;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await UpdateExclusionRowsAsync(command, previous, SqliteExclusionPolicy.ResetExact,
                SqliteExclusionPolicy.ResetDescendants, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task UpdateExclusionRowsAsync(
        SqliteCommand command, RootExclusionRules rules, string point, string range, CancellationToken cancellationToken)
    {
        SqliteParameter key = command.Parameters.Add("$key", SqliteType.Text);
        foreach (RootExclusionRules.Rule rule in rules.Rules)
        {
            key.Value = rule.PathKey;
            command.CommandText = point;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (rule.Recursive)
            {
                command.CommandText = range;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        command.Parameters.Remove(key);
    }

    internal static async Task<IndexRoot?> GetByIdAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long id,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {SelectColumns} FROM index_roots WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRoot(reader) : null;
    }

    private static async Task<IndexRoot?> GetByPathKeyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string pathKey,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {SelectColumns} FROM index_roots WHERE path_key = $path_key;";
        command.Parameters.AddWithValue("$path_key", pathKey);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRoot(reader) : null;
    }

    internal static async Task<RootSelection> CheckSelectionAsync(
        SqliteTransaction transaction, IndexRootRegistration registration, CancellationToken cancellationToken)
    {
        SqliteConnection connection = transaction.Connection ?? throw new InvalidOperationException("The writer is not open.");
        string pathKey = SelectedFolderPath.NormalizeKey(registration.Path);
        if (await GetByPathKeyAsync(connection, transaction, pathKey, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return existing.VolumeIdentity == registration.VolumeIdentity && existing.DirectoryIdentity == registration.DirectoryIdentity
                ? new(Existing: existing) : new(Failure: RootSelectionFailure.DifferentIdentity);
        }

        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT path_key, volume_identity, directory_identity FROM index_roots;";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        int count = 0;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string existingKey = reader.GetString(0);
            bool sameVolume = reader.GetString(1) == registration.VolumeIdentity;
            if (SelectedFolderPath.Overlaps(existingKey, pathKey)
                || (sameVolume && (reader.GetString(2) == registration.DirectoryIdentity
                    || SelectedFolderPath.Overlaps(existingKey[2..], pathKey[2..]))))
            {
                return new(Failure: RootSelectionFailure.Overlap);
            }

            if (++count == IndexingConfiguration.MaximumSelectedFolders)
            {
                return new(Failure: RootSelectionFailure.Limit);
            }
        }

        return default;
    }

    internal static IndexRoot ReadRoot(SqliteDataReader reader)
    {
        return new IndexRoot(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt64(4) == 1,
            ParseDatabaseStatus(reader.GetString(5)),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetInt64(8),
            reader.GetInt64(9),
            UtcTimestamp.Parse(reader.GetString(10)),
            UtcTimestamp.Parse(reader.GetString(11)),
            reader.IsDBNull(12) ? null : UtcTimestamp.Parse(reader.GetString(12)),
            reader.IsDBNull(13) ? null : ReadLastError(reader.GetString(13)))
        {
            ScanGeneration = reader.GetInt64(14),
            CacheState = reader.GetString(15) switch
            {
                "current" => RootCacheState.Current,
                "pending" => RootCacheState.Pending,
                "invalidated" => RootCacheState.Invalidated,
                _ => throw new InvalidDataException("The root cache has an invalid state."),
            },
        };
    }

    private static string ReadLastError(string code) =>
        ScanDiagnostics.ParseTerminalCode(code) is not null ? code : ScanDiagnostics.LegacyCode;

    internal static IndexRootStatus ParseDatabaseStatus(string status)
    {
        return status switch
        {
            "pending" => IndexRootStatus.Pending,
            "scanning" => IndexRootStatus.Scanning,
            "ready" => IndexRootStatus.Ready,
            "paused" => IndexRootStatus.Paused,
            "offline" => IndexRootStatus.Offline,
            "access_denied" => IndexRootStatus.AccessDenied,
            "error" => IndexRootStatus.Error,
            _ => throw new InvalidDataException("The database contains an unsupported root status."),
        };
    }

    private static string ToDatabaseStatus(IndexRootStatus status)
    {
        return status switch
        {
            IndexRootStatus.Pending => "pending",
            IndexRootStatus.Scanning => "scanning",
            IndexRootStatus.Ready => "ready",
            IndexRootStatus.Paused => "paused",
            IndexRootStatus.Offline => "offline",
            IndexRootStatus.AccessDenied => "access_denied",
            IndexRootStatus.Error => "error",
            _ => throw new ArgumentOutOfRangeException(nameof(status), "The root status is not supported."),
        };
    }

    private static void ValidateId(long id)
    {
        if (id <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(id), "A root ID must be positive.");
        }
    }

    private static void ValidateText(string value, string parameterName, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > maximumLength
            || value.Any(char.IsControl))
        {
            throw new ArgumentException($"The value must contain 1-{maximumLength} non-control characters.", parameterName);
        }

        ReadOnlySpan<char> remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out _, out int charactersConsumed) != OperationStatus.Done)
            {
                throw new ArgumentException("The value must contain valid Unicode.", parameterName);
            }

            remaining = remaining[charactersConsumed..];
        }
    }
}
