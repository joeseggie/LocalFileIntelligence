using System.Globalization;
using System.IO;
using System.Text.Json;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

public sealed class SqliteFileEntryRepository : IFileEntryRepository, IScanFileEntryRepository, IIndexMaintenance
{
    private const int MaximumChildren = 500;
    internal const int TombstoneBatchSize = 256;
    internal const int MaximumRetirementText = 4_194_304;
    internal const string TombstoneAssignments =
        """
        is_deleted = 1, deleted_at = $deleted_at, revision = revision + 1,
        sha256 = NULL, last_indexed_at = NULL, extraction_status = 'pending',
        indexing_status = 'pending', last_error = NULL
        """;
    private const string ExpiredTombstoneCandidates =
        """
        SELECT id, root_id FROM file_entries WHERE is_deleted = 1 AND deleted_at <= $cutoff
        ORDER BY deleted_at, id LIMIT $limit
        """;
    // Keep the bounded tombstone seek on the outer side of the file-job lookups.
    internal static readonly string ExpiredTombstoneJobCandidates =
        $"""
        SELECT j.id FROM ({ExpiredTombstoneCandidates}) AS f
        CROSS JOIN index_jobs AS j INDEXED BY jobs_by_file
        WHERE j.root_id = f.root_id AND j.file_id = f.id
        LIMIT $limit
        """;
    private readonly SqliteConnectionFactory _connectionFactory;

    private const string SelectColumns =
        """
        id, root_id, relative_path, path_key, parent_path_key, name, extension, entry_type, size_bytes,
        created_at_fs, modified_at_fs, last_seen_at, last_indexed_at, sha256, extraction_status,
        indexing_status, is_deleted, deleted_at, volume_file_identity, revision, last_seen_generation, ntfs_change_time_ticks
        """;

    private const string CurrentHashCandidate =
        """
        root_id = $root_id AND id = $id AND revision = $revision
        AND volume_file_identity = $identity AND entry_type = 'file' AND is_deleted = 0
        AND ntfs_change_time_ticks IS NOT NULL AND last_seen_generation = $generation
        """;

    private const string CurrentHashFile = CurrentHashCandidate + " AND indexing_status <> 'excluded'";

