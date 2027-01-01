using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace LocalFileIntelligence.Storage;

internal static class SqliteSearchSnapshot
{
    internal static async Task<T> ReadAsync<T>(SqliteConnectionFactory factory,
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> read, CancellationToken token)
    {
        try
        {
            await using var lease = await factory.OpenShortReaderAsync(token).ConfigureAwait(false);
            SqliteConnection connection = lease.Connection;
            sqlite3 handle = connection.Handle ?? throw new InvalidOperationException("The search reader is not open.");
            await using var transaction = connection.BeginTransaction(deferred: true);
            using var interrupt = token.UnsafeRegister(static (db, _) => raw.sqlite3_interrupt((sqlite3)db!), handle);
            // An interrupt just before a statement starts has no effect; the VM progress check covers that race.
            raw.sqlite3_progress_handler(handle, 1024, static state => state is CancellationToken ct && ct.IsCancellationRequested ? 1 : 0,
                token);
            try
            {
                token.ThrowIfCancellationRequested();
                return await read(connection, transaction, token).ConfigureAwait(false);
            }
            finally
            {
                raw.sqlite3_progress_handler(handle, 0, null, null);
            }
        }
        catch (SqliteException error) when (error.SqliteErrorCode == raw.SQLITE_INTERRUPT && token.IsCancellationRequested)
        {
            throw new OperationCanceledException("The search was cancelled.", error, token);
        }
    }

    internal static bool IsBusy(SqliteException error) => (error.SqliteErrorCode & 0xFF) is 5 or 6 or 15;
}
