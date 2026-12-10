using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Indexer;

public sealed record RootScanResult(ScanRun Run, ScanFinishResult Finish, RootMetadataCollectionResult Collection)
{
    internal ScanRunWriteException? WriteFailure { get; init; }
}

public sealed class ScanFinishDeadlineException(OperationCanceledException cause)
    : TimeoutException("The scan finish budget expired.", cause);

public sealed class RootScanRunner
{
    internal static readonly TimeSpan RootBudget = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan HashBudget = TimeSpan.FromSeconds(10);
    private const int GapCheckpointInterval = 64;
    private static readonly TimeSpan FinishBudget = TimeSpan.FromSeconds(5);

    private readonly IScanRunRepository _runs;
    private readonly RootMetadataCollector _collector;
    private readonly TimeProvider _clock;

    public RootScanRunner(IScanRunRepository runs, RootMetadataCollector collector)
        : this(runs, collector, TimeProvider.System) { }

    public RootScanRunner(IScanRunRepository runs, RootMetadataCollector collector, TimeProvider clock)
    {
        _runs = runs ?? throw new ArgumentNullException(nameof(runs));
        _collector = collector ?? throw new ArgumentNullException(nameof(collector));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>Runs a scan for one explicitly selected root.</summary>
    /// <remarks>
    /// If this throws after start without a terminal commit, the run stays running and
    /// its root stays scanning unless another operation changed them. Once the owner has
    /// stopped, close the interrupted run with <see cref="IScanRunRepository.RecoverInterruptedAsync"/>.
    /// </remarks>
    public async Task<RootScanResult> RunAsync(
        long rootId, ScanType type, TimeSpan perRootBudget, TimeSpan? perFileHashBudget = null,
        CancellationToken cancellationToken = default)
    {
        RootMetadataCollector.ValidateBudgets(perRootBudget, perFileHashBudget);
        cancellationToken.ThrowIfCancellationRequested();
        ScanRun run = await _runs.StartAsync(rootId, type, _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return await RunStartedAsync(run, perRootBudget, perFileHashBudget, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<RootScanResult> RunStartedAsync(
        ScanRun run, TimeSpan perRootBudget, TimeSpan? perFileHashBudget, CancellationToken cancellationToken)
    {
        int gapsSinceCheckpoint = 0;
        ScanRunWriteException? writeFailure = null;
        RootMetadataCollectionResult collection = await _collector.CollectCoreAsync(
            run, perRootBudget, perFileHashBudget, CheckpointAsync, cancellationToken).ConfigureAwait(false);

        ScanTerminalReason? walkReason = collection.Enumeration.ToTerminalReason();
        ScanFinishEvidence? evidence = collection.Enumeration.BindingLoss is { } binding
            ? new ScanFinishEvidence.BindingLoss(binding)
            : ScanHealthClassifier.HasVerifiedExpectedCoverage(collection.Enumeration)
                ? new ScanFinishEvidence.ExpectedCoverage(collection.FirstObservations) : null;
        ScanFinishResult finish;
        try
        {
            finish = walkReason is { } reason
                ? await FinishNonSuccessAsync(reason, evidence).ConfigureAwait(false)
                : await CompleteAsync().ConfigureAwait(false);
        }
        catch (ScanRunWriteException error)
        {
            writeFailure = error;
            ScanTerminalReason? attemptedReason = walkReason ?? error.TerminalReason;
            ScanTerminalReason retryReason = attemptedReason is { } known
                && ScanDiagnostics.Describe(known).RootEffect == ScanRootEffect.Error
                ? known : ScanTerminalReason.WriteFailed;
            finish = await FinishNonSuccessAsync(retryReason, evidence is ScanFinishEvidence.BindingLoss ? evidence : null)
                .ConfigureAwait(false);
        }

        return new(run, finish, collection) { WriteFailure = writeFailure };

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
            catch (ScanRunWriteException error)
            {
                writeFailure = error;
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
            catch (OperationCanceledException error) when (BackgroundJobProcessor.IsOwnedCancellation(error, cancellationToken))
            {
                return await FinishNonSuccessAsync(ScanTerminalReason.Cancelled).ConfigureAwait(false);
            }
        }

        async Task<ScanFinishResult> FinishNonSuccessAsync(ScanTerminalReason reason, ScanFinishEvidence? proof = null)
        {
            using CancellationTokenSource cleanup = new(FinishBudget, _clock);
            using CancellationTokenSource? verified = proof is null ? null
                : CancellationTokenSource.CreateLinkedTokenSource(cleanup.Token, cancellationToken);
            CancellationToken token = verified?.Token ?? cleanup.Token;
            try
            {
                return await _runs.FinishAsync(run, reason, _clock.GetUtcNow(), collection.Enumeration.GapCounts,
                    token, proof).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (verified is not null && cancellationToken.IsCancellationRequested
                && BackgroundJobProcessor.IsOwnedCancellation(error, token))
            {
                return await FinishNonSuccessAsync(ScanTerminalReason.Cancelled).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (BackgroundJobProcessor.IsOwnedCancellation(error, token))
            {
                throw new ScanFinishDeadlineException(error);
            }
        }
    }
}
