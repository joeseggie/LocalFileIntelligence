using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Indexer;

public sealed record RootScanResult(ScanRun Run, ScanFinishResult Finish, RootMetadataCollectionResult Collection);

public sealed class RootScanRunner
{
    private const int GapCheckpointInterval = 64;
    private static readonly TimeSpan FinishBudget = TimeSpan.FromSeconds(5);

    private readonly IScanRunRepository _runs;
    private readonly RootMetadataCollector _collector;
    private readonly TimeProvider _clock;

    public RootScanRunner(IScanRunRepository runs, RootMetadataCollector collector)
        : this(runs, collector, TimeProvider.System) { }

    internal RootScanRunner(IScanRunRepository runs, RootMetadataCollector collector, TimeProvider clock)
    {
        _runs = runs ?? throw new ArgumentNullException(nameof(runs));
        _collector = collector ?? throw new ArgumentNullException(nameof(collector));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public async Task<RootScanResult> RunAsync(
        long rootId, ScanType type, TimeSpan perRootBudget, TimeSpan? perFileHashBudget = null,
        CancellationToken cancellationToken = default)
    {
        RootMetadataCollector.ValidateBudgets(perRootBudget, perFileHashBudget);
        cancellationToken.ThrowIfCancellationRequested();
        ScanRun run = await _runs.StartAsync(rootId, type, _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        int gapsSinceCheckpoint = 0;
        RootMetadataCollectionResult collection = await _collector.CollectCoreAsync(
            run, perRootBudget, perFileHashBudget, CheckpointAsync, cancellationToken).ConfigureAwait(false);

        ScanFinishResult finish;
        try
        {
            finish = collection.Enumeration.ToTerminalReason() is { } reason
                ? await FinishNonSuccessAsync(reason).ConfigureAwait(false)
                : await CompleteAsync().ConfigureAwait(false);
        }
        catch (ScanRunWriteException)
        {
            finish = await FinishNonSuccessAsync(ScanTerminalReason.WriteFailed).ConfigureAwait(false);
        }

        return new(run, finish, collection);

        async ValueTask<RootMetadataOutcome> CheckpointAsync(
            IReadOnlyDictionary<RootEnumerationGap, long> gaps, CancellationToken token)
        {
            if (++gapsSinceCheckpoint < GapCheckpointInterval)
            {
                return RootMetadataOutcome.Continue;
            }

            try
            {
                ScanCheckpointOutcome outcome = await _runs.RecordGapsAsync(run, gaps, token).ConfigureAwait(false);
                gapsSinceCheckpoint = 0;
                return outcome switch
                {
                    ScanCheckpointOutcome.Recorded => RootMetadataOutcome.Continue,
                    ScanCheckpointOutcome.Stale => RootMetadataOutcome.StopStale,
                    _ => throw new InvalidOperationException("The repository returned an unknown checkpoint outcome."),
                };
            }
            catch (ScanRunWriteException)
            {
                return RootMetadataOutcome.StopCheckpointWriteFailed;
            }
        }

        async Task<ScanFinishResult> CompleteAsync()
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return await _runs.CompleteAsync(new ScanCompletionEvidence(run, collection.FirstObservations),
                    _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return await FinishNonSuccessAsync(ScanTerminalReason.Cancelled).ConfigureAwait(false);
            }
        }

        async Task<ScanFinishResult> FinishNonSuccessAsync(ScanTerminalReason reason)
        {
            using CancellationTokenSource cleanup = new(FinishBudget);
            return await _runs.FinishAsync(run, reason, _clock.GetUtcNow(), collection.Enumeration.GapCounts,
                cleanup.Token).ConfigureAwait(false);
        }
    }
}
