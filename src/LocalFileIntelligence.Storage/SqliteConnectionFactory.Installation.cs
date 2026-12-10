using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Persistence;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace LocalFileIntelligence.Storage;

public sealed partial class SqliteConnectionFactory
{
    private const int SqliteReadOnlyCantInit = raw.SQLITE_READONLY | (5 << 8);

    [SupportedOSPlatform("windows")]
    internal async Task<IReadOnlyList<IndexRoot>> ReadInstallationRootsAsync(CancellationToken cancellationToken)
    {
        try
        {
            _storageGuard.ValidateBeforeOpen(cancellationToken);
            if (!_storageGuard.HasPinnedDatabase)
            {
                return [];
            }

            try
            {
                return await ReadRootSnapshotAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException error) when (IsReadOnlyRecovery(error))
            {
                await RecoverExistingAsync(cancellationToken).ConfigureAwait(false);
                return await ReadRootSnapshotAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (InstalledStorageGuardException error)
        {
            throw new WorkerStorageOpenException(error.Failure, error);
        }
        catch (SqliteException error) when (IsReadOnlyRecovery(error))
        {
            throw new WorkerStorageOpenException(WorkerStorageFailure.RecoveryRequired, error);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or FormatException or InvalidCastException
            or OverflowException || error is SqliteException
            {
                SqliteErrorCode: raw.SQLITE_CORRUPT or raw.SQLITE_NOTADB
                or raw.SQLITE_SCHEMA or raw.SQLITE_ERROR
            })
        {
            throw new WorkerStorageOpenException(WorkerStorageFailure.SchemaIncompatible, error);
        }
        catch (Exception error) when (error is UnauthorizedAccessException
            || error is SqliteException { SqliteErrorCode: raw.SQLITE_PERM or raw.SQLITE_AUTH or raw.SQLITE_READONLY })
        {
            throw new WorkerStorageOpenException(WorkerStorageFailure.AccessDenied, error);
        }
        catch (Exception error) when (error is IOException or SqliteException)
        {
            throw new WorkerStorageOpenException(WorkerStorageFailure.DirectoryUnavailable, error);
        }
    }

    private async Task<IReadOnlyList<IndexRoot>> ReadRootSnapshotAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<IndexRoot> roots;
        await using (SqliteConnection connection = CreateInstallationConnection(SqliteOpenMode.ReadOnly))
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction read = connection.BeginTransaction(deferred: true);
            int version = await SqliteMigrationRunner.ReadCompatibleInstalledVersionAsync(connection, read, cancellationToken)
                .ConfigureAwait(false);
            await using SqliteCommand journal = connection.CreateCommand();
            journal.Transaction = read;
            journal.CommandText = "PRAGMA journal_mode;";
            string? mode = await journal.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            if (mode is null || (version > 0 && !string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(mode, "delete", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException("The existing index is not in the expected journal mode.");
            }

            roots = version > 0
                ? await SqliteIndexRootRepository.ReadRootsAsync(connection, read, cancellationToken,
                    hasCacheState: version >= SqliteMigrationRunner.RootCacheFenceVersion).ConfigureAwait(false)
                : [];
        }

        _storageGuard.ValidateBeforeOpen(cancellationToken);
        return roots;
    }

    private async Task RecoverExistingAsync(CancellationToken cancellationToken)
    {
        _storageGuard.ValidateBeforeOpen(cancellationToken);
        try
        {
            await using SqliteConnection existing = CreateInstallationConnection(SqliteOpenMode.ReadWrite);
            await existing.OpenAsync(cancellationToken).ConfigureAwait(false);
            // A schema read allows SQLite to perform its own pager recovery; no application writes.
            _ = await ExecuteScalarAsync<long>(existing, "SELECT count(*) FROM sqlite_schema;", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SqliteException error) when (IsReadOnlyRecovery(error)
            || error.SqliteErrorCode is raw.SQLITE_BUSY or raw.SQLITE_LOCKED
            || error.SqliteExtendedErrorCode is raw.SQLITE_IOERR_TRUNCATE or raw.SQLITE_IOERR_DELETE)
        {
            throw new WorkerStorageOpenException(WorkerStorageFailure.RecoveryRequired, error);
        }

        _storageGuard.ValidateBeforeOpen(cancellationToken);
    }

    private SqliteConnection CreateInstallationConnection(SqliteOpenMode mode) => new(new SqliteConnectionStringBuilder
    {
        DataSource = _databasePath,
        Mode = mode,
        DefaultTimeout = HealthBusyTimeoutMilliseconds / 1000,
        Pooling = false,
    }.ToString());

    private static bool IsReadOnlyRecovery(SqliteException error) =>
        error.SqliteExtendedErrorCode is raw.SQLITE_READONLY_ROLLBACK or raw.SQLITE_READONLY_RECOVERY or SqliteReadOnlyCantInit;
}
