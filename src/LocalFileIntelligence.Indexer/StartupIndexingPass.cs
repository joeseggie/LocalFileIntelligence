using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Indexer;

public readonly record struct StartupIndexingEvent(string Code, Guid? CorrelationId = null, bool? HashCoverageComplete = null)
{
    public long? RootId { get; init; }
}

public readonly record struct StartupIndexingSummary(
    int RecoveredScans, int RecoveredLeases, int ScannedRoots, int DeferredRoots, int OverlappingRoots);

public readonly record struct StartupRootObservation(
    RootStartupState State, Guid? CorrelationId = null, ScanTerminalReason? Reason = null, bool? HashCoverageComplete = null);

public interface IStartupPassObserver
{
    void RootsRead(IReadOnlyList<IndexRoot> roots) { }
    void RecoveryCompleted();
    void ScanStarted(ScanRun run);
    void RootObserved(long rootId, StartupRootObservation observation);
}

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
    Func<IndexRoot, bool> overlapsStorage,
    Func<Exception, bool>? isRecoverableScanFailure = null,
    Func<ScanRun, CancellationToken, Task>? resetPacing = null,
    RootScanCancellation? scanCancellation = null)
{
    public Task<StartupIndexingSummary> RunAsync(Action<StartupIndexingEvent> report, CancellationToken cancellationToken) =>
        RunAsync(report, observer: null, cancellationToken);

    public async Task<StartupIndexingSummary> RunAsync(
        Action<StartupIndexingEvent> report, IStartupPassObserver? observer, CancellationToken cancellationToken)
    {
        try
        {
            return await RunPassAsync(report, observer, cancellationToken).ConfigureAwait(false);
        }
        catch (TaskCanceledException error) when (error.CancellationToken != cancellationToken
            && BackgroundJobProcessor.IsOwnedCancellation(error, cancellationToken))
        {
            // ADO.NET can return a task canceled with its generic token instead of the supplied token.
            throw new OperationCanceledException(error.Message, error, cancellationToken);
        }
    }

    private async Task<StartupIndexingSummary> RunPassAsync(
        Action<StartupIndexingEvent> report, IStartupPassObserver? observer, CancellationToken cancellationToken)
    {
        IReadOnlyList<IndexRoot> registeredRoots = await roots.ListAsync(cancellationToken).ConfigureAwait(false);
        observer?.RootsRead(registeredRoots);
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
        cancellationToken.ThrowIfCancellationRequested();
        observer?.RecoveryCompleted();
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
                observer?.RootObserved(listed.Id, new(RootStartupState.Skipped));
                continue;
            }

            if (overlapsStorage(root))
            {
                overlappingRoots++;
                observer?.RootObserved(root.Id, new(RootStartupState.StorageOverlap));
                report(new(StartupIndexingDiagnostics.RootStorageOverlap) { RootId = root.Id });
                continue;
            }

            using RootScanCancellation.Lease? activeScan = scanCancellation?.BeginScan(
                root.Id, root.PolicyRevision, cancellationToken);
            ScanRun run;
            try
            {
                ScanType type = root.LastScanAt is null ? ScanType.Initial : ScanType.Reconciliation;
                run = await scans.StartAsync(root.Id, type, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException)
            {
                IndexRoot? current = await roots.GetByIdAsync(root.Id, cancellationToken).ConfigureAwait(false);
                if (CanStartScan(current) && current.PolicyRevision == root.PolicyRevision)
                {
                    throw;
                }

                ScanTerminalReason rejection = current is null ? ScanTerminalReason.RootNotFound : ScanTerminalReason.RootIneligible;
                StartupRootObservation skipped = new(RootStartupState.Skipped, Reason: rejection);
                observer?.RootObserved(root.Id, skipped);
                report(new(ScanDiagnostics.Describe(rejection).Code) { RootId = root.Id });
                await RecoverAsync(root.Id, clock.GetUtcNow(), skipped).ConfigureAwait(false);
                continue;
            }

            observer?.ScanStarted(run);
            RootScanResult result;
            try
            {
                result = await runner.RunStartedAsync(run, RootScanRunner.RootBudget, RootScanRunner.HashBudget,
                    activeScan?.Token ?? cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (isRecoverableScanFailure?.Invoke(error) == true)
            {
                observer?.RootObserved(root.Id, new(RootStartupState.FinishUncommitted, run.CorrelationId));
                break;
            }

            scannedRoots++;
            StartupRootObservation finished = new(
                result.Finish.Status is null ? RootStartupState.FinishUncommitted : RootStartupState.ScanFinished,
                run.CorrelationId, result.Finish.Reason, result.Collection.HashCoverageComplete);
            observer?.RootObserved(root.Id, finished);
            string code = result.Finish.Reason is { } reason
                ? ScanDiagnostics.Describe(reason).Code : StartupIndexingDiagnostics.ScanCompleted;
            report(new(code, run.CorrelationId, result.Collection.HashCoverageComplete) { RootId = root.Id });
            if (result.Finish.Status == ScanStatus.Completed && resetPacing is not null)
            {
                await resetPacing(run, cancellationToken).ConfigureAwait(false);
            }
            else if (result.Finish.Status is null && !cancellationToken.IsCancellationRequested)
            {
                await RecoverAsync(root.Id, clock.GetUtcNow(), finished).ConfigureAwait(false);
            }
        }

        return new(recoveredScans, recoveredLeases, scannedRoots, deferred.Count, overlappingRoots);

        async Task RecoverAsync(long rootId, DateTimeOffset now, StartupRootObservation observation = default)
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
                    observer?.RootObserved(rootId, observation with { State = RootStartupState.ClockSkewDeferred });
                    report(new(StartupIndexingDiagnostics.ScanRecoveryClockSkew) { RootId = rootId });
                    break;
                default:
                    throw new InvalidOperationException("The repository returned an unknown recovery outcome.");
            }
        }
    }

    internal static bool CanStartScan([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] IndexRoot? root) =>
        CanAcceptRootWork(root) && root.CacheState != RootCacheState.Pending;

    internal static bool CanAcceptRootWork([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] IndexRoot? root) =>
        root is { Enabled: true, Status: IndexRootStatus.Pending or IndexRootStatus.Ready or IndexRootStatus.Scanning or IndexRootStatus.Error };
}
