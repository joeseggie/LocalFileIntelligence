using System.Diagnostics;
using System.Security.Cryptography;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WindowsEnrolledTreeReaderTests
{
    [MetadataPerformanceFact]
    public async Task MeasureNoChangePeriodicReconciliation()
    {
        const int fileCount = 100_000;
        Directory.CreateDirectory(Selected);
        for (int i = 0; i < fileCount; i++)
        {
            using FileStream file = File.Create(Path.Combine(Selected, $"synthetic-{i:D6}.bin"));
        }

        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        SqliteScanRunRepository scans = new(database);
        SqliteFileEntryRepository entries = new(database);
        IndexRoot root = await EnrollEnabledAsync(roots);
        WindowsEnrolledTreeReader reader = new();
        await SeedUnchangedInventoryAsync(database, scans, root, reader, fileCount);

        TimeProvider clock = TimeProvider.System;
        SqliteIndexJobRepository jobs = new(database, clock);
        RootScanRunner runner = new(scans, new(new(roots, reader, clock), entries, clock), clock);
        WindowsVerifiedPathReader pathReader = new();
        RootReconciliationObservation result = default;
        RootReconciliationProcessor processor = new(roots, jobs, jobs, scans, runner, _ => false, _ => null,
            clock, new SqliteLocalSettingsRepository(database), [],
            observation => { if (observation.Event == RootReconciliationEvent.Result) { result = observation; } },
            () => { });
        string wal = database.DatabasePath + "-wal";
        long baseline = WalSize();
        using CancellationTokenSource sampleStop = new();
        Stopwatch elapsed = Stopwatch.StartNew();
        Task<long> sample = SampleWalAsync(sampleStop.Token);
        long peak;
        try
        {
            Assert.True(await processor.TryRunTurnAsync(false,
                (current, token) => Task.FromResult(pathReader.ProbeRoot(current, token)), (_, _) => { }, default));
        }
        finally
        {
            elapsed.Stop();
            await sampleStop.CancelAsync();
            peak = await sample;
        }

        long final = WalSize();
        ScanRunSnapshot runtime = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
        Assert.Equal(ScanType.Reconciliation, runtime.Type);
        Assert.Equal(result.CorrelationId, runtime.CorrelationId);
        await using SqliteConnectionLease snapshot = await database.OpenReaderAsync();
        await using var counts = snapshot.Connection.CreateCommand();
        counts.CommandText =
            """
            SELECT count(*) FILTER (WHERE last_seen_generation = $generation),
                   count(*) FILTER (WHERE is_deleted = 1 OR revision <> 1)
            FROM file_entries WHERE root_id = $root;
            """;
        counts.Parameters.AddWithValue("$generation", runtime.Generation);
        counts.Parameters.AddWithValue("$root", root.Id);
        await using var rows = await counts.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        long observed = rows.GetInt64(0);
        Assert.Equal(runtime.Progress.FilesProcessed, observed);
        Assert.Equal(0, rows.GetInt64(1));
        if (runtime.VerifiedEnd)
        {
            Assert.Equal(fileCount, observed);
            Assert.True(result.HashCoverageComplete);
        }
        else
        {
            Assert.Equal(ScanTerminalReason.Deadline, runtime.Reason);
            Assert.InRange(observed, 1, fileCount);
        }

        output.WriteLine($"Periodic reconciliation (100,000 unchanged NTFS files): {elapsed.Elapsed.TotalSeconds:F2} s, "
            + $"{observed} committed observations, {runtime.ReasonCode ?? "verified"}, "
            + $"WAL bytes baseline={baseline}, peak={Math.Max(peak, final)}, final={final} (50 ms samples).");

        long WalSize()
        {
            FileInfo info = new(wal);
            return info.Exists ? info.Length : 0;
        }

        async Task<long> SampleWalAsync(CancellationToken token)
        {
            long max = baseline;
            using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(50));
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    max = Math.Max(max, WalSize());
                }
            }
            catch (OperationCanceledException error) when (error.CancellationToken == token)
            {
            }

            return max;
        }
    }

    private static async Task SeedUnchangedInventoryAsync(SqliteConnectionFactory database, SqliteScanRunRepository scans,
        IndexRoot root, IEnrolledTreeReader reader, int fileCount)
    {
        using CancellationTokenSource budget = new(RootScanRunner.RootBudget);
        CancellationToken token = budget.Token;
        DateTimeOffset previous = DateTimeOffset.UtcNow.AddHours(-1);
        string stamp = UtcTimestamp.Format(previous);
        ScanRun run = await scans.StartAsync(root.Id, ScanType.Initial, previous, token);
        await using SqliteConnectionLease writer = await database.OpenWriterAsync(token);
        await using SqliteTransaction tx = writer.Connection.BeginTransaction();
        await using SqliteCommand insert = writer.Connection.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText =
            """
            INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, extension, entry_type,
                size_bytes, created_at_fs, modified_at_fs, last_seen_at, volume_file_identity, extraction_status,
                indexing_status, last_seen_generation, ntfs_change_time_ticks, sha256)
            VALUES ($root, $name, $key, '', $name, '.bin', 'file', 0, $created, $modified, $stamp,
                $identity, 'pending', 'pending', $generation, $change, $digest);
            """;
        insert.Parameters.AddWithValue("$root", root.Id);
        insert.Parameters.AddWithValue("$stamp", stamp);
        insert.Parameters.AddWithValue("$generation", run.Generation);
        insert.Parameters.AddWithValue("$digest", Convert.ToHexStringLower(SHA256.HashData(ReadOnlySpan<byte>.Empty)));
        SqliteParameter name = insert.Parameters.Add("$name", SqliteType.Text);
        SqliteParameter key = insert.Parameters.Add("$key", SqliteType.Text);
        SqliteParameter created = insert.Parameters.Add("$created", SqliteType.Text);
        SqliteParameter modified = insert.Parameters.Add("$modified", SqliteType.Text);
        SqliteParameter identity = insert.Parameters.Add("$identity", SqliteType.Text);
        SqliteParameter change = insert.Parameters.Add("$change", SqliteType.Integer);
        insert.Prepare();

        // Bulk-seed exact metadata outside the measurement, without timing a second set of per-file commits.
        int count = 0;
        using (IEnrolledTreeCursor cursor = reader.Open(root, EmptyExclusions(root), RootEnumerationLimits.MaximumDepth,
            RootEnumerationMode.Metadata))
        {
            while (cursor.TryReadNext(out RootEnumerationRecord? record, token))
            {
                VerifiedRootMetadata file = Assert.IsType<RootEnumerationRecord.VerifiedEntry>(record).Metadata;
                Assert.Equal(IndexEntryType.File, file.EntryType);
                Assert.Equal(0, file.SizeBytes);
                name.Value = file.RelativePath;
                key.Value = IndexEntryPath.NormalizeKey(file.RelativePath);
                created.Value = UtcTimestamp.Format(file.CreatedAtFs);
                modified.Value = UtcTimestamp.Format(file.ModifiedAtFs);
                identity.Value = file.VolumeFileIdentity;
                change.Value = Assert.IsType<long>(file.NtfsChangeTimeTicks);
                await insert.ExecuteNonQueryAsync(token);
                count++;
            }

            Assert.Null(cursor.RecheckRoot(token));
        }

        Assert.Equal(fileCount, count);
        await using SqliteCommand finish = writer.Connection.CreateCommand();
        finish.Transaction = tx;
        finish.CommandText =
            """
            UPDATE scan_runs SET status = 'completed', completed_at = $stamp, verified_end = 1,
                files_discovered = $rows, files_processed = $rows WHERE id = $run;
            UPDATE index_roots SET status = 'ready', last_scan_at = $stamp, updated_at = $stamp WHERE id = $root;
            """;
        finish.Parameters.AddWithValue("$stamp", stamp);
        finish.Parameters.AddWithValue("$rows", count);
        finish.Parameters.AddWithValue("$run", run.Id);
        finish.Parameters.AddWithValue("$root", root.Id);
        Assert.Equal(2, await finish.ExecuteNonQueryAsync(token));
        await tx.CommitAsync(token);
        await using SqliteCommand checkpoint = writer.Connection.CreateCommand();
        checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        await checkpoint.ExecuteNonQueryAsync(token);
    }
}
