using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using static LocalFileIntelligence.IntegrationTests.FtsAssertions;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class SqliteMigrationRunnerTests
{
    private const string ContentInsertValues =
        "INTO file_contents VALUES ($file_id, 1, $text, 'plain-text', '1', '2026-01-01T00:00:00.000Z', $length)";

    [Fact]
    public async Task AppliesSchemaAndIsIdempotent()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);

        await SqliteMigrationRunner.ApplyAsync(factory);
        await SqliteMigrationRunner.ApplyAsync(factory);

        await using SqliteConnectionLease lease = await factory.OpenReaderAsync();
        await using SqliteConnection snapshot = new("Data Source=:memory:");
        await snapshot.OpenAsync();
        await ExecuteAsync(
            snapshot,
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "schema.sql")));
        Assert.Equal(14, await ScalarAsync<long>(lease.Connection, "SELECT count(*) FROM schema_migrations;"));
        (string Type, string Name, string? Sql)[] migrated = await GetSchemaObjectsAsync(lease.Connection);
        Assert.Equal(52, migrated.Length);
        Assert.Equal(await GetSchemaObjectsAsync(snapshot), migrated);
    }

    [Fact]
    public async Task OwnerActivityIndexesUpgradeTheDashboardSchemaWithoutChangingHistory()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory,
            [.. await LoadMigrationsThroughDigestPurgeAsync(), await LoadEmbeddedMigrationAsync(6, "ntfs_change_time"),
            await LoadEmbeddedMigrationAsync(7, "scan_progress"), await LoadEmbeddedMigrationAsync(8, "path_recheck_jobs"),
            await LoadEmbeddedMigrationAsync(9, "root_reconciliation_pacing"), await LoadEmbeddedMigrationAsync(10, "tombstone_retention"),
            await LoadEmbeddedMigrationAsync(11, "root_cache_fence"), await LoadEmbeddedMigrationAsync(12, "ipc_authorization"),
            await LoadEmbeddedMigrationAsync(13, "dashboard_status_indexes")]);
        await SqliteWorkerActivityReaderTests.AddActivityRootAsync(factory, 1);
        await SqliteWorkerActivityReaderTests.ExecuteActivitySqlAsync(factory, """
            INSERT INTO scan_runs (root_id, generation, scan_type, status, started_at, completed_at, reason_code)
            VALUES (1, 1, 'initial', 'failed', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z', 'root_missing');
            """);

        await SqliteMigrationRunner.ApplyAsync(factory);
        await SqliteMigrationRunner.ApplyAsync(factory);

        await using SqliteConnectionLease lease = await factory.OpenReaderAsync();
        Assert.Equal("owner_activity_indexes", await ScalarAsync<string>(lease.Connection,
            "SELECT name FROM schema_migrations WHERE version = 14;"));
        Assert.Equal(2, await ScalarAsync<long>(lease.Connection,
            "SELECT count(*) FROM sqlite_schema WHERE name IN ('scan_runs_activity_candidates', 'jobs_activity_candidates');"));
        Assert.Equal("root_missing", await ScalarAsync<string>(lease.Connection, "SELECT reason_code FROM scan_runs;"));
    }

    [Fact]
    public async Task LegacyCredentialsRemainQueryOnlyAfterUpgrade()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory, await LoadPhaseOneMigrationsAsync());
        await using (SqliteConnectionLease lease = await factory.OpenWriterAsync())
        {
            await ExecuteAsync(lease.Connection, """
                INSERT INTO mcp_clients (profile_id, display_name, capability_sha256, enabled, locality, created_at)
                VALUES ('synthetic-legacy', 'Synthetic', randomblob(32), 1, 'cloud', '2026-01-01T00:00:00.000Z');
                """);
        }

        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease reader = await factory.OpenReaderAsync();
        Assert.Equal("query", await ScalarAsync<string>(reader.Connection, "SELECT ipc_endpoint FROM mcp_clients;"));
        Assert.Equal("cloud", await ScalarAsync<string>(reader.Connection, "SELECT locality FROM mcp_clients;"));
    }

    [Fact]
    public async Task PhaseOneMigrationsExcludeDeferredSearchObjects()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        SqliteMigrationRunner.SqliteMigrationDefinition[] migrations = await LoadPhaseOneMigrationsAsync();
        await SqliteMigrationRunner.ApplyAsync(factory, migrations);
        await using SqliteConnectionLease reader = await factory.OpenReaderAsync();

        Regex deferredSearchObject = new(
            @"(?<![A-Za-z0-9])(?:chunks?|embeddings?|vectors?|vec0|vss|models?)(?![A-Za-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Assert.All(migrations, migration => Assert.DoesNotMatch(deferredSearchObject, migration.Sql));
        Assert.All(await GetSchemaObjectsAsync(reader.Connection),
            item => Assert.DoesNotMatch(deferredSearchObject, item.Name));
    }

    [Fact]
    public async Task UpgradeAddsDirectoryPagingAndPurgesPreviouslyOfflineContent()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SeedOfflineUpgradeAsync(factory, await LoadEmbeddedMigrationAsync(1, "initial_schema"));

        await SqliteMigrationRunner.ApplyAsync(factory);

        await using SqliteConnectionLease lease = await factory.OpenReaderAsync();
        Assert.Equal(14, await ScalarAsync<long>(lease.Connection, "SELECT count(*) FROM schema_migrations;"));
        Assert.Empty(await FtsRowIdsAsync(lease.Connection, "former"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(lease.Connection, "current"));
        Assert.Equal("pending", await ScalarAsync<string>(lease.Connection, "SELECT extraction_status FROM file_entries WHERE id = 1;"));
        Assert.Equal(
            1,
            await ScalarAsync<long>(
                lease.Connection,
                "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'entries_by_parent_path_key';"));
        Assert.Equal(
            0,
            await ScalarAsync<long>(
                lease.Connection,
                "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'entries_by_parent';"));
    }

    [Fact]
    public async Task UpgradeFromRootPacingPreservesLegacyContentAndGuardsBothWrites()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        SqliteMigrationRunner.SqliteMigrationDefinition[] prefix =
            [.. await LoadMigrationsThroughDigestPurgeAsync(), await LoadEmbeddedMigrationAsync(6, "ntfs_change_time"),
                await LoadEmbeddedMigrationAsync(7, "scan_progress"), await LoadEmbeddedMigrationAsync(8, "path_recheck_jobs"),
                await LoadEmbeddedMigrationAsync(9, "root_reconciliation_pacing")];
        await SqliteMigrationRunner.ApplyAsync(factory, prefix);
        const string prefixChecksums =
            "SELECT group_concat(sha256, ',') FROM (SELECT sha256 FROM schema_migrations WHERE version <= 9 ORDER BY version);";
        string checksum;
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await SeedIndexedFileAsync(writer.Connection, 1, status: "error");
            await SeedIndexedFileAsync(writer.Connection, 2);
            await InsertContentAsync(writer.Connection, 1, "preservedterm");
            await ExecuteAsync(writer.Connection, "UPDATE index_roots SET last_error = 'root_missing', scan_generation = 1;");
            checksum = await ScalarAsync<string>(writer.Connection, prefixChecksums);
        }

        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease upgraded = await factory.OpenWriterAsync();
        SqliteConnection connection = upgraded.Connection;
        Assert.Equal(14, await ScalarAsync<long>(connection, "SELECT count(*) FROM schema_migrations;"));
        Assert.Equal(checksum, await ScalarAsync<string>(connection, prefixChecksums));
        Assert.Equal(2, await ScalarAsync<long>(connection,
            "SELECT count(*) FROM index_roots WHERE cache_state = 'current' AND visible_generation_floor = 0;"));
        await AssertWriteGuardsAsync("UPDATE index_roots SET cache_state = 'pending', cache_fence_generation = 1;");
        await AssertWriteGuardsAsync("UPDATE index_roots SET cache_state = 'invalidated';");
        await AssertWriteGuardsAsync(
            "UPDATE index_roots SET cache_state = 'current', cache_fence_generation = NULL, visible_generation_floor = 1;");

        await ExecuteAsync(connection, "UPDATE file_entries SET last_seen_generation = 1;");
        await ExecuteAsync(connection, "UPDATE file_contents SET extracted_text = 'updatedterm', content_length = 11 WHERE file_id = 1;");
        await InsertContentAsync(connection, 2, "freshterm");
        Assert.Empty(await FtsRowIdsAsync(connection, "preservedterm"));
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "updatedterm"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(connection, "freshterm"));
        await AssertFtsIntegrityAsync(connection);

        async Task AssertWriteGuardsAsync(string change)
        {
            await ExecuteAsync(connection, change);
            SqliteException update = await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(connection,
                "UPDATE file_contents SET extracted_text = 'blockedterm', content_length = 11 WHERE file_id = 1;"));
            SqliteException insert = await Assert.ThrowsAsync<SqliteException>(() => InsertContentAsync(connection, 2, "blockedterm"));
            Assert.Equal(1811, update.SqliteExtendedErrorCode);
            Assert.Equal(1811, insert.SqliteExtendedErrorCode);
            Assert.Empty(await FtsRowIdsAsync(connection, "blockedterm"));
            Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "preservedterm"));
        }
    }

    [Fact]
    public async Task UpgradeClearsExistingDigestsOnlyForUnavailableRoots()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        SqliteMigrationRunner.SqliteMigrationDefinition[] migrations = await LoadMigrationsThroughDigestPurgeAsync();
        await SqliteMigrationRunner.ApplyAsync(factory, migrations[..^1]);
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await SeedIndexedFileAsync(writer.Connection, 1, enabled: false);
            await SeedIndexedFileAsync(writer.Connection, 2, status: "offline");
            await SeedIndexedFileAsync(writer.Connection, 3, status: "access_denied");
            await SeedIndexedFileAsync(writer.Connection, 4, status: "paused");
            await SeedIndexedFileAsync(writer.Connection, 5);
            await ExecuteAsync(writer.Connection, "UPDATE file_entries SET sha256 = $hash WHERE id <> 3;",
                ("$hash", new string('b', 64)));
        }

        await SqliteMigrationRunner.ApplyAsync(factory, migrations);
        await using SqliteConnectionLease reader = await factory.OpenReaderAsync();
        Assert.Equal(0, await ScalarAsync<long>(reader.Connection,
            "SELECT count(*) FROM file_entries WHERE id <= 3 AND sha256 IS NOT NULL;"));
        Assert.Equal(2, await ScalarAsync<long>(reader.Connection,
            "SELECT count(*) FROM file_entries WHERE id IN (4, 5) AND sha256 IS NOT NULL;"));
        Assert.Equal(2, await ScalarAsync<long>(reader.Connection,
            "SELECT count(*) FROM index_roots WHERE id IN (1, 2) AND index_revision = 1;"));
        Assert.Equal(3, await ScalarAsync<long>(reader.Connection,
            "SELECT count(*) FROM index_roots WHERE id >= 3 AND index_revision = 0;"));
    }

    [Fact]
    public async Task UpgradeClearsUnverifiableDigestsWithoutDroppingCurrentContent()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory, await LoadMigrationsThroughDigestPurgeAsync());
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await SeedIndexedFileAsync(writer.Connection, 1);
            await SeedIndexedFileAsync(writer.Connection, 2);
            await InsertContentAsync(writer.Connection, 1, "preserved");
            await ExecuteAsync(writer.Connection, "UPDATE file_entries SET sha256 = $hash WHERE id = 1;",
                ("$hash", new string('b', 64)));
        }

        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease reader = await factory.OpenReaderAsync();
        Assert.Equal(2, await ScalarAsync<long>(reader.Connection,
            "SELECT count(*) FROM file_entries WHERE sha256 IS NULL AND ntfs_change_time_ticks IS NULL;"));
        Assert.Equal(1, await ScalarAsync<long>(reader.Connection, "SELECT index_revision FROM index_roots WHERE id = 1;"));
        Assert.Equal(0, await ScalarAsync<long>(reader.Connection, "SELECT index_revision FROM index_roots WHERE id = 2;"));
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(reader.Connection, "preserved"));
    }

    [Fact]
    public async Task UpgradeKeepsLegacyScanHistoryAndDefersRunningRowsToRecovery()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        SqliteMigrationRunner.SqliteMigrationDefinition[] legacy =
            [.. await LoadMigrationsThroughDigestPurgeAsync(), await LoadEmbeddedMigrationAsync(6, "ntfs_change_time")];
        await SqliteMigrationRunner.ApplyAsync(factory, legacy);
        DateTimeOffset future = new(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await SeedIndexedFileAsync(writer.Connection, 1, status: "scanning");
            await SeedIndexedFileAsync(writer.Connection, 2);
            await ExecuteAsync(writer.Connection,
                """
                UPDATE index_roots SET scan_generation = 1, last_error = 'Synthetic error: C:\Synthetic\hidden.txt';
                INSERT INTO scan_runs (id, root_id, generation, scan_type, status, started_at, completed_at,
                    files_discovered, files_processed, files_failed, last_relative_path, error_message)
                VALUES
                    (1, 1, 1, 'initial', 'running', $future, NULL, 7, 3, 2, 'private\notes.txt', 'Synthetic exception and path'),
                    (2, 2, 1, 'manual', 'completed', $future, $future, 1, 1, 0, 'notes.txt', NULL);
                """, ("$future", UtcTimestamp.Format(future)));
        }

        await SqliteMigrationRunner.ApplyAsync(factory);
        await SqliteMigrationRunner.ApplyAsync(factory);

        SqliteScanRunRepository scans = new(factory);
        ScanRunSnapshot active = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal(ScanStatus.Running, active.Status);
        Assert.Equal(future, active.StartedAt);
        Assert.Null(active.ExpectedPolicyRevision);
        Assert.Null(active.CorrelationId);
        Assert.Null(active.GapCounts);
        Assert.False(active.VerifiedEnd);
        Assert.Equal(new ScanProgress(7, 3, 2), active.Progress);
        Assert.Equal("legacy", active.ReasonCode);
        Assert.Equal("legacy", (await new SqliteIndexRootRepository(factory).GetByIdAsync(1))?.LastError);
        ScanRunSnapshot completed = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(2));
        Assert.Equal(ScanStatus.Completed, completed.Status);
        Assert.False(completed.VerifiedEnd);
        Assert.Null(completed.ReasonCode);
        Assert.Null(completed.GapCounts);

        ScanRun unbound = new(active.Id, active.RootId, active.Generation, 1, Guid.NewGuid());
        SqliteFileEntryRepository entries = new(factory);
        Assert.False(await entries.IsScanContextCurrentAsync(new(unbound)));
        Assert.Equal(ScanCheckpointOutcome.Stale, await scans.RecordGapsAsync(unbound,
            new Dictionary<RootEnumerationGap, long> { [RootEnumerationGap.ChildDenied] = 1 }));
        Assert.Equal(new ScanFinishResult(null, ScanTerminalReason.ScanContextStale),
            await scans.FinishAsync(unbound, ScanTerminalReason.Cancelled, future));
        await Assert.ThrowsAsync<InvalidOperationException>(() => scans.StartAsync(1, ScanType.Initial, future));
        await Assert.ThrowsAsync<InvalidOperationException>(() => scans.RecoverInterruptedAsync(1, future.AddDays(-1)));
        Assert.True(await scans.RecoverInterruptedAsync(1, future.AddDays(1)));
        ScanRunSnapshot recovered = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(1));
        Assert.Equal("interrupted", recovered.ReasonCode);
        Assert.Equal(active.Progress, recovered.Progress);
        Assert.False(Assert.IsType<FileEntry>(await entries.GetByIdAsync(1, 1)).IsDeleted);
        Assert.Equal(active.Generation + 1, (await scans.StartAsync(1, ScanType.Reconciliation, future.AddDays(2))).Generation);
    }

    [Fact]
    public async Task PathMigrationPreservesLegacyJobsAndRejectsPayloadsWithTheWrongRootOrJobType()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        SqliteMigrationRunner.SqliteMigrationDefinition[] legacy =
            [.. await LoadMigrationsThroughDigestPurgeAsync(), await LoadEmbeddedMigrationAsync(6, "ntfs_change_time"),
                await LoadEmbeddedMigrationAsync(7, "scan_progress")];
        await SqliteMigrationRunner.ApplyAsync(factory, legacy);
        const string now = "2026-01-01T00:00:00.000Z";
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await SeedIndexedFileAsync(writer.Connection, 1);
            await SeedIndexedFileAsync(writer.Connection, 2);
            await ExecuteAsync(writer.Connection,
                """
                INSERT INTO index_jobs (id, root_id, job_type, dedupe_key, status, priority, attempts, created_at,
                    next_attempt_at, started_at, expected_policy_revision, lease_owner, lease_until)
                VALUES (1, 1, 'reconcile', 'root-reconcile', 'running', 50, 2, $now, $now, $now, 1,
                          'previous-worker', '2026-01-01T00:01:00.000Z'),
                       (2, 2, 'scan', 'legacy-scan', 'queued', 50, 0, $now, $now, NULL, 1, NULL, NULL),
                       (3, 2, 'reconcile', 'legacy-marker', 'queued', 50, 0, $now, $now, NULL, 1, NULL, NULL);
                """, ("$now", now));
        }

        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease opened = await factory.OpenWriterAsync();
        SqliteConnection connection = opened.Connection;
        Assert.Equal(1, await ScalarAsync<long>(connection,
            """
            SELECT count(*) FROM index_jobs WHERE id = 1 AND status = 'running' AND attempts = 2
                AND dedupe_key = 'root-reconcile' AND lease_owner = 'previous-worker'
                AND lease_until = '2026-01-01T00:01:00.000Z';
            """));
        Assert.Equal(2, await ScalarAsync<long>(connection, "SELECT count(*) FROM index_jobs WHERE status = 'queued';"));
        Assert.Equal(0, await ScalarAsync<long>(connection, "SELECT count(*) FROM path_recheck_jobs;"));
        foreach ((int id, int root) in new[] { (1, 1), (2, 2), (3, 1) })
        {
            await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(connection,
                "INSERT INTO path_recheck_jobs (job_id, root_id, path_key) VALUES ($id, $root, 'ITEM.TXT');",
                ("$id", id), ("$root", root)));
        }
    }

    [Fact]
    public async Task PacingMigrationPreservesFloorsAndRetiresOnlyVerifiedRootAndPolicyOutcomes()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        SqliteMigrationRunner.SqliteMigrationDefinition[] legacy =
            [.. await LoadMigrationsThroughDigestPurgeAsync(), await LoadEmbeddedMigrationAsync(6, "ntfs_change_time"),
                await LoadEmbeddedMigrationAsync(7, "scan_progress"), await LoadEmbeddedMigrationAsync(8, "path_recheck_jobs")];
        await SqliteMigrationRunner.ApplyAsync(factory, legacy);
        const string now = "2026-01-01T00:00:00.000Z";
        const string live = "2026-01-01T00:30:00.000Z";
        const string unrelated = "2026-01-01T01:00:00.000Z";
        Guid correlation = Guid.NewGuid();
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await SeedIndexedFileAsync(writer.Connection, 1);
            await SeedIndexedFileAsync(writer.Connection, 2);
            await ExecuteAsync(writer.Connection,
                """
                UPDATE index_roots SET scan_generation = 1 WHERE id = 1;
                INSERT INTO scan_runs (id, root_id, generation, scan_type, status, started_at,
                    completed_at, expected_policy_revision, correlation_id, verified_end)
                VALUES (1, 1, 1, 'initial', 'completed', $now, $now, 1, $correlation, 1);
                INSERT INTO index_jobs (id, root_id, job_type, dedupe_key, status, created_at,
                    completed_at, next_attempt_at, error_message, expected_policy_revision)
                VALUES (1, 1, 'reconcile', 'root-reconcile', 'failed', $now, $now, $live, 'reconcile_failed:volume_unavailable', 1),
                       (2, 1, 'reconcile', 'root-reconcile', 'completed', $now, $now, $now, 'reconcile_coverage_only', 1),
                       (3, 1, 'reconcile', 'root-reconcile', 'failed', $now, $now, $other, 'prior:reconcile_failed:volume_unavailable', 1),
                       (4, 1, 'reconcile', 'synthetic-path-job', 'failed', $now, $now, $other, 'reconcile_failed:volume_unavailable', 1),
                       (5, 1, 'reconcile', 'root-reconcile', 'failed', $now, $now, $other, 'reconcile_failed:volume_unavailable', 2),
                       (6, 2, 'reconcile', 'root-reconcile', 'failed', $now, $now, $other, 'reconcile_failed:volume_unavailable', 1);
                """, ("$now", now), ("$live", live), ("$other", unrelated), ("$correlation", correlation.ToString("D")));
        }

        await SqliteMigrationRunner.ApplyAsync(factory);
        SqliteIndexJobRepository jobs = new(factory, new RootTreeEnumeratorTests.TestClock(UtcTimestamp.Parse(now)));
        Assert.Equal(UtcTimestamp.Parse(live), Assert.Single(await jobs.ReadRootWorkAsync([1], default)).Pacing.UnavailableUntil);

        await jobs.ResetRootPacingAsync(new(1, 1, 1, 1, correlation), default);

        await using SqliteConnectionLease reader = await factory.OpenReaderAsync();
        await using SqliteCommand command = reader.Connection.CreateCommand();
        command.CommandText = "SELECT error_message FROM index_jobs ORDER BY id;";
        await using SqliteDataReader rows = await command.ExecuteReaderAsync();
        List<string> codes = [];
        while (await rows.ReadAsync())
        {
            codes.Add(rows.GetString(0));
        }

        Assert.Equal(
            ["prior:reconcile_failed:volume_unavailable", "prior:reconcile_coverage_only",
                "prior:reconcile_failed:volume_unavailable", "reconcile_failed:volume_unavailable",
                "reconcile_failed:volume_unavailable", "reconcile_failed:volume_unavailable"],
            codes);
    }

    [Theory]
    [InlineData("incomplete", "unknown_code")]
    [InlineData("failed", "legacy")]
    [InlineData("running", "deadline")]
    [InlineData("completed", "deadline")]
    public async Task MigrationRejectsUnlistedOrInapplicableTerminalCodes(string status, string code)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        await SeedIndexedFileAsync(writer.Connection, 1);
        SqliteException error = await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(writer.Connection,
            """
            INSERT INTO scan_runs (root_id, generation, scan_type, status, started_at, completed_at, reason_code)
            VALUES (1, 1, 'manual', $status, $time, CASE WHEN $status = 'running' THEN NULL ELSE $time END, $code);
            """,
            ("$status", status), ("$time", "2026-01-01T00:00:00.000Z"), ("$code", code)));
        Assert.Equal(19, error.SqliteErrorCode);
    }

    [Fact]
    public async Task CancellationAfterFtsGuardMigrationRollsBackTermsAndTriggersAndCanRetry()
    {
        using TemporaryDirectory directory = new();
        SqliteMigrationRunner.SqliteMigrationDefinition[] migrations = await LoadPhaseOneMigrationsAsync();
        using CancellationTokenSource cancellation = new();
        int migrationSqlCompletions = 0;

        using (SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path))
        {
            await SeedOfflineUpgradeAsync(factory, migrations[0]);
            await AssertFtsUpgradeStateAsync(factory, upgraded: false);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => SqliteMigrationRunner.ApplyAsync(
                    factory,
                    migrations,
                    cancellation.Token,
                    afterMigrationSql: _ =>
                    {
                        if (++migrationSqlCompletions == 3)
                        {
                            cancellation.Cancel();
                        }

                        return Task.CompletedTask;
                    }));

            Assert.Equal(3, migrationSqlCompletions);
            await AssertFtsUpgradeStateAsync(factory, upgraded: false);
        }

        string backupPath = Assert.Single(Directory.GetFiles(directory.Path, "index.db.pre-upgrade-1-to-4-*.bak"));
        await using (SqliteConnection backup = new(new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString()))
        {
            await backup.OpenAsync();
            Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(backup, "former"));
            Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(backup, "current"));
        }

        using SqliteConnectionFactory reopened = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await AssertFtsUpgradeStateAsync(reopened, upgraded: false);
        await SqliteMigrationRunner.ApplyAsync(reopened, migrations);
        await AssertFtsUpgradeStateAsync(reopened, upgraded: true);
    }

    [Fact]
    public async Task MigratedSchemaEnforcesConstraintsAndFtsTriggers()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        SqliteConnection connection = writer.Connection;
        await SeedIndexedFileAsync(connection, 1);
        // The precomposed character has two diacritics; settings 0 and 1 do not fold it to 'o'.
        const string text = "b\u1ED9 \u1ED9";
        await InsertContentAsync(connection, 1, text);

        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "bo"));
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "o"));
        Assert.Equal(text, await ScalarAsync<string>(connection, "SELECT extracted_text FROM file_contents WHERE file_id = 1;"));
        await AssertFtsIntegrityAsync(connection);

        await ExecuteAsync(connection,
            "UPDATE file_contents SET rowid = file_id, extracted_text = 'updated', content_length = 7 WHERE file_id = 1;");
        Assert.Empty(await FtsRowIdsAsync(connection, "bo"));
        Assert.Empty(await FtsRowIdsAsync(connection, "o"));
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "updated"));
        await AssertFtsIntegrityAsync(connection);

        await using (SqliteTransaction transaction = connection.BeginTransaction(deferred: false))
        {
            await using SqliteCommand replace = connection.CreateCommand();
            replace.Transaction = transaction;
            replace.CommandText =
                """
                DELETE FROM file_contents WHERE file_id = 1;
                INSERT INTO file_contents VALUES (1, 1, 'renewed', 'plain-text', '1', '2026-01-01T00:00:00.000Z', 7);
                """;
            await replace.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        Assert.Empty(await FtsRowIdsAsync(connection, "updated"));
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "renewed"));
        await AssertFtsIntegrityAsync(connection);

        SqliteException constraint = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteAsync(
                connection,
                """
                INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension,
                                          entry_type, size_bytes, created_at_fs, modified_at_fs, last_seen_at,
                                          extraction_status, indexing_status)
                VALUES (1, 'invalid.txt', 'INVALID.TXT', '', 'invalid.txt', '.txt', 'file', -1,
                        '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z',
                        'pending', 'pending');
                """));
        Assert.Equal(19, constraint.SqliteErrorCode);

        await ExecuteAsync(connection, "DELETE FROM index_roots WHERE id = 1;");
        Assert.Empty(await FtsRowIdsAsync(connection, "renewed"));
        await AssertFtsIntegrityAsync(connection);
    }

    [Fact]
    public async Task FtsIntegrityCheckDetectsAnIndexRowWithoutContent()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        SqliteConnection connection = writer.Connection;
        await ExecuteAsync(connection,
            "INSERT INTO file_contents_fts(rowid, extracted_text) VALUES (99, 'ghost');");

        SqliteException corruption = await Assert.ThrowsAsync<SqliteException>(
            () => AssertFtsIntegrityAsync(connection));

        Assert.Equal(267, corruption.SqliteExtendedErrorCode); // SQLITE_CORRUPT_VTAB
    }

    [Theory]
    [InlineData("INSERT", "")]
    [InlineData("INSERT OR REPLACE", "")]
    [InlineData("REPLACE", "")]
    [InlineData("INSERT", "ON CONFLICT(file_id) DO UPDATE SET extracted_text = excluded.extracted_text, content_length = excluded.content_length")]
    [InlineData("INSERT", "ON CONFLICT DO NOTHING")]
    [InlineData("INSERT OR IGNORE", "")]
    public async Task DuplicateContentInsertCannotChangeFtsMatches(string insert, string conflictClause)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        SqliteConnection connection = writer.Connection;
        await SeedIndexedFileAsync(connection, 1);
        await SeedIndexedFileAsync(connection, 2);
        await InsertContentAsync(connection, 1, "alpha");
        await InsertContentAsync(connection, 2, "control");
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "alpha"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(connection, "control"));

        SqliteException rejected = await Assert.ThrowsAsync<SqliteException>(
            () => InsertContentAsync(connection, 1, "bravo", insert, conflictClause));

        Assert.Equal(1811, rejected.SqliteExtendedErrorCode);
        Assert.Contains("content replacement must update the existing row", rejected.Message, StringComparison.Ordinal);
        Assert.Equal("alpha", await ScalarAsync<string>(connection, "SELECT extracted_text FROM file_contents WHERE file_id = 1;"));
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "alpha"));
        Assert.Empty(await FtsRowIdsAsync(connection, "bravo"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(connection, "control"));
        await AssertFtsIntegrityAsync(connection);
    }

    [Theory]
    [InlineData("UPDATE OR REPLACE file_contents SET file_id = 2 WHERE file_id = 1;")]
    [InlineData("UPDATE OR REPLACE file_contents SET rowid = 2 WHERE file_id = 1;")]
    [InlineData("UPDATE OR REPLACE file_contents SET _rowid_ = 2 WHERE file_id = 1;")]
    [InlineData("UPDATE OR REPLACE file_contents SET oid = 2 WHERE file_id = 1;")]
    [InlineData("UPDATE file_contents SET rowid = 3 WHERE file_id = 1;")]
    public async Task ContentCannotChangeFileIdThroughAnyRowIdAlias(string update)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        SqliteConnection connection = writer.Connection;
        foreach (int id in new[] { 1, 2, 3, 4 })
        {
            await SeedIndexedFileAsync(connection, id);
        }

        await InsertContentAsync(connection, 1, "alpha");
        await InsertContentAsync(connection, 2, "echo");
        await InsertContentAsync(connection, 4, "control");
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "alpha"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(connection, "echo"));
        Assert.Equal(new[] { 4L }, await FtsRowIdsAsync(connection, "control"));

        SqliteException rejected = await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(connection, update));

        Assert.Equal(1811, rejected.SqliteExtendedErrorCode);
        Assert.Contains("content cannot move to another file", rejected.Message, StringComparison.Ordinal);
        Assert.Equal(0, await ScalarAsync<long>(connection, "SELECT count(*) FROM file_contents WHERE file_id = 3;"));
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "alpha"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(connection, "echo"));
        Assert.Equal(new[] { 4L }, await FtsRowIdsAsync(connection, "control"));
        await AssertFtsIntegrityAsync(connection);
    }

    [Fact]
    public async Task EntryCannotMoveToAnotherRootInPlace()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        SqliteConnection connection = writer.Connection;
        await SeedIndexedFileAsync(connection, 1);
        await SeedIndexedFileAsync(connection, 2, enabled: false);
        await SeedIndexedFileAsync(connection, 3);
        await InsertContentAsync(connection, 1, "alpha");
        await InsertContentAsync(connection, 3, "control");
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "alpha"));
        Assert.Equal(new[] { 3L }, await FtsRowIdsAsync(connection, "control"));

        SqliteException rejected = await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(connection,
            "UPDATE file_entries SET root_id = 2, path_key = 'MOVED.TXT' WHERE id = 1;"));

        Assert.Equal(1811, rejected.SqliteExtendedErrorCode);
        Assert.Contains("file entries cannot move between roots", rejected.Message, StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync<long>(connection, "SELECT root_id FROM file_entries WHERE id = 1;"));
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "alpha"));
        Assert.Equal(new[] { 3L }, await FtsRowIdsAsync(connection, "control"));
        await AssertFtsIntegrityAsync(connection);
    }

    [Theory]
    [InlineData("insert-primary-key")]
    [InlineData("insert-path-key")]
    [InlineData("update-path-key")]
    public async Task ReplacingParentEntryCascadesOldContentAndFtsTerms(string conflict)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        SqliteConnection connection = writer.Connection;
        await SeedIndexedFileAsync(connection, 1);
        await SeedIndexedFileAsync(connection, 2);
        await InsertContentAsync(connection, 1, "alpha");
        await InsertContentAsync(connection, 2, "control");
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "alpha"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(connection, "control"));

        (int id, int rootId, string name, string pathKey) = conflict switch
        {
            "insert-primary-key" => (1, 2, "replaced.txt", "REPLACED.TXT"),
            "insert-path-key" => (3, 1, "notes.txt", "NOTES.TXT"),
            "update-path-key" => (3, 1, "replaced.txt", "REPLACED.TXT"),
            _ => throw new ArgumentOutOfRangeException(nameof(conflict), conflict, "Unknown conflict case."),
        };
        await ExecuteAsync(connection,
            """
            INSERT OR REPLACE INTO file_entries
                (id, root_id, relative_path, path_key, parent_path_key, name, extension, entry_type, size_bytes,
                 created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status, revision)
            SELECT $id, $root_id, $name, $path_key, '', $name, extension, entry_type, size_bytes,
                   created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status, revision
            FROM file_entries WHERE id = 1;
            """,
            ("$id", id),
            ("$root_id", rootId),
            ("$name", name),
            ("$path_key", pathKey));
        if (conflict == "update-path-key")
        {
            Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "alpha"));
            await ExecuteAsync(connection,
                """
                UPDATE OR REPLACE file_entries
                SET relative_path = 'notes.txt', path_key = 'NOTES.TXT', name = 'notes.txt'
                WHERE id = 3;
                """);
        }

        Assert.Equal(1, await ScalarAsync<long>(connection, "SELECT count(*) FROM file_entries WHERE id <> 2;"));
        Assert.Equal(id, await ScalarAsync<long>(connection, "SELECT id FROM file_entries WHERE id <> 2;"));
        Assert.Equal(rootId, await ScalarAsync<long>(connection, "SELECT root_id FROM file_entries WHERE id <> 2;"));
        Assert.Equal(0, await ScalarAsync<long>(connection, "SELECT count(*) FROM file_contents WHERE file_id = 1;"));
        Assert.Empty(await FtsRowIdsAsync(connection, "alpha"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(connection, "control"));
        await AssertFtsIntegrityAsync(connection);
    }

    [Theory]
    [InlineData(true, "ready", "UPDATE file_entries SET entry_type = 'directory', size_bytes = 0 WHERE id = 1;")]
    [InlineData(true, "ready", "UPDATE file_entries SET is_deleted = 1, deleted_at = '2026-01-01T00:00:00.000Z' WHERE id = 1;")]
    [InlineData(true, "ready", "UPDATE file_entries SET indexing_status = 'pending' WHERE id = 1;")]
    [InlineData(true, "ready", "UPDATE file_entries SET extraction_status = 'pending' WHERE id = 1;")]
    [InlineData(false, "ready", null)]
    [InlineData(true, "offline", null)]
    [InlineData(true, "access_denied", null)]
    public async Task IneligibleFileCannotInsertContent(bool enabled, string rootStatus, string? entryChange)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        SqliteConnection connection = writer.Connection;
        await SeedIndexedFileAsync(connection, 1, enabled, rootStatus);
        await SeedIndexedFileAsync(connection, 2);
        await InsertContentAsync(connection, 2, "control");
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(connection, "control"));
        if (entryChange is not null)
        {
            await ExecuteAsync(connection, entryChange);
        }

        SqliteException rejected = await Assert.ThrowsAsync<SqliteException>(
            () => InsertContentAsync(connection, 1, "alpha"));

        Assert.Equal(1811, rejected.SqliteExtendedErrorCode);
        Assert.Contains("content requires a current authorized file revision", rejected.Message, StringComparison.Ordinal);
        Assert.Empty(await FtsRowIdsAsync(connection, "alpha"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(connection, "control"));
        await AssertFtsIntegrityAsync(connection);
    }

    [Fact]
    public async Task ConvertingFileToDirectoryInvalidatesOnlyItsFtsContent()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        SqliteConnection connection = writer.Connection;
        await SeedIndexedFileAsync(connection, 1);
        await SeedIndexedFileAsync(connection, 2);
        await InsertContentAsync(connection, 1, "alpha");
        await InsertContentAsync(connection, 2, "control");
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "alpha"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(connection, "control"));

        await ExecuteAsync(connection,
            "UPDATE file_entries SET entry_type = 'directory', size_bytes = 0, sha256 = NULL WHERE id = 1;");

        Assert.Equal(0, await ScalarAsync<long>(connection, "SELECT count(*) FROM file_contents WHERE file_id = 1;"));
        Assert.Empty(await FtsRowIdsAsync(connection, "alpha"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(connection, "control"));
        await AssertFtsIntegrityAsync(connection);
    }

    [Theory]
    [InlineData(false, "ready")]
    [InlineData(true, "access_denied")]
    [InlineData(true, "offline")]
    public async Task ContentUpdateCannotMoveAMatchToAnIneligibleRoot(bool enabled, string status)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await SqliteMigrationRunner.ApplyAsync(factory);
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        SqliteConnection connection = writer.Connection;
        await SeedIndexedFileAsync(connection, 1);
        await SeedIndexedFileAsync(connection, 2, enabled, status);
        await InsertContentAsync(connection, 1, "hello");

        SqliteException rejected = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteAsync(connection, "UPDATE file_contents SET file_id = 2 WHERE file_id = 1;"));

        Assert.Equal(1811, rejected.SqliteExtendedErrorCode); // SQLITE_CONSTRAINT_TRIGGER
        Assert.Equal(1, await ScalarAsync<long>(connection, "SELECT file_id FROM file_contents;"));
        Assert.Equal(new[] { 1L }, await FtsRowIdsAsync(connection, "hello"));
        await AssertFtsIntegrityAsync(connection);
    }

    [Fact]
    public void InitialMigrationChecksumIsImmutable()
    {
        const string resourceName = "LocalFileIntelligence.Storage.Migrations.0001_initial_schema.sql";
        using Stream migration = typeof(SqliteMigrationRunner).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded migration resource '{resourceName}' was not found.");

        Assert.Equal(
            "002e7056d0b1dce8eeb2b0c5d4160bc49285ee6228b141d584c8c5b8b34aba0b",
            Convert.ToHexStringLower(SHA256.HashData(migration)));
    }

    [Fact]
    public void DirectoryPagingMigrationChecksumIsImmutable()
    {
        const string resourceName = "LocalFileIntelligence.Storage.Migrations.0002_directory_paging.sql";
        using Stream migration = typeof(SqliteMigrationRunner).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded migration resource '{resourceName}' was not found.");

        Assert.Equal(
            "5ed09902d71c9fc6a43b602af539124829a597a94536fde9f7cb6d05dde9b378",
            Convert.ToHexStringLower(SHA256.HashData(migration)));
    }

    [Fact]
    public void OfflineContentMigrationChecksumIsImmutable()
    {
        const string resourceName = "LocalFileIntelligence.Storage.Migrations.0003_offline_content_invalidation.sql";
        using Stream migration = typeof(SqliteMigrationRunner).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded migration resource '{resourceName}' was not found.");

        Assert.Equal(
            "fb5f0ea2b3bb035ba314bf610c5b167448fc4f5223c32443d054ef2b9f4e80a0",
            Convert.ToHexStringLower(SHA256.HashData(migration)));
    }

    [Fact]
    public void FtsContentConsistencyMigrationChecksumIsImmutable()
    {
        using Stream migration = OpenEmbeddedMigration(4, "fts_content_consistency");
        Assert.Equal(
            "9f016c4654a2e3327750ea05c32ce6c6346182662381ee502d07aeb1a67ccf15",
            Convert.ToHexStringLower(SHA256.HashData(migration)));
    }

    [Fact]
    public async Task UpgradeCreatesBackupWithPreUpgradeContents()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        SqliteMigrationRunner.SqliteMigrationDefinition[] initial = [Migration(1, "one", "CREATE TABLE data_v1 (value TEXT);")];
        SqliteMigrationRunner.SqliteMigrationDefinition[] upgraded =
        [
            initial[0],
            Migration(2, "two", "CREATE TABLE data_v2 (value TEXT);"),
        ];

        await SqliteMigrationRunner.ApplyAsync(factory, initial);
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await ExecuteAsync(writer.Connection, "INSERT INTO data_v1 VALUES ('before-upgrade');");
        }

        await SqliteMigrationRunner.ApplyAsync(factory, upgraded);

        string backupPath = Assert.Single(Directory.GetFiles(directory.Path, "index.db.pre-upgrade-1-to-2-*.bak"));
        await using SqliteConnection backup = new(new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        await backup.OpenAsync();
        Assert.Equal("before-upgrade", await ScalarAsync<string>(backup, "SELECT value FROM data_v1;"));
        Assert.Equal(1, await ScalarAsync<long>(backup, "SELECT count(*) FROM schema_migrations;"));
        Assert.Equal(0, await ScalarAsync<long>(backup, "SELECT count(*) FROM sqlite_master WHERE name = 'data_v2';"));
    }

    [SqliteConnectionFactoryTests.WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task UpgradeBackupHasRestrictedAclWhenDirectoryDoesNotInheritPermissions()
    {
        using TemporaryDirectory directory = new();
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier owner = identity.User
            ?? throw new InvalidOperationException("The current Windows owner SID could not be determined.");
        DirectorySecurity directorySecurity = new();
        directorySecurity.SetOwner(owner);
        directorySecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (SecurityIdentifier sid in new[]
                 {
                     owner,
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                 })
        {
            directorySecurity.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        new DirectoryInfo(directory.Path).SetAccessControl(directorySecurity);
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        SqliteMigrationRunner.SqliteMigrationDefinition[] migrations =
        [
            Migration(1, "one", "CREATE TABLE data_v1 (value TEXT);"),
            Migration(2, "two", "CREATE TABLE data_v2 (value TEXT);"),
        ];

        await SqliteMigrationRunner.ApplyAsync(factory, [migrations[0]]);
        await SqliteMigrationRunner.ApplyAsync(factory, migrations);

        string backupPath = Assert.Single(Directory.GetFiles(directory.Path, "index.db.pre-upgrade-1-to-2-*.bak"));
        FileSecurity backupSecurity = new FileInfo(backupPath).GetAccessControl(
            AccessControlSections.Owner | AccessControlSections.Access);
        Assert.True(backupSecurity.AreAccessRulesProtected);
        SqliteStorageGuard.VerifyRestrictedAccess(backupSecurity, owner, identity.Owner);
    }

    [Fact]
    public async Task FailedMigrationRollsBackAndCanBeReopened()
    {
        using TemporaryDirectory directory = new();
        SqliteMigrationRunner.SqliteMigrationDefinition initialMigration =
            Migration(1, "one", "CREATE TABLE data_v1 (value TEXT);");
        SqliteMigrationRunner.SqliteMigrationDefinition failedMigration =
            Migration(2, "two", "CREATE TABLE data_v2 (value TEXT); INSERT INTO missing_table VALUES (1);");

        using (SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path))
        {
            await SqliteMigrationRunner.ApplyAsync(factory, [initialMigration]);
            await Assert.ThrowsAsync<SqliteException>(
                () => SqliteMigrationRunner.ApplyAsync(factory, [initialMigration, failedMigration]));
        }

        using (SqliteConnectionFactory reopened = await SqliteConnectionFactory.CreateAsync(directory.Path))
        {
            await SqliteMigrationRunner.ApplyAsync(reopened, [initialMigration]);
            await using SqliteConnectionLease lease = await reopened.OpenReaderAsync();
            Assert.Equal(1, await ScalarAsync<long>(lease.Connection, "SELECT count(*) FROM schema_migrations;"));
            Assert.Equal(0, await ScalarAsync<long>(
                lease.Connection,
                "SELECT count(*) FROM sqlite_master WHERE name = 'data_v2';"));
        }

        Assert.Single(Directory.GetFiles(directory.Path, "index.db.pre-upgrade-1-to-2-*.bak"));
    }

    [Theory]
    [InlineData("version-gap")]
    [InlineData("out-of-order")]
    [InlineData("duplicate-name")]
    [InlineData("blank-sql")]
    [InlineData("empty-list")]
    public async Task RejectsInvalidMigrationCatalogBeforeTouchingDatabase(string invalidCase)
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        SqliteMigrationRunner.SqliteMigrationDefinition[] migrations = invalidCase switch
        {
            "version-gap" =>
            [
                Migration(1, "one", "CREATE TABLE data_v1 (value TEXT);"),
                Migration(3, "three", "CREATE TABLE data_v3 (value TEXT);"),
            ],
            "out-of-order" =>
            [
                Migration(2, "two", "CREATE TABLE data_v2 (value TEXT);"),
                Migration(1, "one", "CREATE TABLE data_v1 (value TEXT);"),
            ],
            "duplicate-name" =>
            [
                Migration(1, "same", "CREATE TABLE data_v1 (value TEXT);"),
                Migration(2, "same", "CREATE TABLE data_v2 (value TEXT);"),
            ],
            "blank-sql" => [Migration(1, "one", " ")],
            "empty-list" => [],
            _ => throw new ArgumentOutOfRangeException(nameof(invalidCase), invalidCase, "Unknown catalog case."),
        };

        await Assert.ThrowsAsync<ArgumentException>(() => SqliteMigrationRunner.ApplyAsync(factory, migrations));

        await using SqliteConnectionLease reader = await factory.OpenReaderAsync();
        Assert.Empty(await GetSchemaObjectsAsync(reader.Connection));
    }

    [Fact]
    public async Task RejectsAppliedLedgerVersionGapWithoutChangingDatabase()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        SqliteMigrationRunner.SqliteMigrationDefinition[] migrations =
        [
            Migration(1, "one", "CREATE TABLE data_v1 (value TEXT);"),
            Migration(2, "two", "CREATE TABLE data_v2 (value TEXT);"),
            Migration(3, "three", "CREATE TABLE data_v3 (value TEXT);"),
        ];
        await SqliteMigrationRunner.ApplyAsync(factory, [migrations[0]]);
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await ExecuteAsync(writer.Connection, "INSERT INTO data_v1 VALUES ('before-upgrade');");
            await using SqliteCommand insert = writer.Connection.CreateCommand();
            insert.CommandText =
                """
                INSERT INTO schema_migrations (version, name, sha256, applied_at)
                VALUES (3, $name, $sha256, '2026-01-01T00:00:00.000Z');
                """;
            insert.Parameters.AddWithValue("$name", migrations[2].Name);
            insert.Parameters.AddWithValue("$sha256", Checksum(migrations[2].Sql));
            await insert.ExecuteNonQueryAsync();
        }

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SqliteMigrationRunner.ApplyAsync(factory, migrations));

        Assert.Contains("version gap", exception.Message, StringComparison.Ordinal);
        await using SqliteConnectionLease reader = await factory.OpenReaderAsync();
        Assert.Equal(2, await ScalarAsync<long>(reader.Connection, "SELECT count(*) FROM schema_migrations;"));
        Assert.Equal("before-upgrade", await ScalarAsync<string>(reader.Connection, "SELECT value FROM data_v1;"));
        Assert.Equal(0, await ScalarAsync<long>(
            reader.Connection,
            "SELECT count(*) FROM sqlite_master WHERE name IN ('data_v2', 'data_v3');"));
        Assert.Empty(Directory.GetFiles(directory.Path, "*.bak"));
    }

    [Fact]
    public async Task FailedLaterMigrationRollsBackWholeUpgradeAndCanRetry()
    {
        using TemporaryDirectory directory = new();
        SqliteMigrationRunner.SqliteMigrationDefinition[] upgrade = UpgradeMigrations(
            "CREATE TABLE data_v3 (value TEXT); INSERT INTO missing_table VALUES (1);");
        int migrationSqlCompletions = 0;

        using (SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path))
        {
            await ApplyInitialUpgradeFixtureAsync(factory, upgrade[0]);
            await Assert.ThrowsAsync<SqliteException>(
                () => SqliteMigrationRunner.ApplyAsync(
                    factory,
                    upgrade,
                    afterMigrationSql: _ =>
                    {
                        migrationSqlCompletions++;
                        return Task.CompletedTask;
                    }));
        }

        Assert.Equal(1, migrationSqlCompletions);
        await AssertUpgradeRolledBackAndRetryAsync(
            directory.Path,
            UpgradeMigrations("CREATE TABLE data_v3 (value TEXT); INSERT INTO data_v3 VALUES ('v3');"));
    }

    [Fact]
    public async Task CancellationDuringMigrationRollsBackWholeUpgradeAndCanRetry()
    {
        using TemporaryDirectory directory = new();
        SqliteMigrationRunner.SqliteMigrationDefinition[] upgrade = UpgradeMigrations(
            "CREATE TABLE data_v3 (value TEXT); INSERT INTO data_v3 VALUES ('v3');");
        using CancellationTokenSource cancellation = new();
        int migrationSqlCompletions = 0;

        using (SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path))
        {
            await ApplyInitialUpgradeFixtureAsync(factory, upgrade[0]);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => SqliteMigrationRunner.ApplyAsync(
                    factory,
                    upgrade,
                    cancellation.Token,
                    afterMigrationSql: _ =>
                    {
                        if (++migrationSqlCompletions == 2)
                        {
                            cancellation.Cancel();
                        }

                        return Task.CompletedTask;
                    }));
        }

        Assert.Equal(2, migrationSqlCompletions);
        await AssertUpgradeRolledBackAndRetryAsync(directory.Path, upgrade);
    }

    [Fact]
    public async Task BackupFailureRemovesPartialFileAndCanRetry()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        SqliteMigrationRunner.SqliteMigrationDefinition first = Migration(
            1,
            "one",
            """
            CREATE TABLE data_v1 (value BLOB);
            WITH RECURSIVE sequence(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM sequence WHERE n < 200)
            INSERT INTO data_v1 SELECT zeroblob(4000) FROM sequence;
            """);
        SqliteMigrationRunner.SqliteMigrationDefinition second = Migration(2, "two", "CREATE TABLE data_v2 (value TEXT);");
        await SqliteMigrationRunner.ApplyAsync(factory, [first]);

        await Assert.ThrowsAsync<IOException>(
            () => SqliteMigrationRunner.ApplyAsync(
                factory,
                [first, second],
                afterBackupStep: _ => throw new IOException("Simulated backup write failure.")));

        Assert.Empty(Directory.GetFiles(directory.Path, "*.bak"));
        await using (SqliteConnectionLease reader = await factory.OpenReaderAsync())
        {
            Assert.Equal(1, await ScalarAsync<long>(reader.Connection, "SELECT count(*) FROM schema_migrations;"));
            Assert.Equal(200, await ScalarAsync<long>(reader.Connection, "SELECT count(*) FROM data_v1;"));
            Assert.Equal(0, await ScalarAsync<long>(
                reader.Connection,
                "SELECT count(*) FROM sqlite_master WHERE name = 'data_v2';"));
        }

        await SqliteMigrationRunner.ApplyAsync(factory, [first, second]);

        Assert.Single(Directory.GetFiles(directory.Path, "index.db.pre-upgrade-1-to-2-*.bak"));
        await using SqliteConnectionLease upgraded = await factory.OpenReaderAsync();
        Assert.Equal(2, await ScalarAsync<long>(upgraded.Connection, "SELECT count(*) FROM schema_migrations;"));
    }

    [Fact]
    public async Task RejectsChangedChecksumAndUnsupportedNewerSchemaWithoutDeletingDatabase()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        SqliteMigrationRunner.SqliteMigrationDefinition initial = Migration(1, "one", "CREATE TABLE data_v1 (value TEXT);");
        SqliteMigrationRunner.SqliteMigrationDefinition changed = Migration(1, "one", "CREATE TABLE data_v1 (value INTEGER);");
        SqliteMigrationRunner.SqliteMigrationDefinition second = Migration(2, "two", "CREATE TABLE data_v2 (value TEXT);");

        await SqliteMigrationRunner.ApplyAsync(factory, [initial]);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => SqliteMigrationRunner.ApplyAsync(factory, [changed]));
        await SqliteMigrationRunner.ApplyAsync(factory, [initial, second]);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => SqliteMigrationRunner.ApplyAsync(factory, [initial]));

        Assert.True(File.Exists(factory.DatabasePath));
        await using SqliteConnectionLease lease = await factory.OpenReaderAsync();
        Assert.Equal(2, await ScalarAsync<long>(lease.Connection, "SELECT count(*) FROM schema_migrations;"));
        Assert.Equal(1, await ScalarAsync<long>(
            lease.Connection,
            "SELECT count(*) FROM sqlite_master WHERE name = 'data_v2';"));
    }

    [Fact]
    public async Task RejectsUnknownExistingSchemaWithoutDeletingIt()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await ExecuteAsync(writer.Connection, "CREATE TABLE sqliteX (value TEXT);");
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => SqliteMigrationRunner.ApplyAsync(factory));

        await using SqliteConnectionLease reader = await factory.OpenReaderAsync();
        Assert.Equal(1, await ScalarAsync<long>(
            reader.Connection,
            "SELECT count(*) FROM sqlite_master WHERE name = 'sqliteX';"));
    }

    [Fact]
    public async Task RejectsLiteralSqlitePrefixNearMatchWithEmptyLedger()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await ExecuteAsync(
                writer.Connection,
                """
                CREATE TABLE schema_migrations (
                    version INTEGER PRIMARY KEY CHECK (version > 0),
                    name TEXT NOT NULL UNIQUE,
                    sha256 TEXT NOT NULL CHECK (length(sha256) = 64),
                    applied_at TEXT NOT NULL CHECK (applied_at GLOB '????-??-??T??:??:??.???Z')
                ) STRICT;
                CREATE TABLE sqliteX (value TEXT);
                """);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => SqliteMigrationRunner.ApplyAsync(factory));

        await using SqliteConnectionLease reader = await factory.OpenReaderAsync();
        Assert.Equal(1, await ScalarAsync<long>(
            reader.Connection,
            "SELECT count(*) FROM sqlite_master WHERE name = 'sqliteX';"));
    }

    [Fact]
    public async Task RefusesMalformedDatabaseWithoutDeletingIt()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await using (SqliteConnectionLease writer = await factory.OpenWriterAsync())
        {
            await ExecuteAsync(
                writer.Connection,
                """
                CREATE TABLE malformed (value TEXT);
                PRAGMA writable_schema=ON;
                UPDATE sqlite_master SET sql = 'CREATE TABLE malformed(' WHERE name = 'malformed';
                PRAGMA writable_schema=OFF;
                """);
        }

        await Assert.ThrowsAnyAsync<SqliteException>(() => SqliteMigrationRunner.ApplyAsync(factory));

        Assert.True(File.Exists(factory.DatabasePath));
        Assert.True(new FileInfo(factory.DatabasePath).Length > 0);
    }

    [Fact]
    public async Task ProcessCrashDuringMigrationRecoversOnReopen()
    {
        using TemporaryDirectory directory = new();
        SqliteMigrationRunner.SqliteMigrationDefinition first = Migration(
            1,
            "one",
            "CREATE TABLE data_v1 (value TEXT); INSERT INTO data_v1 VALUES ('preserved');");
        SqliteMigrationRunner.SqliteMigrationDefinition second = Migration(2, "two", "CREATE TABLE data_v2 (value TEXT);");
        using (SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path))
        {
            await SqliteMigrationRunner.ApplyAsync(factory, [first]);
        }

        string markerPath = Path.Combine(directory.Path, "migration-ready");
        using Process child = StartCrashHelper(directory.Path, markerPath);
        Task<string> standardOutput = child.StandardOutput.ReadToEndAsync();
        Task<string> standardError = child.StandardError.ReadToEndAsync();
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(markerPath) && !child.HasExited && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        if (!File.Exists(markerPath))
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }

            string output = await standardOutput;
            string error = await standardError;
            throw new InvalidOperationException(
                $"Migration crash helper did not reach its transaction. stdout: {output} stderr: {error}");
        }

        int helperProcessId = int.Parse(
            await File.ReadAllTextAsync(markerPath),
            System.Globalization.CultureInfo.InvariantCulture);
        using Process helper = Process.GetProcessById(helperProcessId);
        child.Kill(entireProcessTree: true);
        await child.WaitForExitAsync();
        await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        _ = await standardOutput;
        _ = await standardError;

        using SqliteConnectionFactory reopened = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await using (SqliteConnectionLease recovered = await reopened.OpenReaderAsync())
        {
            Assert.Equal(1, await ScalarAsync<long>(
                recovered.Connection,
                "SELECT count(*) FROM schema_migrations;"));
            Assert.Equal("preserved", await ScalarAsync<string>(
                recovered.Connection,
                "SELECT value FROM data_v1;"));
            Assert.Equal(0, await ScalarAsync<long>(
                recovered.Connection,
                "SELECT count(*) FROM sqlite_master WHERE name = 'data_v2';"));
        }

        await SqliteMigrationRunner.ApplyAsync(reopened, [first, second]);
        await using SqliteConnectionLease reader = await reopened.OpenReaderAsync();
        Assert.Equal(2, await ScalarAsync<long>(reader.Connection, "SELECT count(*) FROM schema_migrations;"));
        Assert.Equal("preserved", await ScalarAsync<string>(reader.Connection, "SELECT value FROM data_v1;"));
        Assert.Equal(1, await ScalarAsync<long>(
            reader.Connection,
            "SELECT count(*) FROM sqlite_master WHERE name = 'data_v2';"));
    }

    [Fact]
    public async Task MigrationCrashHelper()
    {
        string? directory = Environment.GetEnvironmentVariable("LFI_MIGRATION_CRASH_DIRECTORY");
        string? markerPath = Environment.GetEnvironmentVariable("LFI_MIGRATION_CRASH_MARKER");
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(markerPath))
        {
            return;
        }

        SqliteMigrationRunner.SqliteMigrationDefinition first = Migration(
            1,
            "one",
            "CREATE TABLE data_v1 (value TEXT); INSERT INTO data_v1 VALUES ('preserved');");
        SqliteMigrationRunner.SqliteMigrationDefinition second = Migration(2, "two", "CREATE TABLE data_v2 (value TEXT);");
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory);
        await SqliteMigrationRunner.ApplyAsync(
            factory,
            [first, second],
            afterMigrationSql: async cancellationToken =>
            {
                string temporaryMarkerPath = markerPath + ".tmp";
                await File.WriteAllTextAsync(
                    temporaryMarkerPath,
                    Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    cancellationToken);
                File.Move(temporaryMarkerPath, markerPath);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            });
    }

    [Fact]
    public async Task ConcurrentMigrationFailsOnDatabaseWriteLockAndCanRetry()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory lockFactory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        using SqliteConnectionFactory migrationFactory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await using SqliteConnectionLease lockLease = await lockFactory.OpenWriterAsync();
        using SqliteTransaction transaction = lockLease.Connection.BeginTransaction(deferred: false);

        await Assert.ThrowsAsync<SqliteException>(() => SqliteMigrationRunner.ApplyAsync(migrationFactory));

        transaction.Rollback();
        await SqliteMigrationRunner.ApplyAsync(migrationFactory);
    }

    [Fact]
    public async Task OverlappingMigrationsInOneFactoryFailImmediately()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await AssertOverlappingMigrationFailsAsync(factory, factory);
    }

    [Fact]
    public async Task OverlappingMigrationsAcrossFactoriesFailImmediately()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory firstFactory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        using SqliteConnectionFactory secondFactory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await AssertOverlappingMigrationFailsAsync(firstFactory, secondFactory);
    }

    [Fact]
    public async Task CancellingBackupRemovesPartialFileAndReleasesWriterLease()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        SqliteMigrationRunner.SqliteMigrationDefinition first = Migration(
            1,
            "one",
            """
            CREATE TABLE data_v1 (value BLOB);
            WITH RECURSIVE sequence(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM sequence WHERE n < 200)
            INSERT INTO data_v1 SELECT zeroblob(4000) FROM sequence;
            """);
        SqliteMigrationRunner.SqliteMigrationDefinition second = Migration(2, "two", "CREATE TABLE data_v2 (value TEXT);");
        await SqliteMigrationRunner.ApplyAsync(factory, [first]);
        using CancellationTokenSource cancellation = new();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => SqliteMigrationRunner.ApplyAsync(
                factory,
                [first, second],
                cancellation.Token,
                afterBackupStep: _ =>
                {
                    cancellation.Cancel();
                    return Task.CompletedTask;
                }));

        Assert.Empty(Directory.GetFiles(directory.Path, "index.db.pre-upgrade-1-to-2-*.bak"));
        await SqliteMigrationRunner.ApplyAsync(factory, [first, second]);
    }

    [Fact]
    public async Task WaitingForWriterLeaseHonorsCancellation()
    {
        using TemporaryDirectory directory = new();
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(directory.Path);
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        using CancellationTokenSource cancellation = new();
        Task migration = SqliteMigrationRunner.ApplyAsync(factory, cancellationToken: cancellation.Token);

        Assert.False(migration.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => migration);
    }

    private static SqliteMigrationRunner.SqliteMigrationDefinition Migration(int version, string name, string sql)
    {
        return new SqliteMigrationRunner.SqliteMigrationDefinition(version, name, sql);
    }

    private static string Checksum(string sql)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
    }

    private static SqliteMigrationRunner.SqliteMigrationDefinition[] UpgradeMigrations(string thirdMigrationSql)
    {
        return
        [
            Migration(1, "one", "CREATE TABLE data_v1 (value TEXT);"),
            Migration(
                2,
                "two",
                """
                CREATE TABLE data_v2 (value TEXT);
                INSERT INTO data_v2 VALUES ('v2');
                UPDATE data_v1 SET value = 'changed-by-v2';
                """),
            Migration(3, "three", thirdMigrationSql),
        ];
    }

    private static async Task ApplyInitialUpgradeFixtureAsync(
        SqliteConnectionFactory factory,
        SqliteMigrationRunner.SqliteMigrationDefinition initialMigration)
    {
        await SqliteMigrationRunner.ApplyAsync(factory, [initialMigration]);
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        await ExecuteAsync(writer.Connection, "INSERT INTO data_v1 VALUES ('before-upgrade');");
    }

    private static async Task AssertUpgradeRolledBackAndRetryAsync(
        string directoryPath,
        SqliteMigrationRunner.SqliteMigrationDefinition[] retryMigrations)
    {
        using SqliteConnectionFactory reopened = await SqliteConnectionFactory.CreateAsync(directoryPath);
        Assert.True(File.Exists(reopened.DatabasePath));
        await using (SqliteConnectionLease reader = await reopened.OpenReaderAsync())
        {
            await AssertInitialUpgradeStateAsync(reader.Connection);
        }

        string backupPath = Assert.Single(Directory.GetFiles(directoryPath, "index.db.pre-upgrade-1-to-3-*.bak"));
        await using (SqliteConnection backup = new(new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString()))
        {
            await backup.OpenAsync();
            await AssertInitialUpgradeStateAsync(backup);
        }

        await SqliteMigrationRunner.ApplyAsync(reopened, retryMigrations);

        await using SqliteConnectionLease upgraded = await reopened.OpenReaderAsync();
        Assert.Equal(3, await ScalarAsync<long>(upgraded.Connection, "SELECT count(*) FROM schema_migrations;"));
        Assert.Equal("changed-by-v2", await ScalarAsync<string>(upgraded.Connection, "SELECT value FROM data_v1;"));
        Assert.Equal("v3", await ScalarAsync<string>(upgraded.Connection, "SELECT value FROM data_v3;"));
    }

    private static async Task AssertInitialUpgradeStateAsync(SqliteConnection connection)
    {
        Assert.Equal(1, await ScalarAsync<long>(connection, "SELECT count(*) FROM schema_migrations;"));
        Assert.Equal("before-upgrade", await ScalarAsync<string>(connection, "SELECT value FROM data_v1;"));
        Assert.Equal(0, await ScalarAsync<long>(
            connection,
            "SELECT count(*) FROM sqlite_master WHERE name IN ('data_v2', 'data_v3');"));
    }

    private static Process StartCrashHelper(string directory, string markerPath)
    {
        ProcessStartInfo startInfo = new("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("vstest");
        startInfo.ArgumentList.Add(typeof(SqliteMigrationRunnerTests).Assembly.Location);
        startInfo.ArgumentList.Add(
            "--TestCaseFilter:FullyQualifiedName~LocalFileIntelligence.IntegrationTests.SqliteMigrationRunnerTests.MigrationCrashHelper");
        startInfo.Environment["LFI_MIGRATION_CRASH_DIRECTORY"] = directory;
        startInfo.Environment["LFI_MIGRATION_CRASH_MARKER"] = markerPath;
        return Process.Start(startInfo)
            ?? throw new InvalidOperationException("The migration crash helper process could not be started.");
    }

    private static async Task AssertOverlappingMigrationFailsAsync(
        SqliteConnectionFactory firstFactory,
        SqliteConnectionFactory secondFactory)
    {
        SqliteMigrationRunner.SqliteMigrationDefinition migration =
            Migration(1, "one", "CREATE TABLE data_v1 (value TEXT);");
        TaskCompletionSource<bool> migrationReachedSql = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> continueMigration = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task firstMigration = SqliteMigrationRunner.ApplyAsync(
            firstFactory,
            [migration],
            afterMigrationSql: async cancellationToken =>
            {
                migrationReachedSql.TrySetResult(true);
                await continueMigration.Task.WaitAsync(cancellationToken);
            });
        await migrationReachedSql.Task.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqliteMigrationRunner.ApplyAsync(secondFactory, [migration]));
        }
        finally
        {
            continueMigration.TrySetResult(true);
        }

        await firstMigration.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task<(string Type, string Name, string? Sql)[]> GetSchemaObjectsAsync(SqliteConnection connection)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT type, name, sql FROM sqlite_master
            WHERE substr(name, 1, 7) <> 'sqlite_'
            ORDER BY type, name;
            """;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        List<(string Type, string Name, string? Sql)> objects = [];
        while (await reader.ReadAsync())
        {
            string? normalizedSql = reader.IsDBNull(2) ? null : Regex.Replace(reader.GetString(2), @"\s+", " ").Trim();
            objects.Add((reader.GetString(0), reader.GetString(1), normalizedSql));
        }

        return objects.ToArray();
    }

    private static async Task<T> ScalarAsync<T>(SqliteConnection connection, string sql)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        object? value = await command.ExecuteScalarAsync();
        object converted = Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture)
            ?? throw new InvalidOperationException("SQLite returned no value for a required test assertion.");
        return (T)converted;
    }

    private static async Task<SqliteMigrationRunner.SqliteMigrationDefinition[]> LoadPhaseOneMigrationsAsync()
    {
        return
        [
            await LoadEmbeddedMigrationAsync(1, "initial_schema"),
            await LoadEmbeddedMigrationAsync(2, "directory_paging"),
            await LoadEmbeddedMigrationAsync(3, "offline_content_invalidation"),
            await LoadEmbeddedMigrationAsync(4, "fts_content_consistency"),
        ];
    }

    private static async Task<SqliteMigrationRunner.SqliteMigrationDefinition[]> LoadMigrationsThroughDigestPurgeAsync() =>
        [.. await LoadPhaseOneMigrationsAsync(), await LoadEmbeddedMigrationAsync(5, "root_digest_invalidation")];

    internal static async Task<SqliteMigrationRunner.SqliteMigrationDefinition> LoadEmbeddedMigrationAsync(int version, string name)
    {
        using Stream stream = OpenEmbeddedMigration(version, name);
        using StreamReader reader = new(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        return Migration(version, name, await reader.ReadToEndAsync());
    }

    private static Stream OpenEmbeddedMigration(int version, string name)
    {
        string resourceName = $"LocalFileIntelligence.Storage.Migrations.{version:D4}_{name}.sql";
        return typeof(SqliteMigrationRunner).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded migration resource '{resourceName}' was not found.");
    }

    private static async Task SeedOfflineUpgradeAsync(
        SqliteConnectionFactory factory,
        SqliteMigrationRunner.SqliteMigrationDefinition initialMigration)
    {
        await SqliteMigrationRunner.ApplyAsync(factory, [initialMigration]);
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        await SeedIndexedFileAsync(writer.Connection, 1);
        await SeedIndexedFileAsync(writer.Connection, 2);
        await InsertContentAsync(writer.Connection, 1, "former");
        await InsertContentAsync(writer.Connection, 2, "current");
        await ExecuteAsync(writer.Connection, "UPDATE index_roots SET status = 'offline' WHERE id = 1;");
    }

    private static async Task AssertFtsUpgradeStateAsync(SqliteConnectionFactory factory, bool upgraded)
    {
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        SqliteConnection connection = writer.Connection;
        long[] former = upgraded ? [] : [1];
        Assert.Equal(former, await FtsRowIdsAsync(connection, "former"));
        Assert.Equal(new[] { 2L }, await FtsRowIdsAsync(connection, "current"));
        Assert.Equal(upgraded ? 3 : 0, await ScalarAsync<long>(connection,
            """
            SELECT count(*) FROM sqlite_master
            WHERE type = 'trigger' AND name IN (
                'content_insert_requires_absent_row', 'content_file_id_immutable', 'entry_root_id_immutable');
            """));
        await AssertFtsIntegrityAsync(connection);
    }

    private static Task InsertContentAsync(
        SqliteConnection connection,
        int fileId,
        string text,
        string insert = "INSERT",
        string conflictClause = "")
    {
        return ExecuteAsync(
            connection,
            $"{insert} {ContentInsertValues} {conflictClause};",
            ("$file_id", fileId),
            ("$text", text),
            ("$length", text.Length));
    }

    private static async Task SeedIndexedFileAsync(SqliteConnection connection, int id, bool enabled = true, string status = "ready")
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO index_roots (id, path, path_key, display_name, enabled, status, volume_identity,
                                     directory_identity, created_at, updated_at)
            VALUES ($id, 'C:\Synthetic' || $id, 'C:\SYNTHETIC' || $id, 'Synthetic root', $enabled, $status,
                    'volume-1', 'directory-' || $id, $time, $time);
            INSERT INTO file_entries (id, root_id, relative_path, path_key, parent_path_key, name, extension,
                                      entry_type, size_bytes, created_at_fs, modified_at_fs, last_seen_at,
                                      extraction_status, indexing_status)
            VALUES ($id, $id, 'notes.txt', 'NOTES.TXT', '', 'notes.txt', '.txt', 'file', 17,
                    $time, $time, $time, 'extracted', 'indexed');
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$enabled", enabled);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$time", "2026-01-01T00:00:00.000Z");
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Path = System.IO.Path.Combine(localData, $"lfi-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}
