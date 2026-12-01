using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;

namespace LocalFileIntelligence.WindowsService;

[SupportedOSPlatform("windows")]
internal sealed class IndexingWorker(
    string dataDirectory, TextWriter output, IHostApplicationLifetime lifetime, WorkerHealthQueries health,
    WorkerRunHooks? hooks) : BackgroundService
{
    internal WorkerFailure? Failure { get; private set; }
    internal bool StorageReleased { get; private set; } = true;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        WorkerStorageOwner? storage = null;
        using CancellationTokenSource readStop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        try
        {
            storage = await (hooks?.OpenStorage ?? SqliteConnectionFactory.CreateForWorkerAsync)(dataDirectory, stoppingToken);
            StorageReleased = false;
            health.BeginMigration();
            if (hooks?.BeforeMigration is { } beforeMigration)
            {
                await beforeMigration(storage.Factory, stoppingToken);
            }

            try
            {
                await SqliteMigrationRunner.ApplyAsync(storage.Factory, stoppingToken);
            }
            catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException
                or InvalidDataException or InvalidOperationException or FormatException or ArgumentException)
            {
                Failure = WorkerFailure.MigrationFailed;
                return;
            }

            health.BeginRecovery(new(storage.Factory, hooks?.HealthReadCheckpoint), readStop.Token);
            await RunStartupPassAsync(storage, stoppingToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        }
        catch (WorkerStorageOpenException error)
        {
            Failure = error.Failure switch
            {
                WorkerStorageFailure.InvalidDirectory => WorkerFailure.InvalidDirectory,
                WorkerStorageFailure.WorkingDirectory => WorkerFailure.WorkingDirectory,
                WorkerStorageFailure.DirectoryUnavailable => WorkerFailure.DirectoryUnavailable,
                WorkerStorageFailure.LeaseBusy => WorkerFailure.LeaseBusy,
                WorkerStorageFailure.LeaseUnavailable => WorkerFailure.LeaseUnavailable,
                _ => WorkerFailure.WorkerFailed,
            };
        }
        catch (OperationCanceledException error) when (stoppingToken.IsCancellationRequested && error.CancellationToken == stoppingToken)
        {
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Failure = WorkerFailure.WorkerFailed;
        }
        finally
        {
            health.BeginStopping(Failure);
            try
            {
                try
                {
                    await readStop.CancelAsync();
                }
                finally
                {
                    await health.DrainAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
            finally
            {
                try
                {
                    storage?.Dispose();
                    StorageReleased = true;
                }
                catch (Exception error) when (error is IOException or InvalidOperationException)
                {
                    Failure = WorkerFailure.WorkerFailed;
                }

                if (Failure is not null)
                {
                    health.BeginStopping(Failure);
                    lifetime.StopApplication();
                }
            }
        }
    }

    private async Task RunStartupPassAsync(WorkerStorageOwner storage, CancellationToken stoppingToken)
    {
        SqliteIndexRootRepository roots = new(storage.Factory);
        SqliteScanRunRepository scans = new(storage.Factory);
        SqliteIndexJobRepository jobs = new(storage.Factory);
        SqliteFileEntryRepository entries = new(storage.Factory);
        IEnrolledTreeReader reader = new WindowsEnrolledTreeReader();
        if (hooks?.DecorateReader is { } decorate)
        {
            reader = decorate(reader);
        }

        RootScanRunner runner = new(scans, new(new(roots, reader), entries));
        StartupIndexingPass pass = new(roots, scans, jobs, runner, TimeProvider.System, storage.Overlaps);
        Guid correlationId = Guid.NewGuid();
        StartupIndexingSummary summary = await pass.RunAsync(Report, health, stoppingToken);
        health.PassCompleted();
        await output.WriteLineAsync(FormattableString.Invariant(
            $"{StartupIndexingDiagnostics.PassSummary} correlation_id={correlationId:D} recovered_scans={summary.RecoveredScans} recovered_leases={summary.RecoveredLeases} scanned_roots={summary.ScannedRoots} deferred_roots={summary.DeferredRoots} overlapping_roots={summary.OverlappingRoots}"));

        void Report(StartupIndexingEvent observation)
        {
            string hashCoverage = observation.HashCoverageComplete switch
            {
                true => " hash_coverage=complete",
                false => " hash_coverage=incomplete",
                null => string.Empty,
            };
            output.WriteLine($"{observation.Code} correlation_id={observation.CorrelationId ?? correlationId:D}{hashCoverage}");
        }
    }
}
