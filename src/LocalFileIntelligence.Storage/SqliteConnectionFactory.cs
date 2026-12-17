using System.ComponentModel;
using System.Runtime.Versioning;
using LocalFileIntelligence.Core.Configuration;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

public sealed partial class SqliteConnectionFactory : IDisposable
{
    internal const int BusyTimeoutMilliseconds = 5000;
    private const int HealthBusyTimeoutMilliseconds = 1000;
    private const int WalReopenMaxRetries = 60;
    private const int WalReopenRetryDelayMilliseconds = 50;
    private static readonly TimeSpan WorkerLeaseWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WorkerLeaseRetryDelay = TimeSpan.FromMilliseconds(100);
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly string _readOnlyConnectionString;
    private readonly string _shortReaderConnectionString;
    private readonly SemaphoreSlim _writerGate = new(1, 1);
    private readonly SemaphoreSlim _readerGate;
    private readonly SemaphoreSlim _connectionLifecycleGate = new(1, 1);
    private readonly SqliteStorageGuard _storageGuard;
    private readonly int _maxReaders;
    private int _disposed;

    private SqliteConnectionFactory(string databasePath, int maxReaders, SqliteStorageGuard storageGuard)
    {
        _databasePath = databasePath;
        _storageGuard = storageGuard;
        _maxReaders = maxReaders;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = BusyTimeoutMilliseconds / 1000,
            Pooling = false,
        }.ToString();
        _readOnlyConnectionString = ReaderConnectionString(BusyTimeoutMilliseconds);
        _shortReaderConnectionString = ReaderConnectionString(HealthBusyTimeoutMilliseconds);
        _readerGate = new SemaphoreSlim(maxReaders, maxReaders);

