using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Indexer;

public readonly record struct StartupIndexingEvent(string Code, Guid? CorrelationId = null, bool? HashCoverageComplete = null);

public readonly record struct StartupIndexingSummary(
    int RecoveredScans, int RecoveredLeases, int ScannedRoots, int DeferredRoots, int OverlappingRoots);

public static class StartupIndexingDiagnostics
{
    public const string PassSummary = "WORKER_STARTUP_PASS";
    public const string RootStorageOverlap = "ROOT_STORAGE_OVERLAP";
    public const string ScanRecoveryClockSkew = "SCAN_RECOVERY_CLOCK_SKEW";
    public const string ScanCompleted = "SCAN_COMPLETED";
}

public sealed class StartupIndexingPass(
    IIndexRootRepository roots,
    IScanRunRepository scans,
    IIndexJobRepository jobs,
    RootScanRunner runner,
    TimeProvider clock,
    Func<IndexRoot, bool> overlapsStorage)
{
    private static readonly TimeSpan RootBudget = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan HashBudget = TimeSpan.FromSeconds(10);

    public async Task<StartupIndexingSummary> RunAsync(
        Action<StartupIndexingEvent> report, CancellationToken cancellationToken)
    {
        IReadOnlyList<IndexRoot> registeredRoots = await roots.ListAsync(cancellationToken).ConfigureAwait(false);
        HashSet<long> deferred = [];
        int recoveredScans = 0;
        int overlappingRoots = 0;
        int scannedRoots = 0;
        DateTimeOffset recoveredAt = clock.GetUtcNow();
        foreach (IndexRoot root in registeredRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RecoverAsync(root.Id, recoveredAt).ConfigureAwait(false);
        }

        int recoveredLeases = await jobs.RecoverExpiredLeasesAsync(recoveredAt, cancellationToken).ConfigureAwait(false);
        foreach (IndexRoot listed in registeredRoots.OrderBy(static root => root.Id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deferred.Contains(listed.Id))
            {
                continue;
            }

            IndexRoot? root = await roots.GetByIdAsync(listed.Id, cancellationToken).ConfigureAwait(false);
            if (!CanStartScan(root))
            {
                continue;
            }

            if (overlapsStorage(root))
            {
                overlappingRoots++;
                report(new(StartupIndexingDiagnostics.RootStorageOverlap));
                continue;
            }

            ScanRun run;
            try
            {
                ScanType type = root.LastScanAt is null ? ScanType.Initial : ScanType.Reconciliation;
                run = await scans.StartAsync(root.Id, type, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException)
            {
                IndexRoot? current = await roots.GetByIdAsync(root.Id, cancellationToken).ConfigureAwait(false);
                if (CanStartScan(current))
                {
                    throw;
                }

                ScanTerminalReason rejection = current is null ? ScanTerminalReason.RootNotFound : ScanTerminalReason.RootIneligible;
                report(new(ScanDiagnostics.Describe(rejection).Code));
                await RecoverAsync(root.Id, clock.GetUtcNow()).ConfigureAwait(false);
                continue;
            }

            RootScanResult result = await runner.RunStartedAsync(run, RootBudget, HashBudget, cancellationToken)
                .ConfigureAwait(false);
            scannedRoots++;
            string code = result.Finish.Reason is { } reason
                ? ScanDiagnostics.Describe(reason).Code : StartupIndexingDiagnostics.ScanCompleted;
            report(new(code, run.CorrelationId, result.Collection.HashCoverageComplete));
            if (result.Finish.Status is null && !cancellationToken.IsCancellationRequested)
            {
                await RecoverAsync(root.Id, clock.GetUtcNow()).ConfigureAwait(false);
            }
        }

        return new(recoveredScans, recoveredLeases, scannedRoots, deferred.Count, overlappingRoots);

        async Task RecoverAsync(long rootId, DateTimeOffset now)
        {
            ScanRecoveryOutcome outcome = await scans.TryRecoverInterruptedAsync(rootId, now, cancellationToken)
                .ConfigureAwait(false);
            switch (outcome)
            {
                case ScanRecoveryOutcome.NoRunningScan:
                    break;
                case ScanRecoveryOutcome.Recovered:
                    recoveredScans++;
                    break;
                case ScanRecoveryOutcome.DeferredClockSkew:
                    deferred.Add(rootId);
                    report(new(StartupIndexingDiagnostics.ScanRecoveryClockSkew));
                    break;
                default:
                    throw new InvalidOperationException("The repository returned an unknown recovery outcome.");
            }
        }
    }

    private static bool CanStartScan([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] IndexRoot? root) =>
        root is { Enabled: true, Status: IndexRootStatus.Pending or IndexRootStatus.Ready or IndexRootStatus.Scanning or IndexRootStatus.Error };
}