    public SqliteFileEntryRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public async Task<FileEntry?> GetByIdAsync(
        long rootId,
        long id,
        CancellationToken cancellationToken = default)
    {
        ValidateId(rootId, nameof(rootId));
        ValidateId(id, nameof(id));
        await using SqliteConnectionLease lease = await _connectionFactory.OpenReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        return await GetByIdAsync(lease.Connection, transaction: null, rootId, id, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<FileEntry?> GetByPathAsync(
        long rootId,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        ValidateId(rootId, nameof(rootId));
        cancellationToken.ThrowIfCancellationRequested();
        string pathKey = IndexEntryPath.NormalizeKey(relativePath);
        await using SqliteConnectionLease lease = await _connectionFactory.OpenReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        return await GetByPathKeyAsync(lease.Connection, transaction: null, rootId, pathKey, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<FileEntry>> ListChildrenAsync(
        long rootId,
        string parentRelativePath,
        string? afterRelativePath,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidateId(rootId, nameof(rootId));
        if (limit is < 1 or > MaximumChildren)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), $"The child page size must be between 1 and {MaximumChildren}.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        string parentPathKey = IndexEntryPath.NormalizeParentKey(parentRelativePath);
        string? afterPathKey = afterRelativePath is null ? null : IndexEntryPath.NormalizeKey(afterRelativePath);
        string continuationPredicate = afterPathKey is null ? string.Empty : "AND path_key > $after_path_key";

        await using SqliteConnectionLease lease = await _connectionFactory.OpenReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        await using SqliteCommand command = lease.Connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT {SelectColumns}
            FROM file_entries AS f
            WHERE root_id = $root_id
              AND parent_path_key = $parent_path_key
              AND is_deleted = 0
              AND indexing_status <> 'excluded'
              AND EXISTS (
                  SELECT 1 FROM index_roots AS r WHERE r.id = f.root_id AND r.enabled = 1
                    AND r.status IN ({SqliteIndexJobRepository.RetainedRootStatuses})
                    AND r.cache_state = 'current' AND f.last_seen_generation >= r.visible_generation_floor
              )
              AND NOT {SqliteExclusionPolicy.Matches("f.root_id", "f.path_key")}
              {continuationPredicate}
            ORDER BY path_key
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$root_id", rootId);
        command.Parameters.AddWithValue("$parent_path_key", parentPathKey);
        if (afterPathKey is not null)
        {
            command.Parameters.AddWithValue("$after_path_key", afterPathKey);
        }

        command.Parameters.AddWithValue("$limit", limit);

        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        List<FileEntry> entries = [];
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    public Task<RootCacheDrainResult?> DrainRootCacheAsync(long afterRootId, CancellationToken cancellationToken) =>
        SqliteRootCache.DrainAsync(_connectionFactory, afterRootId, cancellationToken);

    public async Task<int> PurgeExpiredTombstonesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        string cutoff = UtcTimestamp.Format(now.AddDays(-7));
        await using SqliteConnectionLease writer = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        await using SqliteTransaction tx = writer.Connection.BeginTransaction(deferred: false);
        await using SqliteCommand command = writer.Connection.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$cutoff", cutoff);
        SqliteParameter limit = command.Parameters.AddWithValue("$limit", TombstoneBatchSize);
        command.CommandText = $"DELETE FROM index_jobs WHERE id IN ({ExpiredTombstoneJobCandidates});";
        int remaining = TombstoneBatchSize - await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        int removed = 0;
        if (remaining > 0)
        {
            limit.Value = remaining;
            command.CommandText =
                $"""
                DELETE FROM file_entries AS f WHERE f.id IN (SELECT id FROM ({ExpiredTombstoneCandidates}))
                  AND NOT EXISTS (
                      SELECT 1 FROM index_jobs AS j INDEXED BY jobs_by_file
                      WHERE j.root_id = f.root_id AND j.file_id = f.id
                  );
                """;
            removed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return removed;
    }

    public async Task<FileEntry> UpsertAsync(
        long rootId,
        FileEntryObservation observation,
        CancellationToken cancellationToken = default)
    {
        ValidateId(rootId, nameof(rootId));
        cancellationToken.ThrowIfCancellationRequested();
        NormalizedObservation normalized = NormalizeObservation(observation);

        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        await EnsureRootExistsAsync(connection, transaction, rootId, cancellationToken).ConfigureAwait(false);

        FileEntry? existing = await GetByPathKeyAsync(
                connection,
                transaction,
                rootId,
                normalized.PathKey,
                cancellationToken)
            .ConfigureAwait(false);
        bool excluded = await SqliteExclusionPolicy.IsExcludedAsync(connection, transaction, rootId, normalized.PathKey,
            cancellationToken).ConfigureAwait(false);
        FileEntry updated = await WriteObservationAsync(connection, transaction, rootId, existing, normalized, excluded,
            cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<bool> IsScanContextCurrentAsync(
        ScanObservationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            await using SqliteConnectionLease lease = await _connectionFactory.OpenReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            return await IsScanContextCurrentAsync(lease.Connection, transaction: null, context, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (IsContextReadError(error))
        {
            throw new ScanContextReadException(error);
        }
    }

    public async Task<ScanObservationResult> UpsertFromScanAsync(
        ScanObservationContext context, FileEntryObservation observation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        NormalizedObservation normalized = NormalizeObservation(observation);
        long rootId = context.Run.RootId;
        if (normalized.LastSeenGeneration != context.Run.Generation || normalized.VolumeFileIdentity is null)
        {
            throw new ArgumentException("A scan observation requires the current generation and a physical identity.",
            nameof(observation));
        }

        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        try
        {
            if (!await IsScanContextCurrentAsync(connection, transaction, context, cancellationToken).ConfigureAwait(false))
            {
                return new(ScanObservationOutcome.Stale);
            }

            if (await SqliteExclusionPolicy.IsExcludedAsync(connection, transaction, rootId, normalized.PathKey,
                    cancellationToken).ConfigureAwait(false))
            {
                return new(ScanObservationOutcome.Excluded);
            }
        }
        catch (Exception error) when (IsContextReadError(error))
        {
            throw new ScanContextReadException(error);
        }

        FileEntry? existing = await GetByPathKeyAsync(connection, transaction, rootId, normalized.PathKey, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null && existing.LastSeenGeneration == context.Run.Generation
            && (!string.Equals(existing.RelativePath, normalized.RelativePath, StringComparison.Ordinal)
            || !string.Equals(existing.VolumeFileIdentity, normalized.VolumeFileIdentity, StringComparison.Ordinal)))
        {
            return new(ScanObservationOutcome.Conflict);
        }

        FileEntry applied = await WriteObservationAsync(connection, transaction, rootId, existing, normalized, excluded: false,
            cancellationToken)
            .ConfigureAwait(false);
        bool firstObservation = existing is null || existing.LastSeenGeneration < context.Run.Generation;
        if (firstObservation)
        {
            await SqliteScanRunRepository.AddProgressAsync(connection, transaction, context.Run.Id, processed: 1, failed: 0,
                cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(ScanObservationOutcome.Applied, applied, firstObservation);
    }

    public async Task<HashEligibility> CheckHashEligibilityAsync(
        ScanObservationContext context, long fileId, long expectedRevision, string expectedIdentity,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ValidateId(fileId, nameof(fileId));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedRevision);
        ValidateText(expectedIdentity, nameof(expectedIdentity), 1024);
        try
        {
            await using SqliteConnectionLease lease = await _connectionFactory.OpenReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            await using SqliteTransaction transaction = lease.Connection.BeginTransaction(deferred: true);
            return await ReadHashEligibilityAsync(lease.Connection, transaction, context, fileId, expectedRevision,
                expectedIdentity, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (IsContextReadError(error))
        {
            throw new ScanContextReadException(error);
        }
    }

    public async Task<HashCommitOutcome> TryCommitHashAsync(
        ScanObservationContext context, long fileId, long expectedRevision, string expectedIdentity, string sha256,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ValidateId(fileId, nameof(fileId));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedRevision);
        ValidateText(expectedIdentity, nameof(expectedIdentity), 1024);
        ArgumentNullException.ThrowIfNull(sha256);
        if (sha256.Length != 64 || sha256.AsSpan().ContainsAnyExcept("0123456789abcdef"))
        {
            throw new ArgumentException("The hash must be 64 lowercase hexadecimal characters.", nameof(sha256));
        }

        cancellationToken.ThrowIfCancellationRequested();
        long rootId = context.Run.RootId;
        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        HashEligibility eligibility;
        try
        {
            eligibility = await ReadHashEligibilityAsync(connection, transaction, context, fileId, expectedRevision,
                expectedIdentity, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (IsContextReadError(error))
        {
            throw new ScanContextReadException(error);
        }

        if (eligibility != HashEligibility.Eligible)
        {
            return eligibility switch
            {
                HashEligibility.FileStale => HashCommitOutcome.FileStale,
                HashEligibility.ScanStale => HashCommitOutcome.ScanStale,
                HashEligibility.Excluded => HashCommitOutcome.Excluded,
                _ => throw new InvalidOperationException("The hash eligibility outcome is unknown."),
            };
        }

        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE file_entries SET sha256 = $sha256 WHERE {CurrentHashFile} AND sha256 IS NULL;";
        AddHashFileParameters(command, context, fileId, expectedRevision, expectedIdentity);
        command.Parameters.AddWithValue("$sha256", sha256);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
        {
            command.CommandText = $"SELECT sha256 FROM file_entries WHERE {CurrentHashFile};";
            object? previous = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return previous is string digest && string.Equals(digest, sha256, StringComparison.Ordinal)
                ? HashCommitOutcome.Unchanged : HashCommitOutcome.FileStale;
        }

        await BumpRootRevisionAsync(connection, transaction, rootId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return HashCommitOutcome.Committed;
    }

    internal static bool IsSamePathObservation(FileEntry existing, VerifiedRootMetadata metadata) =>
        !HasObservationChanged(existing, NormalizePathObservation(metadata, existing.LastSeenGeneration, existing.LastSeenAt),
            excluded: false);

    internal static async Task PublishPathObservationAsync(
        SqliteConnection connection, SqliteTransaction tx, long rootId, long generation, FileEntry? existing,
        VerifiedRootMetadata metadata, string? digest, DateTimeOffset now, CancellationToken token)
    {
        NormalizedObservation observation = NormalizePathObservation(metadata, generation, now);
        bool needsObservation = existing is null || existing.LastSeenGeneration != generation
            || HasObservationChanged(existing, observation, excluded: false);
        FileEntry applied = needsObservation
            ? await WriteObservationAsync(connection, tx, rootId, existing, observation, excluded: false, token)
                .ConfigureAwait(false)
            : existing ?? throw new InvalidOperationException("An unchanged observation requires an existing entry.");
        if (digest is null || string.Equals(applied.Sha256, digest, StringComparison.Ordinal))
        {
            return;
        }

        if (digest.Length != 64 || digest.AsSpan().ContainsAnyExcept("0123456789abcdef"))
        {
            throw new ArgumentException("The hash must be 64 lowercase hexadecimal characters.", nameof(digest));
        }

        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"UPDATE file_entries SET sha256 = $sha256 WHERE {CurrentHashFile} AND sha256 IS NULL;";
        command.Parameters.AddWithValue("$root_id", rootId);
        command.Parameters.AddWithValue("$id", applied.Id);
        command.Parameters.AddWithValue("$revision", applied.Revision);
        command.Parameters.AddWithValue("$identity", metadata.VolumeFileIdentity);
        command.Parameters.AddWithValue("$generation", generation);
        command.Parameters.AddWithValue("$sha256", digest);
        if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
        {
            throw new InvalidDataException("The verified digest did not match the committed file revision.");
        }

        if (!needsObservation)
        {
            await BumpRootRevisionAsync(connection, tx, rootId, token).ConfigureAwait(false);
        }
    }

    private static NormalizedObservation NormalizePathObservation(VerifiedRootMetadata metadata, long generation, DateTimeOffset now) =>
        NormalizeObservation(new(metadata.RelativePath, metadata.EntryType, metadata.SizeBytes, metadata.CreatedAtFs,
            metadata.ModifiedAtFs, now, metadata.VolumeFileIdentity, generation, metadata.NtfsChangeTimeTicks));

    public async Task<FileEntry?> RenameAsync(
        long rootId,
        string oldRelativePath,
        FileEntryObservation observation,
        CancellationToken cancellationToken = default)
    {
        ValidateId(rootId, nameof(rootId));
        cancellationToken.ThrowIfCancellationRequested();
        string oldPathKey = IndexEntryPath.NormalizeKey(oldRelativePath);
        NormalizedObservation normalized = NormalizeObservation(observation);

        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        await EnsureRootExistsAsync(connection, transaction, rootId, cancellationToken).ConfigureAwait(false);

        FileEntry? existing = await GetByPathKeyAsync(
                connection,
                transaction,
                rootId,
                oldPathKey,
                cancellationToken)
            .ConfigureAwait(false);
        if (existing is null || existing.IsDeleted)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (existing.EntryType == IndexEntryType.Directory
            && !string.Equals(existing.PathKey, normalized.PathKey, StringComparison.Ordinal)
            && await HasDescendantsAsync(connection, transaction, rootId, existing.PathKey, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new InvalidOperationException("Renaming a populated directory is not supported.");
        }

        bool excluded = await SqliteExclusionPolicy.IsExcludedAsync(connection, transaction, rootId, normalized.PathKey,
            cancellationToken).ConfigureAwait(false);
        FileEntry renamed = await ApplyObservationAsync(
                connection,
                transaction,
                rootId,
                existing,
                normalized,
                excluded,
                cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return renamed;
    }

    internal async Task<FileEntry?> TombstoneAsync(
        long rootId,
        string relativePath,
        DateTimeOffset deletedAt,
        CancellationToken cancellationToken = default)
    {
        ValidateId(rootId, nameof(rootId));
        cancellationToken.ThrowIfCancellationRequested();
        string pathKey = IndexEntryPath.NormalizeKey(relativePath);
        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(cancellationToken)
            .ConfigureAwait(false);
        SqliteConnection connection = lease.Connection;
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        await EnsureRootExistsAsync(connection, transaction, rootId, cancellationToken).ConfigureAwait(false);

        FileEntry? existing = await GetByPathKeyAsync(connection, transaction, rootId, pathKey, cancellationToken)
            .ConfigureAwait(false);
        if (existing is null || existing.IsDeleted || existing.IndexingStatus == FileEntryIndexingStatus.Excluded
            || await SqliteExclusionPolicy.IsExcludedAsync(connection, transaction, rootId, pathKey, cancellationToken)
                .ConfigureAwait(false))
        {
            return existing;
        }

        await TombstoneRowsAsync(transaction, rootId, [existing.Id], deletedAt, cancellationToken).ConfigureAwait(false);
        FileEntry tombstone = await GetByIdAsync(connection, transaction, rootId, existing.Id, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("The tombstoned file entry could not be read back.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return tombstone;
    }

    internal static async Task TombstoneRowsAsync(SqliteTransaction transaction, long rootId,
        IReadOnlyList<long> ids, DateTimeOffset deletedAt, CancellationToken cancellationToken)
    {
        SqliteConnection connection = transaction.Connection
            ?? throw new InvalidOperationException("The retirement transaction has no connection.");
        await using SqliteCommand update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            $"""
            UPDATE file_entries AS f SET {TombstoneAssignments}
            WHERE f.root_id = $root_id AND f.id IN (SELECT value FROM json_each($ids))
              AND f.is_deleted = 0 AND f.indexing_status <> 'excluded'
              AND NOT {SqliteExclusionPolicy.Matches("f.root_id", "f.path_key")};
            """;
        update.Parameters.AddWithValue("$deleted_at", UtcTimestamp.Format(deletedAt));
        update.Parameters.AddWithValue("$root_id", rootId);
        update.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
        if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != ids.Count)
        {
            throw new InvalidDataException("The verified retirement candidates changed.");
        }

        await BumpRootRevisionAsync(connection, transaction, rootId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> HasDescendantsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rootId,
        string pathKey,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            SELECT EXISTS (
                SELECT 1
                FROM file_entries
                WHERE root_id = $root_id
                  AND {SqliteExclusionPolicy.DescendantRange("path_key", "$path_key")}
                  AND is_deleted = 0
            );
            """;
        command.Parameters.AddWithValue("$root_id", rootId);
        command.Parameters.AddWithValue("$path_key", pathKey);
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture) != 0;
    }

    private static async Task<FileEntry> WriteObservationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rootId,
        FileEntry? existing,
        NormalizedObservation observation,
        bool excluded,
        CancellationToken cancellationToken)
    {
        if (existing is not null)
        {
            return await ApplyObservationAsync(connection, transaction, rootId, existing, observation, excluded, cancellationToken)
                .ConfigureAwait(false);
        }

        if (excluded)
        {
            throw new IndexEntryExcludedException();
        }

        long id = await InsertAsync(connection, transaction, rootId, observation, cancellationToken)
            .ConfigureAwait(false);
        await BumpRootRevisionAsync(connection, transaction, rootId, cancellationToken).ConfigureAwait(false);
        return await GetByIdAsync(connection, transaction, rootId, id, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The inserted file entry could not be read back.");
    }

    private static async Task<FileEntry> ApplyObservationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rootId,
        FileEntry existing,
        NormalizedObservation observation,
        bool excluded,
        CancellationToken cancellationToken)
    {
        bool changed = HasObservationChanged(existing, observation, excluded);
        bool seenChanged = UtcTimestamp.Format(existing.LastSeenAt) != observation.LastSeenAt
            || existing.LastSeenGeneration < observation.LastSeenGeneration;
        if (!changed && !seenChanged)
        {
            return existing;
        }

        await using SqliteCommand update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = changed
            ? """
              UPDATE file_entries
              SET relative_path = $relative_path, path_key = $path_key, parent_path_key = $parent_path_key,
                  name = $name, extension = $extension, entry_type = $entry_type, size_bytes = $size_bytes,
                  created_at_fs = $created_at_fs, modified_at_fs = $modified_at_fs, last_seen_at = $last_seen_at,
                  volume_file_identity = $volume_file_identity, ntfs_change_time_ticks = $ntfs_change_time_ticks,
                  last_seen_generation = MAX(last_seen_generation, $last_seen_generation),
                  revision = revision + 1, sha256 = NULL, last_indexed_at = NULL,
                  extraction_status = 'pending', indexing_status = $indexing_status, is_deleted = 0,
                  deleted_at = NULL, last_error = NULL
              WHERE root_id = $root_id AND id = $id;
              """
            : """
              UPDATE file_entries
              SET last_seen_at = $last_seen_at, last_seen_generation = MAX(last_seen_generation, $last_seen_generation)
              WHERE root_id = $root_id AND id = $id;
              """;
        AddObservationParameters(update, rootId, observation);
        update.Parameters.AddWithValue("$id", existing.Id);
        if (changed)
        {
            update.Parameters.AddWithValue("$indexing_status", excluded ? "excluded" : "pending");
        }

        await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        if (changed || seenChanged)
        {
            await BumpRootRevisionAsync(connection, transaction, rootId, cancellationToken).ConfigureAwait(false);
        }

        return await GetByIdAsync(connection, transaction, rootId, existing.Id, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("The updated file entry could not be read back.");
    }

    private static bool HasObservationChanged(FileEntry existing, NormalizedObservation observation, bool excluded) =>
        existing.IsDeleted
        || excluded != (existing.IndexingStatus == FileEntryIndexingStatus.Excluded)
        || !string.Equals(existing.RelativePath, observation.RelativePath, StringComparison.Ordinal)
        || existing.EntryType != observation.EntryType
        || existing.SizeBytes != observation.SizeBytes
        || UtcTimestamp.Format(existing.CreatedAtFs) != observation.CreatedAtFs
        || UtcTimestamp.Format(existing.ModifiedAtFs) != observation.ModifiedAtFs
        || existing.NtfsChangeTimeTicks != observation.NtfsChangeTimeTicks
        || !string.Equals(existing.VolumeFileIdentity, observation.VolumeFileIdentity, StringComparison.Ordinal);

    private static async Task<long> InsertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rootId,
        NormalizedObservation observation,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            """
            INSERT INTO file_entries (
                root_id, relative_path, path_key, parent_path_key, name, extension, entry_type, size_bytes,
                created_at_fs, modified_at_fs, last_seen_at, volume_file_identity, extraction_status,
                indexing_status, last_seen_generation, ntfs_change_time_ticks)
            VALUES (
                $root_id, $relative_path, $path_key, $parent_path_key, $name, $extension, $entry_type, $size_bytes,
                $created_at_fs, $modified_at_fs, $last_seen_at, $volume_file_identity, 'pending', 'pending',
                $last_seen_generation, $ntfs_change_time_ticks);
            SELECT last_insert_rowid();
            """;
        AddObservationParameters(insert, rootId, observation);
        return Convert.ToInt64(
            await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    internal static async Task<FileEntry?> GetByPathKeyAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long rootId,
        string pathKey,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {SelectColumns} FROM file_entries WHERE root_id = $root_id AND path_key = $path_key;";
        command.Parameters.AddWithValue("$root_id", rootId);
        command.Parameters.AddWithValue("$path_key", pathKey);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadEntry(reader) : null;
    }

    private static async Task<FileEntry?> GetByIdAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long rootId,
        long id,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {SelectColumns} FROM file_entries WHERE root_id = $root_id AND id = $id;";
        command.Parameters.AddWithValue("$root_id", rootId);
        command.Parameters.AddWithValue("$id", id);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadEntry(reader) : null;
    }

    private static async Task EnsureRootExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rootId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM index_roots WHERE id = $root_id;";
        command.Parameters.AddWithValue("$root_id", rootId);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            throw new KeyNotFoundException("The index root does not exist.");
        }
    }

    private static async Task<bool> IsScanContextCurrentAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        ScanObservationContext context,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            SELECT 1
            FROM index_roots AS root
            JOIN scan_runs AS scan ON scan.root_id = root.id
            WHERE {SqliteScanRunRepository.BoundRunningRun}
              AND root.enabled = 1 AND root.status = 'scanning' AND root.cache_state <> 'pending'
              AND root.policy_revision = scan.expected_policy_revision AND root.scan_generation = scan.generation;
            """;
        SqliteScanRunRepository.AddRunParameters(command, context.Run);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private static async Task<HashEligibility> ReadHashEligibilityAsync(
        SqliteConnection connection, SqliteTransaction transaction, ScanObservationContext context,
        long fileId, long expectedRevision, string expectedIdentity, CancellationToken cancellationToken)
    {
        if (!await IsScanContextCurrentAsync(connection, transaction, context, cancellationToken).ConfigureAwait(false))
        {
            return HashEligibility.ScanStale;
        }

        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            SELECT indexing_status = 'excluded' OR {SqliteExclusionPolicy.Matches("f.root_id", "f.path_key")}
            FROM file_entries AS f WHERE {CurrentHashCandidate};
            """;
        AddHashFileParameters(command, context, fileId, expectedRevision, expectedIdentity);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) switch
        {
            0L => HashEligibility.Eligible,
            1L => HashEligibility.Excluded,
            null => HashEligibility.FileStale,
            _ => throw new InvalidDataException("The hash eligibility value is invalid."),
        };
    }

    private static void AddHashFileParameters(
        SqliteCommand command, ScanObservationContext context, long fileId, long expectedRevision, string expectedIdentity)
    {
        command.Parameters.AddWithValue("$root_id", context.Run.RootId);
        command.Parameters.AddWithValue("$generation", context.Run.Generation);
        command.Parameters.AddWithValue("$id", fileId);
        command.Parameters.AddWithValue("$revision", expectedRevision);
        command.Parameters.AddWithValue("$identity", expectedIdentity);
    }

    private static bool IsContextReadError(Exception error) =>
        error is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException or FormatException;

    private static async Task BumpRootRevisionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rootId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE index_roots SET index_revision = index_revision + 1 WHERE id = $root_id;";
        command.Parameters.AddWithValue("$root_id", rootId);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("The index root disappeared during a file-entry transaction.");
        }
    }

    private static NormalizedObservation NormalizeObservation(FileEntryObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (!Enum.IsDefined(observation.EntryType))
        {
            throw new ArgumentOutOfRangeException(nameof(observation), "The entry type is invalid.");
        }

        if (observation.SizeBytes < 0 || (observation.EntryType == IndexEntryType.Directory && observation.SizeBytes != 0))
        {
            throw new ArgumentOutOfRangeException(nameof(observation), "A file size must be non-negative and a directory size must be zero.");
        }

        if (observation.LastSeenGeneration < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(observation), "A scan generation cannot be negative.");
        }

        if (observation.NtfsChangeTimeTicks is { } changeTime && (changeTime < 0 || observation.EntryType != IndexEntryType.File))
        {
            throw new ArgumentException("Only a file can have a nonnegative NTFS change-time marker.", nameof(observation));
        }

        if (observation.VolumeFileIdentity is { } identity)
        {
            ValidateText(identity, nameof(observation.VolumeFileIdentity), 1024);
        }

        string relativePath = IndexEntryPath.Normalize(observation.RelativePath);
        int separator = relativePath.LastIndexOf('\\');
        string name = relativePath[(separator + 1)..];
        string parentPathKey = separator < 0
            ? string.Empty
            : IndexEntryPath.NormalizeKey(relativePath[..separator]);
        string extension = observation.EntryType == IndexEntryType.File
            ? Path.GetExtension(name).ToLowerInvariant()
            : string.Empty;

        return new(
            relativePath,
            IndexEntryPath.NormalizeKey(relativePath),
            parentPathKey,
            name,
            extension,
            observation.EntryType,
            observation.SizeBytes,
            UtcTimestamp.Format(observation.CreatedAtFs),
            UtcTimestamp.Format(observation.ModifiedAtFs),
            UtcTimestamp.Format(observation.LastSeenAt),
            observation.VolumeFileIdentity,
            observation.LastSeenGeneration,
            observation.NtfsChangeTimeTicks);
    }

    private static void AddObservationParameters(
        SqliteCommand command,
        long rootId,
        NormalizedObservation observation)
    {
        command.Parameters.AddWithValue("$root_id", rootId);
        command.Parameters.AddWithValue("$relative_path", observation.RelativePath);
        command.Parameters.AddWithValue("$path_key", observation.PathKey);
        command.Parameters.AddWithValue("$parent_path_key", observation.ParentPathKey);
        command.Parameters.AddWithValue("$name", observation.Name);
        command.Parameters.AddWithValue("$extension", observation.Extension);
        command.Parameters.AddWithValue("$entry_type", ToDatabaseEntryType(observation.EntryType));
        command.Parameters.AddWithValue("$size_bytes", observation.SizeBytes);
        command.Parameters.AddWithValue("$created_at_fs", observation.CreatedAtFs);
        command.Parameters.AddWithValue("$modified_at_fs", observation.ModifiedAtFs);
        command.Parameters.AddWithValue("$last_seen_at", observation.LastSeenAt);
        command.Parameters.AddWithValue(
            "$volume_file_identity",
            (object?)observation.VolumeFileIdentity ?? DBNull.Value);
        command.Parameters.AddWithValue("$last_seen_generation", observation.LastSeenGeneration);
        command.Parameters.AddWithValue("$ntfs_change_time_ticks", (object?)observation.NtfsChangeTimeTicks ?? DBNull.Value);
    }

    private static FileEntry ReadEntry(SqliteDataReader reader)
    {
        return new(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            ParseEntryType(reader.GetString(7)),
            reader.GetInt64(8),
            UtcTimestamp.Parse(reader.GetString(9)),
            UtcTimestamp.Parse(reader.GetString(10)),
            UtcTimestamp.Parse(reader.GetString(11)),
            reader.IsDBNull(12) ? null : UtcTimestamp.Parse(reader.GetString(12)),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            Enum.Parse<FileEntryExtractionStatus>(reader.GetString(14), ignoreCase: true),
            Enum.Parse<FileEntryIndexingStatus>(reader.GetString(15), ignoreCase: true),
            reader.GetInt32(16) != 0,
            reader.IsDBNull(17) ? null : UtcTimestamp.Parse(reader.GetString(17)),
            reader.IsDBNull(18) ? null : reader.GetString(18),
            reader.GetInt64(19),
            reader.GetInt64(20),
            reader.IsDBNull(21) ? null : reader.GetInt64(21));
    }

    internal static IndexEntryType ParseEntryType(string value)
    {
        return value switch
        {
            "file" => IndexEntryType.File,
            "directory" => IndexEntryType.Directory,
            _ => throw new InvalidOperationException("The database contains an unknown file-entry type."),
        };
    }

    private static string ToDatabaseEntryType(IndexEntryType value)
    {
        return value switch
        {
            IndexEntryType.File => "file",
            IndexEntryType.Directory => "directory",
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };
    }

    private static void ValidateId(long id, string parameterName)
    {
        if (id <= 0)
        {
            throw new ArgumentOutOfRangeException(parameterName, "An ID must be positive.");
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
    }

    private sealed record NormalizedObservation(
        string RelativePath,
        string PathKey,
        string ParentPathKey,
        string Name,
        string Extension,
        IndexEntryType EntryType,
        long SizeBytes,
        string CreatedAtFs,
        string ModifiedAtFs,
        string LastSeenAt,
        string? VolumeFileIdentity,
        long LastSeenGeneration,
        long? NtfsChangeTimeTicks);
}