        string ReaderConnectionString(int busyTimeoutMilliseconds) => new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            DefaultTimeout = busyTimeoutMilliseconds / 1000,
            Pooling = false,
        }.ToString();
    }

    internal string DatabasePath => _databasePath;

    public static async Task<SqliteConnectionFactory> CreateAsync(
        string dataDirectory,
        int maxReaders = 4,
        CancellationToken cancellationToken = default)
    {
        SqliteConnectionFactory factory = CreateUnopened(dataDirectory, maxReaders, forWorker: false, cancellationToken);
        try
        {
            await factory.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return factory;
        }
        catch
        {
            factory.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    public static Task<WorkerStorageOwner> CreateForWorkerAsync(
        string dataDirectory, CancellationToken cancellationToken = default) =>
        CreateForWorkerAsync(dataDirectory, TimeProvider.System, cancellationToken);

    [SupportedOSPlatform("windows")]
    internal static Task<WorkerStorageOwner> CreateForWorkerAsync(
        string dataDirectory, TimeProvider clock, CancellationToken cancellationToken) =>
        OpenWorkerStorageAsync(dataDirectory, installed: null, initialize: true, clock, cancellationToken);

    [SupportedOSPlatform("windows")]
    internal static Task<WorkerStorageOwner> CreateForInstalledWorkerAsync(
        string dataDirectory, InstalledStorageOwner installed, CancellationToken cancellationToken) =>
        OpenWorkerStorageAsync(dataDirectory, installed, initialize: true, TimeProvider.System, cancellationToken);

    [SupportedOSPlatform("windows")]
    internal static Task<WorkerStorageOwner> OpenInstallationStorageAsync(
        string dataDirectory, InstalledStorageOwner installed, CancellationToken cancellationToken) =>
        OpenWorkerStorageAsync(dataDirectory, installed, initialize: false, TimeProvider.System, cancellationToken);

    [SupportedOSPlatform("windows")]
    private static async Task<WorkerStorageOwner> OpenWorkerStorageAsync(
        string dataDirectory, InstalledStorageOwner? installed, bool initialize, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        SqliteConnectionFactory? factory = null;
        FileStream? workerLock = null;
        bool transferred = false;
        try
        {
            factory = CreateUnopened(dataDirectory, maxReaders: 4, forWorker: true, cancellationToken, installed);
            string volumePath = factory._storageGuard.GetCanonicalVolumePath();
            workerLock = await AcquireWorkerLockAsync(volumePath, installed?.Sid, clock, cancellationToken)
                .ConfigureAwait(false);
            factory._storageGuard.ValidateInstalledDiagnosticSlots(cancellationToken);
            if (initialize)
            {
                await factory.InitializeAsync(cancellationToken).ConfigureAwait(false);
            }

            WorkerStorageOwner owner = new(factory, volumePath, workerLock, installed?.Sid);
            transferred = true;
            return owner;
        }
        catch (InstalledStorageGuardException error)
        {
            throw new WorkerStorageOpenException(error.Failure, error);
        }
        catch (Exception error) when (error is ArgumentException or FormatException or NotSupportedException)
        {
            throw new WorkerStorageOpenException(WorkerStorageFailure.InvalidDirectory, error);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
        {
            throw new WorkerStorageOpenException(WorkerStorageFailure.DirectoryUnavailable, error);
        }
        finally
        {
            if (!transferred)
            {
                factory?.Dispose();
                workerLock?.Dispose();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<FileStream> AcquireWorkerLockAsync(
        string volumePath, string? installedSid, TimeProvider clock, CancellationToken cancellationToken)
    {
        long start = clock.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return SqliteStorageGuard.OpenWorkerLock(volumePath, installedSid);
            }
            catch (Win32Exception error) when (error.NativeErrorCode == 32)
            {
                TimeSpan remaining = WorkerLeaseWait - clock.GetElapsedTime(start);
                if (remaining <= TimeSpan.Zero)
                {
                    throw new WorkerStorageOpenException(WorkerStorageFailure.LeaseBusy, error);
                }

                await Task.Delay(remaining < WorkerLeaseRetryDelay ? remaining : WorkerLeaseRetryDelay,
                    clock, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not InstalledStorageGuardException
                && error is Win32Exception or IOException or UnauthorizedAccessException)
            {
                throw new WorkerStorageOpenException(WorkerStorageFailure.LeaseUnavailable, error);
            }
        }
    }

    private static SqliteConnectionFactory CreateUnopened(
        string dataDirectory, int maxReaders, bool forWorker, CancellationToken cancellationToken,
        InstalledStorageOwner? installed = null)
    {
        if (maxReaders < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxReaders), "At least one reader is required.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        string fullPath = ValidateDataDirectory(dataDirectory, forWorker, installed);
        if (installed is null)
        {
            Directory.CreateDirectory(fullPath);
            ValidatePathComponents(fullPath);
        }

        string databasePath = Path.Combine(fullPath, "index.db");
        return new SqliteConnectionFactory(databasePath, maxReaders,
            SqliteStorageGuard.Create(fullPath, databasePath, installed?.Sid, cancellationToken));
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                _storageGuard.ValidateBeforeOpen(cancellationToken);
                await using (SqliteConnection connection = new(_connectionString))
                {
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    _storageGuard.PinDatabaseFile();
                    await ConfigureConnectionAsync(connection, setWal: true, readOnly: false, BusyTimeoutMilliseconds, cancellationToken)
                        .ConfigureAwait(false);
                }

                _storageGuard.ValidateAfterOpen(cancellationToken);
                return;
            }
            catch (SqliteException exception) when (
                OperatingSystem.IsWindows()
                && exception.SqliteExtendedErrorCode == SQLitePCL.raw.SQLITE_IOERR_TRUNCATE
                && attempt < WalReopenMaxRetries)
            {
                // Windows can retain a crashed process's SHM mapping after its exit is signaled.
                await Task.Delay(WalReopenRetryDelayMilliseconds, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<SqliteConnectionLease> OpenWriterAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await OpenConnectionAsync(_connectionString, _writerGate, readOnly: false, BusyTimeoutMilliseconds, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<SqliteConnectionLease> OpenReaderAsync(CancellationToken cancellationToken = default) =>
        OpenReaderAsync(_readOnlyConnectionString, BusyTimeoutMilliseconds, cancellationToken);

    internal async Task<SqliteConnectionLease> OpenHealthReaderAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await OpenShortReaderAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ConnectionSettingsException error)
        {
            throw new InvalidDataException("Could not verify the SQLite health reader settings.", error);
        }
    }

    internal Task<SqliteConnectionLease> OpenShortReaderAsync(CancellationToken cancellationToken) =>
        OpenReaderAsync(_shortReaderConnectionString, HealthBusyTimeoutMilliseconds, cancellationToken);

    private async Task<SqliteConnectionLease> OpenReaderAsync(
        string connectionString, int busyTimeoutMilliseconds, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _readerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await OpenConnectionAsync(connectionString, _readerGate, readOnly: true, busyTimeoutMilliseconds, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<SqliteConnectionLease> OpenConnectionAsync(
        string connectionString,
        SemaphoreSlim gate,
        bool readOnly,
        int busyTimeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        SqliteConnection? connection = null;
        bool lifecycleHeld = false;
        try
        {
            // The last connection can delete WAL sidecars during close, racing guard validation.
            await _connectionLifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            lifecycleHeld = true;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _storageGuard.ValidateBeforeOpen(cancellationToken);
            connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ConfigureConnectionAsync(connection, setWal: false, readOnly, busyTimeoutMilliseconds, cancellationToken)
                .ConfigureAwait(false);
            _storageGuard.ValidateAfterOpen(cancellationToken);
            return new SqliteConnectionLease(connection, gate, _connectionLifecycleGate);
        }
        catch
        {
            try
            {
                if (connection is not null)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                gate.Release();
            }

            throw;
        }
        finally
        {
            if (lifecycleHeld)
            {
                _connectionLifecycleGate.Release();
            }
        }
    }

    private static async Task ConfigureConnectionAsync(
        SqliteConnection connection,
        bool setWal,
        bool readOnly,
        int busyTimeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        if (setWal)
        {
            string journalMode = await ExecuteScalarAsync<string>(connection, "PRAGMA journal_mode=WAL;", cancellationToken)
                .ConfigureAwait(false);
            if (!string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("SQLite did not enable WAL journal mode.");
            }
        }

        await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys=ON;", cancellationToken).ConfigureAwait(false);
        await ExecuteNonQueryAsync(connection, $"PRAGMA busy_timeout={busyTimeoutMilliseconds};", cancellationToken)
            .ConfigureAwait(false);
        await ExecuteNonQueryAsync(connection, "PRAGMA synchronous=FULL;", cancellationToken).ConfigureAwait(false);
        if (readOnly)
        {
            await ExecuteNonQueryAsync(connection, "PRAGMA query_only=ON;", cancellationToken).ConfigureAwait(false);
        }

        string actualJournalMode = await ExecuteScalarAsync<string>(connection, "PRAGMA journal_mode;", cancellationToken)
            .ConfigureAwait(false);
        long foreignKeys = await ExecuteScalarAsync<long>(connection, "PRAGMA foreign_keys;", cancellationToken)
            .ConfigureAwait(false);
        long busyTimeout = await ExecuteScalarAsync<long>(connection, "PRAGMA busy_timeout;", cancellationToken)
            .ConfigureAwait(false);
        long synchronous = await ExecuteScalarAsync<long>(connection, "PRAGMA synchronous;", cancellationToken)
            .ConfigureAwait(false);
        long queryOnly = await ExecuteScalarAsync<long>(connection, "PRAGMA query_only;", cancellationToken)
            .ConfigureAwait(false);

        if (!string.Equals(actualJournalMode, "wal", StringComparison.OrdinalIgnoreCase)
            || foreignKeys != 1
            || busyTimeout != busyTimeoutMilliseconds
            || synchronous != 2
            || queryOnly != (readOnly ? 1 : 0))
        {
            throw new ConnectionSettingsException("SQLite connection settings did not match the required configuration.");
        }
    }

    private static async Task<T> ExecuteScalarAsync<T>(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is T setting ? setting
            : throw new ConnectionSettingsException("SQLite returned an invalid value for a required connection setting.");
    }

    internal sealed class ConnectionSettingsException(string message) : InvalidOperationException(message);

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string ValidateDataDirectory(string dataDirectory, bool forWorker, InstalledStorageOwner? installed)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || !Path.IsPathFullyQualified(dataDirectory))
        {
            throw new ArgumentException("An absolute local data directory must be supplied.", nameof(dataDirectory));
        }

        string fullPath = Path.GetFullPath(forWorker ? SelectedFolderPath.Normalize(dataDirectory) : dataDirectory);
        string? pathRoot = Path.GetPathRoot(fullPath);
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string currentDirectory = Path.GetFullPath(Environment.CurrentDirectory);
        string relativeToCurrentDirectory = Path.GetRelativePath(currentDirectory, fullPath);
        bool isUnderCurrentDirectory = relativeToCurrentDirectory == "."
            || (!Path.IsPathRooted(relativeToCurrentDirectory)
                && relativeToCurrentDirectory != ".."
                && !relativeToCurrentDirectory.StartsWith($"..{Path.DirectorySeparatorChar}", pathComparison));
        if (isUnderCurrentDirectory && forWorker)
        {
            throw new WorkerStorageOpenException(WorkerStorageFailure.WorkingDirectory);
        }

        if (pathRoot is null
            || string.Equals(
                Path.TrimEndingDirectorySeparator(fullPath),
                Path.TrimEndingDirectorySeparator(pathRoot),
                pathComparison)
            || isUnderCurrentDirectory
            || fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            || fullPath.StartsWith("//", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The data directory must be a dedicated, non-root local path outside the working directory tree.",
                nameof(dataDirectory));
        }

        if (OperatingSystem.IsWindows())
        {
            DriveInfo drive = new(pathRoot);
            if (drive.DriveType == DriveType.Network
                || (installed is not null && (drive.DriveType != DriveType.Fixed
                    || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)
                    || fullPath.Count(static character => character == '\\') > 256)))
            {
                throw new ArgumentException("The data directory must be on a supported local drive.", nameof(dataDirectory));
            }
        }

        ValidateStorageLocation(fullPath, installed?.LocalAppData);
        if (installed is null)
        {
            ValidatePathComponents(fullPath);
        }

        return fullPath;
    }

    private static void ValidateStorageLocation(string fullPath, string? installedLocalAppData)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string localApplicationData = installedLocalAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localApplicationData)
            || (installedLocalAppData is not null && !Path.IsPathFullyQualified(localApplicationData))
            || !IsStrictlyWithin(fullPath, Path.GetFullPath(localApplicationData)))
        {
            throw new ArgumentException(
                "The data directory must be below the current owner's local application-data directory.",
                nameof(fullPath));
        }

        string?[] knownSyncRoots =
        [
            Environment.GetEnvironmentVariable("OneDrive"),
            Environment.GetEnvironmentVariable("OneDriveCommercial"),
            Environment.GetEnvironmentVariable("OneDriveConsumer"),
            Environment.GetEnvironmentVariable("Dropbox"),
            Environment.GetEnvironmentVariable("GoogleDrive"),
        ];
        foreach (string? syncRoot in knownSyncRoots)
        {
            if (!string.IsNullOrWhiteSpace(syncRoot)
                && IsWithin(fullPath, Path.GetFullPath(syncRoot)))
            {
                throw new ArgumentException(
                    "The data directory must not be under a known synchronized-storage location.",
                    nameof(fullPath));
            }
        }
    }

    private static bool IsStrictlyWithin(string path, string parent)
    {
        return !string.Equals(
                Path.TrimEndingDirectorySeparator(path),
                Path.TrimEndingDirectorySeparator(parent),
                StringComparison.OrdinalIgnoreCase)
            && IsWithin(path, parent);
    }

    private static bool IsWithin(string path, string parent)
    {
        string relativePath = Path.GetRelativePath(parent, path);
        return !Path.IsPathRooted(relativePath)
            && relativePath != ".."
            && !relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static void ValidatePathComponents(string fullPath)
    {
        string? pathRoot = Path.GetPathRoot(fullPath);
        if (pathRoot is null)
        {
            throw new ArgumentException("The data directory must be fully qualified.", nameof(fullPath));
        }

        string currentPath = pathRoot;
        foreach (string component in fullPath[pathRoot.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            currentPath = Path.Combine(currentPath, component);
            if (HasReparsePoint(currentPath))
            {
                throw new ArgumentException("The data directory must not contain reparse points.", nameof(fullPath));
            }
        }
    }

    private static bool HasReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_writerGate.CurrentCount != 1 || _readerGate.CurrentCount != _maxReaders)
        {
            Volatile.Write(ref _disposed, 0);
            throw new InvalidOperationException("Dispose the SQLite connection factory after all leases are released.");
        }

        _storageGuard.Dispose();
    }
}
