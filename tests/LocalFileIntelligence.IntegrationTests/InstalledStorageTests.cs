using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using LocalFileIntelligence.Application.Enrollment;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class InstalledStorageTests
{
    [WindowsFact]
    public async Task MissingInstalledDirectoryIsNotProvisioned()
    {
        using InstalledStorageFixture fixture = new();
        string missing = Path.Combine(fixture.Profile, "missing");

        WorkerStorageOpenException error = await Assert.ThrowsAsync<WorkerStorageOpenException>(() =>
            SqliteConnectionFactory.CreateForInstalledWorkerAsync(missing, fixture.Owner, CancellationToken.None));

        Assert.Equal(WorkerStorageFailure.DirectoryUnavailable, error.Failure);
        Assert.False(Directory.Exists(missing));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptySelectionDoesNotInitializeIndexAndAllowsNormalStartup(bool existingEmptyDatabase)
    {
        using InstalledStorageFixture fixture = new();
        string database = fixture.InData("index.db");
        if (existingEmptyDatabase)
        {
            await fixture.WriteReservedFileAsync("index.db", string.Empty);
        }

        Assert.Empty(await fixture.ReadSelectionAsync());
        Assert.Equal(existingEmptyDatabase, File.Exists(database));
        if (existingEmptyDatabase)
        {
            Assert.Equal(0, new FileInfo(database).Length);
        }

        Assert.True(File.Exists(fixture.InData("index.db.worker.lock")));
        using WorkerStorageOwner worker = await fixture.OpenWorkerAsync();
        await SqliteMigrationRunner.ApplyAsync(worker.Factory);
        Assert.Empty(await new SqliteIndexRootRepository(worker.Factory).ListAsync());
    }

    [WindowsTheory]
    [InlineData("owner", WorkerStorageFailure.UnsafeAcl)]
    [InlineData("not-inheritable", WorkerStorageFailure.UnsafeAcl)]
    [InlineData("inherit-deny", WorkerStorageFailure.UnsafeAcl)]
    [InlineData("write-denied", WorkerStorageFailure.AccessDenied)]
    public async Task InstalledDirectoryRequiresExpectedOwnerAndUsablePrivateInheritance(
        string scenario, WorkerStorageFailure expected)
    {
        using InstalledStorageFixture fixture = new();
        InstalledStorageOwner owner = fixture.Owner;
        switch (scenario)
        {
            case "owner":
                owner = owner with { Sid = ServiceTokenFactsFixture.OwnerSid };
                break;
            case "not-inheritable":
                fixture.SetPrivateDirectoryAcl(InheritanceFlags.None);
                break;
            case "inherit-deny":
                fixture.AddDirectoryRule(new(fixture.User, FileSystemRights.WriteData, InheritanceFlags.ObjectInherit,
                    PropagationFlags.InheritOnly, AccessControlType.Deny));
                break;
            case "write-denied":
                fixture.AddDirectoryRule(new(fixture.User, FileSystemRights.CreateFiles, AccessControlType.Deny));
                break;
        }

        WorkerStorageOpenException error = await Assert.ThrowsAsync<WorkerStorageOpenException>(() =>
            SqliteConnectionFactory.OpenInstallationStorageAsync(fixture.Data, owner, CancellationToken.None));

        Assert.Equal(expected, error.Failure);
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Data));
    }

    [WindowsFact]
    public void NullInstalledDaclIsNotPrivate()
    {
        using InstalledStorageFixture fixture = new();
        RawSecurityDescriptor descriptor = new(ControlFlags.DiscretionaryAclPresent, fixture.User, null, null, null);

        InstalledStorageGuardException error = Assert.Throws<InstalledStorageGuardException>(() =>
            SqliteStorageGuard.VerifyInstalledAccess(descriptor, fixture.User.Value, isDirectory: true));

        Assert.Equal(WorkerStorageFailure.UnsafeAcl, error.Failure);
    }

    [WindowsFact]
    public async Task InstalledDirectoryCannotInheritAccessForUnrelatedAccounts()
    {
        using InstalledStorageFixture fixture = new();
        DirectoryInfo parent = new(fixture.Profile);
        DirectorySecurity parentAcl = parent.GetAccessControl(AccessControlSections.Access);
        parentAcl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        parent.SetAccessControl(parentAcl);
        DirectoryInfo child = Directory.CreateDirectory(Path.Combine(fixture.Profile, "inherited"));
        DirectorySecurity owner = new();
        owner.SetOwner(fixture.User);
        child.SetAccessControl(owner);

        WorkerStorageOpenException error = await Assert.ThrowsAsync<WorkerStorageOpenException>(() =>
            SqliteConnectionFactory.OpenInstallationStorageAsync(child.FullName, fixture.Owner, CancellationToken.None));

        Assert.Equal(WorkerStorageFailure.UnsafeAcl, error.Failure);
        Assert.Empty(Directory.GetFileSystemEntries(child.FullName));
    }

    [WindowsTheory]
    [InlineData("index.db")]
    [InlineData("index.db.worker.lock")]
    [InlineData("worker-diagnostics-3.jsonl")]
    [InlineData("index.db-wal")]
    public async Task InstalledStorageRejectsBroadGrantsOnReservedFiles(string name)
    {
        using InstalledStorageFixture fixture = new();
        await fixture.WriteReservedFileAsync(name, "synthetic");
        FileInfo file = new(fixture.InData(name));
        FileSecurity access = file.GetAccessControl(AccessControlSections.Access);
        access.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(access);

        WorkerStorageOpenException error = await Assert.ThrowsAsync<WorkerStorageOpenException>(() => fixture.ReadSelectionAsync());

        Assert.Equal(WorkerStorageFailure.UnsafeAcl, error.Failure);
        Assert.Equal("synthetic", await File.ReadAllTextAsync(file.FullName));
    }

    [WindowsTheory]
    [InlineData("index.db-wal")]
    [InlineData("index.db-shm")]
    [InlineData("index.db-journal")]
    public async Task OrphanSidecarDoesNotBecomeAnEmptyIndex(string sidecar)
    {
        using InstalledStorageFixture fixture = new();
        await fixture.WriteReservedFileAsync(sidecar, "synthetic orphan");

        WorkerStorageOpenException error = await Assert.ThrowsAsync<WorkerStorageOpenException>(() => fixture.ReadSelectionAsync());

        Assert.Equal(WorkerStorageFailure.SchemaIncompatible, error.Failure);
        Assert.False(File.Exists(fixture.InData("index.db")));
        Assert.Equal("synthetic orphan", await File.ReadAllTextAsync(fixture.InData(sidecar)));
    }

    [WindowsTheory]
    [InlineData("future", "UPDATE schema_migrations SET version = 999 WHERE version = 1;")]
    [InlineData("checksum", "UPDATE schema_migrations SET sha256 = printf('%064d', 0) WHERE version = 1;")]
    [InlineData("gap", "DELETE FROM schema_migrations WHERE version = 1;")]
    [InlineData("missing roots", "DROP TABLE index_roots;")]
    public async Task IncompatibleLedgerOrRootSchemaDoesNotPass(string scenario, string sql)
    {
        using InstalledStorageFixture fixture = new();
        using (WorkerStorageOwner worker = await fixture.OpenWorkerAsync())
        {
            await SqliteMigrationRunner.ApplyAsync(worker.Factory);
            await using SqliteConnectionLease writer = await worker.Factory.OpenWriterAsync();
            await ExecuteAsync(writer.Connection, sql);
        }

        WorkerStorageOpenException error = await Assert.ThrowsAsync<WorkerStorageOpenException>(() => fixture.ReadSelectionAsync());

        Assert.True(error.Failure == WorkerStorageFailure.SchemaIncompatible, scenario);
        Assert.Empty(Directory.GetFiles(fixture.Data, "*.bak"));
    }

    [WindowsFact]
    public async Task OlderLedgerPrefixReadsRegisteredRootsWithoutMigratingOrCheckingUnrelatedContent()
    {
        using InstalledStorageFixture fixture = new();
        using IVerifiedRootDirectory directory = new WindowsRootDirectoryVerifier().Open(fixture.CreateFolder("selected"), default);
        using (WorkerStorageOwner worker = await fixture.OpenWorkerAsync())
        {
            await SqliteMigrationRunner.ApplyAsync(worker.Factory,
                [await SqliteMigrationRunnerTests.LoadEmbeddedMigrationAsync(1, "initial_schema")]);
            await using SqliteConnectionLease writer = await worker.Factory.OpenWriterAsync();
            await using SqliteCommand register = writer.Connection.CreateCommand();
            register.CommandText =
                """
                INSERT INTO index_roots (path, path_key, display_name, status, volume_identity,
                    directory_identity, scan_generation, created_at, updated_at)
                VALUES ($path, $key, 'selected', 'paused', $volume, $directory, 7, $now, $now);
                """;
            register.Parameters.AddWithValue("$path", directory.Path);
            register.Parameters.AddWithValue("$key", SelectedFolderPath.NormalizeKey(directory.Path));
            register.Parameters.AddWithValue("$volume", directory.VolumeIdentity);
            register.Parameters.AddWithValue("$directory", directory.DirectoryIdentity);
            register.Parameters.AddWithValue("$now", UtcTimestamp.Format(DateTimeOffset.UtcNow));
            await register.ExecuteNonQueryAsync();
            await ExecuteAsync(writer.Connection,
                """
                PRAGMA ignore_check_constraints = ON;
                CREATE TABLE test_unrelated (value INTEGER CHECK (value > 0)) STRICT;
                INSERT INTO test_unrelated VALUES (0);
                """);
        }

        IndexRoot root = Assert.Single(await fixture.ReadSelectionAsync());
        Assert.Equal(directory.Path, root.Path);
        Assert.Equal(directory.VolumeIdentity, root.VolumeIdentity);
        Assert.Equal(directory.DirectoryIdentity, root.DirectoryIdentity);
        Assert.Equal(IndexRootStatus.Paused, root.Status);
        Assert.Equal(7, root.ScanGeneration);
        Assert.Equal(RootCacheState.Current, root.CacheState);
        using WorkerStorageOwner reopened = await fixture.OpenWorkerAsync();
        await using SqliteConnectionLease reader = await reopened.Factory.OpenReaderAsync();
        await using SqliteCommand ledger = reader.Connection.CreateCommand();
        ledger.CommandText = "SELECT max(version) FROM schema_migrations;";
        Assert.Equal(1L, await ledger.ExecuteScalarAsync());
        Assert.Empty(Directory.GetFiles(fixture.Data, "*.bak"));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotReadsCommittedWalStateAndNormalStartupPreservesIt(bool withShm)
    {
        using InstalledStorageFixture source = new();
        using InstalledStorageFixture snapshot = new();
        IndexRoot root;
        using (WorkerStorageOwner worker = await source.OpenWorkerAsync())
        {
            await SqliteMigrationRunner.ApplyAsync(worker.Factory);
            await using SqliteConnectionLease reader = await worker.Factory.OpenReaderAsync();
            root = await RegisterAsync(source, worker, "selected");
            await CopyArtifactAsync(source, snapshot, "index.db");
            await CopyArtifactAsync(source, snapshot, "index.db-wal");
            if (withShm)
            {
                await CopyArtifactAsync(source, snapshot, "index.db-shm");
            }
        }

        Assert.Equal(root, Assert.Single(await snapshot.ReadSelectionAsync()));
        Assert.Equal(root, Assert.Single(await snapshot.ReadSelectionAsync()));
        using WorkerStorageOwner reopened = await snapshot.OpenWorkerAsync();
        await SqliteMigrationRunner.ApplyAsync(reopened.Factory);
        Assert.Equal(root, Assert.Single(await new SqliteIndexRootRepository(reopened.Factory).ListAsync()));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotAllowsOnlySqliteRecoveryOfAnExistingHotJournal(bool blockJournalCleanup)
    {
        using InstalledStorageFixture source = new();
        using InstalledStorageFixture snapshot = new();
        IndexRoot root;
        using (WorkerStorageOwner worker = await source.OpenWorkerAsync())
        {
            await SqliteMigrationRunner.ApplyAsync(worker.Factory);
            root = await RegisterAsync(source, worker, "selected");
            await using SqliteConnectionLease writer = await worker.Factory.OpenWriterAsync();
            await ExecuteAsync(writer.Connection,
                """
                PRAGMA journal_mode = DELETE;
                PRAGMA cache_size = 2;
                CREATE TABLE test_pages (value BLOB);
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 32)
                    INSERT INTO test_pages SELECT zeroblob(4096) FROM n;
                """);
            await using SqliteTransaction uncommitted = writer.Connection.BeginTransaction(deferred: false);
            await ExecuteAsync(writer.Connection,
                "UPDATE index_roots SET status = 'error'; UPDATE test_pages SET value = randomblob(4096);", uncommitted);
            await CopyArtifactAsync(source, snapshot, "index.db");
            await CopyArtifactAsync(source, snapshot, "index.db-journal");
        }

        await using (SqliteConnection readOnly = new(new SqliteConnectionStringBuilder
        {
            DataSource = snapshot.InData("index.db"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString()))
        {
            await readOnly.OpenAsync();
            SqliteException hotJournal = await Assert.ThrowsAsync<SqliteException>(
                () => ExecuteAsync(readOnly, "SELECT count(*) FROM index_roots;"));
            Assert.Equal(SQLitePCL.raw.SQLITE_READONLY_ROLLBACK, hotJournal.SqliteExtendedErrorCode);
        }

        if (blockJournalCleanup)
        {
            using FileStream held = new(snapshot.InData("index.db-journal"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            WorkerStorageOpenException blocked = await Assert.ThrowsAsync<WorkerStorageOpenException>(() => snapshot.ReadSelectionAsync());
            Assert.Equal(WorkerStorageFailure.RecoveryRequired, blocked.Failure);
            return;
        }

        Assert.Equal(root, Assert.Single(await snapshot.ReadSelectionAsync()));
        Assert.Equal(root, Assert.Single(await snapshot.ReadSelectionAsync()));
        using WorkerStorageOwner reopened = await snapshot.OpenWorkerAsync();
        await SqliteMigrationRunner.ApplyAsync(reopened.Factory);
        Assert.Equal(root, Assert.Single(await new SqliteIndexRootRepository(reopened.Factory).ListAsync()));
    }

    private static async Task<IndexRoot> RegisterAsync(InstalledStorageFixture fixture, WorkerStorageOwner worker, string name)
    {
        SqliteIndexRootRepository roots = new(worker.Factory);
        return await new RootEnrollment(new WindowsRootDirectoryVerifier(), roots).RegisterAsync(fixture.CreateFolder(name));
    }

    private static async Task CopyArtifactAsync(InstalledStorageFixture source, InstalledStorageFixture destination, string name)
    {
        await using (FileStream input = new(source.InData(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        await using (FileStream output = new(destination.InData(name), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await input.CopyToAsync(output);
        }

        destination.SetFileOwner(name);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}

[SupportedOSPlatform("windows")]
internal sealed class InstalledStorageFixture : IDisposable
{
    internal InstalledStorageFixture()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        User = identity.User ?? throw new InvalidOperationException("The current test user has no SID.");
        Profile = Directory.CreateDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"lfi-install-{Guid.NewGuid():N}")).FullName;
        Data = CreateFolder("data");
        SetPrivateDirectoryAcl(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
    }

    internal string Profile { get; }
    internal string Data { get; }
    internal SecurityIdentifier User { get; }
    internal InstalledStorageOwner Owner => new(User.Value, Profile);

    internal string CreateFolder(string name) => Directory.CreateDirectory(Path.Combine(Profile, name)).FullName;

    internal string InData(string name) => Path.Combine(Data, name);

    internal void SetPrivateDirectoryAcl(InheritanceFlags flags)
    {
        DirectorySecurity security = new();
        security.SetOwner(User);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new(User, FileSystemRights.FullControl, flags, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(Data).SetAccessControl(security);
    }

    internal void AddDirectoryRule(FileSystemAccessRule rule)
    {
        DirectoryInfo directory = new(Data);
        DirectorySecurity security = directory.GetAccessControl(AccessControlSections.Access);
        security.AddAccessRule(rule);
        directory.SetAccessControl(security);
    }

    internal async Task WriteReservedFileAsync(string name, string content)
    {
        await File.WriteAllTextAsync(InData(name), content);
        SetFileOwner(name);
    }

    internal void SetFileOwner(string name)
    {
        FileSecurity security = new();
        security.SetOwner(User);
        new FileInfo(InData(name)).SetAccessControl(security);
    }

    internal Task<WorkerStorageOwner> OpenWorkerAsync() =>
        SqliteConnectionFactory.CreateForInstalledWorkerAsync(Data, Owner, CancellationToken.None);

    internal async Task<IReadOnlyList<IndexRoot>> ReadSelectionAsync()
    {
        using WorkerStorageOwner probe = await SqliteConnectionFactory.OpenInstallationStorageAsync(Data, Owner, CancellationToken.None);
        return await probe.Factory.ReadInstallationRootsAsync(CancellationToken.None);
    }

    public void Dispose() => Directory.Delete(Profile, recursive: true);
}
