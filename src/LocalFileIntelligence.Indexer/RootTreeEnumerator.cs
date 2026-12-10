using System.Collections.Frozen;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Indexer;

internal delegate ValueTask<RootMetadataOutcome> MetadataGapCheckpoint(
    IReadOnlyDictionary<RootEnumerationGap, long> gaps, CancellationToken cancellationToken);

public sealed class RootTreeEnumerator
{
    private static readonly TimeSpan PolicyInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan BindingProbeBudget = TimeSpan.FromSeconds(5);

    private readonly IIndexRootRepository _roots;
    private readonly IEnrolledTreeReader _reader;
    private readonly TimeProvider _clock;
    private readonly int _maximumDepth;
    private readonly Func<IndexRoot, CancellationToken, VerifiedRootProbe>? _probeBinding;

    public RootTreeEnumerator(IIndexRootRepository roots, IEnrolledTreeReader reader)
        : this(roots, reader, TimeProvider.System, RootEnumerationLimits.MaximumDepth) { }

    public RootTreeEnumerator(IIndexRootRepository roots, IEnrolledTreeReader reader, TimeProvider clock)
        : this(roots, reader, clock, RootEnumerationLimits.MaximumDepth) { }

    public RootTreeEnumerator(IIndexRootRepository roots, IEnrolledTreeReader reader, TimeProvider clock,
        Func<IndexRoot, CancellationToken, VerifiedRootProbe> probeBinding)
        : this(roots, reader, clock, RootEnumerationLimits.MaximumDepth, probeBinding) { }

    internal RootTreeEnumerator(
        IIndexRootRepository roots, IEnrolledTreeReader reader, TimeProvider clock, int maximumDepth,
        Func<IndexRoot, CancellationToken, VerifiedRootProbe>? probeBinding = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumDepth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumDepth, RootEnumerationLimits.MaximumDepth);
        _roots = roots ?? throw new ArgumentNullException(nameof(roots));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _maximumDepth = maximumDepth;
        _probeBinding = probeBinding;
    }

    public async Task<IReadOnlyList<RootEnumerationResult>> EnumerateSelectedAsync(
        IReadOnlyList<long> selectedRootIds,
        RootEnumerationConsumer consume,
        TimeSpan perRootBudget,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedRootIds);
        ArgumentNullException.ThrowIfNull(consume);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(selectedRootIds.Count, IndexingConfiguration.MaximumSelectedFolders);
        ValidateBudget(perRootBudget);

        long[] ids = selectedRootIds.ToArray();
        if (ids.Any(static id => id <= 0) || ids.Distinct().Count() != ids.Length)
        {
            throw new ArgumentException("Selected root IDs must be positive and unique.", nameof(selectedRootIds));
        }

        List<RootEnumerationResult> results = new(ids.Length);
        foreach (long id in ids)
        {
            RootEnumerationResult result = await EnumerateRootAsync(id, perRootBudget, cancellationToken, discovery: consume)
                .ConfigureAwait(false);
            results.Add(result);
            if (result.Failure == RootEnumerationFailure.Cancelled)
            {
                break;
            }
        }

        return results.AsReadOnly();
    }

    internal Task<RootEnumerationResult> EnumerateMetadataAsync(
        ScanRun run,
        RootMetadataConsumer consume,
        Func<IndexRoot, CancellationToken, Task<bool>> isContextCurrent,
        MetadataGapCheckpoint? checkpoint,
        TimeSpan perRootBudget,
        CancellationToken cancellationToken)
        => EnumerateMetadataCoreAsync(run.RootId, new(run.CorrelationId, RootEnumerationMode.Metadata,
            (entry, correlationId, token) => consume(entry.Metadata, correlationId, token), isContextCurrent, checkpoint),
            perRootBudget, cancellationToken);

    internal Task<RootEnumerationResult> EnumerateMetadataAndHashAsync(
        ScanRun run,
        RootMetadataHashConsumer consume,
        Func<IndexRoot, CancellationToken, Task<bool>> isContextCurrent,
        MetadataGapCheckpoint? checkpoint,
        TimeSpan perRootBudget,
        CancellationToken cancellationToken)
        => EnumerateMetadataCoreAsync(run.RootId, new(run.CorrelationId, RootEnumerationMode.MetadataAndHash,
            (entry, correlationId, token) => ConsumeHashAsync(consume, entry, correlationId, token), isContextCurrent, checkpoint),
            perRootBudget, cancellationToken);

    private Task<RootEnumerationResult> EnumerateMetadataCoreAsync(
        long rootId, MetadataWalk walk, TimeSpan perRootBudget, CancellationToken cancellationToken)
    {
        ValidateBudget(perRootBudget);
        return EnumerateRootAsync(rootId, perRootBudget, cancellationToken, metadata: walk);
    }

    internal static void ValidateBudget(TimeSpan perRootBudget)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(perRootBudget, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(perRootBudget, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
    }

    private async Task<RootEnumerationResult> EnumerateRootAsync(
        long id, TimeSpan budget, CancellationToken callerToken,
        RootEnumerationConsumer? discovery = null, MetadataWalk? metadata = null)
    {
        Guid correlationId = metadata?.CorrelationId ?? Guid.NewGuid();
        Dictionary<RootEnumerationGap, long> gaps = [];
        long startedAt = _clock.GetTimestamp();
        using CancellationTokenSource deadline = new(budget, _clock);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(callerToken, deadline.Token);
        CancellationToken token = stop.Token;

        RootEnumerationResult Result(RootEnumerationFailure? failure, bool verifiedEnd = false, Exception? cause = null) =>
            new(id, correlationId, gaps.ToFrozenDictionary(), failure, verifiedEnd) { FailureCause = cause };

        bool DeadlineElapsed() => deadline.IsCancellationRequested || _clock.GetElapsedTime(startedAt) >= budget;

        void CheckStop()
        {
            token.ThrowIfCancellationRequested();
            if (DeadlineElapsed())
            {
                throw new OperationCanceledException("The enumeration deadline elapsed.", token);
            }
        }

        try
        {
            CheckStop();
            long lookupAt = _clock.GetTimestamp();
            var (root, readFailure, cause) = await ReadRootAsync(_roots, id, token).ConfigureAwait(false);
            CheckStop();
            if (readFailure is not null)
            {
                return Result(readFailure, cause: cause);
            }

            if (root is null || !IsEligible(root))
            {
                return Result(root is null ? RootEnumerationFailure.RootNotFound : RootEnumerationFailure.RootIneligible);
            }

            RootExclusionSnapshot? exclusions;
            try
            {
                exclusions = await _roots.GetExclusionsAsync(id, root.PolicyRevision, token).ConfigureAwait(false);
            }
            catch (IndexRootReadException error)
            {
                CheckStop();
                return Result(RootEnumerationFailure.PolicyReadFailed, cause: error.InnerException);
            }

            CheckStop();
            if (exclusions is null)
            {
                return Result(RootEnumerationFailure.PolicyChanged);
            }

            if (exclusions.RootId != id || exclusions.PolicyRevision != root.PolicyRevision)
            {
                return Result(RootEnumerationFailure.PolicyReadFailed);
            }

            if (metadata is not null)
            {
                var (contextFailure, contextCause) = await CheckScanContextAsync(metadata, root, token)
                    .ConfigureAwait(false);
                CheckStop();
                if (contextFailure is not null)
                {
                    return Result(contextFailure, cause: contextCause);
                }
            }

            RootPolicy policy = new(_roots, root, _clock, lookupAt);
            using IEnrolledTreeCursor cursor = _reader.Open(root, exclusions, _maximumDepth,
                metadata?.Mode ?? RootEnumerationMode.Discovery);
            while (true)
            {
                // Every delivered record (including directory opens and coverage gaps) is a checkpoint.
                var (failure, failureCause) = await policy.RefreshAsync(force: false, token).ConfigureAwait(false);
                CheckStop();
                if (failure is not null)
                {
                    return Result(failure, cause: failureCause);
                }

                bool hasRecord = cursor.TryReadNext(out RootEnumerationRecord? record, token);
                CheckStop();
                if (!hasRecord)
                {
                    break;
                }

                switch (record)
                {
                    case RootEnumerationRecord.PolicySkip:
                        continue;
                    case RootEnumerationRecord.Gap gap:
                        if (await CountGapAsync(gap.Reason).ConfigureAwait(false) is { } gapFailure)
                        {
                            return Result(gapFailure);
                        }

                        continue;
                    case RootEnumerationRecord.Fatal fatal:
                        return Result(fatal.Reason) with { BindingLoss = ConfirmBindingLoss(root, fatal.Reason) };
                }

                Func<ValueTask<RootMetadataOutcome>> invoke = record switch
                {
                    RootEnumerationRecord.Entry entry when discovery is not null =>
                        () => ConsumeDiscoveryAsync(discovery, entry.Discovery, correlationId, token),
                    RootEnumerationRecord.VerifiedEntry entry when metadata is not null =>
                        () => metadata.Consume(entry, correlationId, token),
                    _ => throw new InvalidOperationException("The tree cursor returned an unexpected enumeration record."),
                };
                (failure, failureCause) = await policy.RefreshAsync(force: false, token).ConfigureAwait(false);
                CheckStop();
                if (failure is not null)
                {
                    return Result(failure, cause: failureCause);
                }

                var (outcome, consumerFailure, consumerError) = await DispatchAsync(invoke).ConfigureAwait(false);
                if (consumerFailure is not null)
                {
                    return Result(consumerFailure, cause: consumerError);
                }

                switch (outcome)
                {
                    case RootMetadataOutcome.Continue:
                        break;
                    case RootMetadataOutcome.StopStale:
                        return Result(RootEnumerationFailure.ScanContextStale);
                    case RootMetadataOutcome.StopContextReadFailed:
                        return Result(RootEnumerationFailure.ScanContextReadFailed);
                    case RootMetadataOutcome.StopVolumeUnavailable:
                        return Result(RootEnumerationFailure.VolumeUnavailable);
                    case RootMetadataOutcome.StopExclusionPolicyMismatch:
                        return Result(RootEnumerationFailure.ExclusionPolicyMismatch);
                    case RootMetadataOutcome.ConflictGap:
                        if (record is RootEnumerationRecord.VerifiedEntry { Metadata.EntryType: IndexEntryType.Directory })
                        {
                            cursor.SkipLastDirectory();
                        }

                        if (await CountGapAsync(RootEnumerationGap.NormalizedPathConflict).ConfigureAwait(false) is { } conflictFailure)
                        {
                            return Result(conflictFailure);
                        }

                        break;
                    default:
                        throw new InvalidOperationException("The consumer returned an unknown metadata outcome.");
                }
            }

            bool gapFree = gaps.Count == 0;
            bool recheckBinding = gapFree || ScanHealthClassifier.HasOnlyExpectedGaps(gaps);
            RootEnumerationFailure? rootFailure = null;
            Exception? rootCause = null;
            if (recheckBinding)
            {
                rootFailure = cursor.RecheckRoot(token);
                if (rootFailure is null)
                {
                    (rootFailure, rootCause) = await policy.RefreshAsync(force: true, token).ConfigureAwait(false);
                }
            }

            if (rootFailure is null && metadata is not null)
            {
                CheckStop();
                (rootFailure, rootCause) = await CheckScanContextAsync(metadata, root, token).ConfigureAwait(false);
            }

            CheckStop();
            return Result(rootFailure, verifiedEnd: gapFree && rootFailure is null, cause: rootCause) with
            {
                BindingVerifiedAtEnd = recheckBinding && rootFailure is null,
                BindingLoss = ConfirmBindingLoss(root, rootFailure),
            };

            async Task<ConsumerResult> DispatchAsync(Func<ValueTask<RootMetadataOutcome>> consumer)
            {
                ConsumerResult outcome = await ConsumeAsync(consumer, policy, stop).ConfigureAwait(false);
                callerToken.ThrowIfCancellationRequested();
                return DeadlineElapsed() ? new(default, RootEnumerationFailure.Deadline) : outcome;
            }

            async Task<RootEnumerationFailure?> CountGapAsync(RootEnumerationGap gap)
            {
                gaps[gap] = checked(gaps.GetValueOrDefault(gap) + 1);
                if (metadata?.Checkpoint is not { } checkpoint)
                {
                    return null;
                }

                var (outcome, failure, _) = await DispatchAsync(() => checkpoint(gaps, token)).ConfigureAwait(false);
                return failure ?? (outcome switch
                {
                    RootMetadataOutcome.Continue => null,
                    RootMetadataOutcome.StopStale => RootEnumerationFailure.ScanContextStale,
                    RootMetadataOutcome.StopCheckpointWriteFailed => RootEnumerationFailure.CheckpointWriteFailed,
                    _ => throw new InvalidOperationException("The gap checkpoint returned an unknown outcome."),
                });
            }
        }
        catch (OperationCanceledException error) when ((callerToken.IsCancellationRequested || DeadlineElapsed())
            && (error.CancellationToken == token || BackgroundJobProcessor.IsOwnedCancellation(error, token)
                || BackgroundJobProcessor.IsOwnedCancellation(error, callerToken)))
        {
            return Result(callerToken.IsCancellationRequested
                ? RootEnumerationFailure.Cancelled : RootEnumerationFailure.Deadline);
        }

        RootBindingLoss? ConfirmBindingLoss(IndexRoot root, RootEnumerationFailure? failure)
        {
            if (metadata is null || _probeBinding is null
                || failure is not (RootEnumerationFailure.RootMissing or RootEnumerationFailure.RootReplaced))
            {
                return null;
            }

            long probeStarted = _clock.GetTimestamp();
            using CancellationTokenSource probeDeadline = new(BindingProbeBudget, _clock);
            using CancellationTokenSource probe = CancellationTokenSource.CreateLinkedTokenSource(probeDeadline.Token, token);
            try
            {
                RootBindingLoss? proof = _probeBinding(root, probe.Token).Loss;
                CheckStop();
                return !probeDeadline.IsCancellationRequested && _clock.GetElapsedTime(probeStarted) < BindingProbeBudget
                    && proof?.Reason == ScanDiagnostics.FromWalkFailure(failure.Value) ? proof : null;
            }
            catch (OperationCanceledException error) when (BackgroundJobProcessor.IsOwnedCancellation(error, probe.Token))
            {
                CheckStop();
                return null;
            }
        }
    }

    private async Task<ConsumerResult> ConsumeAsync(
        Func<ValueTask<RootMetadataOutcome>> consumer, RootPolicy policy, CancellationTokenSource stop)
    {
        CancellationToken token = stop.Token;
        ValueTask<ConsumerResult> operation = InvokeConsumerAsync(consumer, token);
        if (operation.IsCompletedSuccessfully)
        {
            return operation.Result;
        }

        Task<ConsumerResult> pending = operation.AsTask();
        try
        {
            while (true)
            {
                try
                {
                    TimeSpan wait = policy.UntilRefresh;
                    if (wait > TimeSpan.Zero && wait < TimeSpan.FromMilliseconds(1))
                    {
                        wait = TimeSpan.FromMilliseconds(1);
                    }

                    return await pending.WaitAsync(wait, _clock, token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Consumer exceptions are classified by InvokeConsumerAsync, so this is the policy timer.
                    var (failure, cause) = await policy.RefreshAsync(force: false, token).ConfigureAwait(false);
                    if (failure is not null)
                    {
                        await stop.CancelAsync().ConfigureAwait(false);
                        return new(default, failure, cause);
                    }
                }
            }
        }
        finally
        {
            if (!pending.IsCompleted)
            {
                await stop.CancelAsync().ConfigureAwait(false);
            }

            await pending.ConfigureAwait(false);
        }
    }

    private static async ValueTask<ConsumerResult> InvokeConsumerAsync(
        Func<ValueTask<RootMetadataOutcome>> consumer, CancellationToken token)
    {
        try
        {
            RootMetadataOutcome outcome = await consumer().ConfigureAwait(false);
            return new(outcome, null);
        }
        catch (OperationCanceledException error) when (BackgroundJobProcessor.IsOwnedCancellation(error, token))
        {
            return new(default, RootEnumerationFailure.Cancelled);
        }
        catch (ScanContextReadException error)
        {
            return new(default, RootEnumerationFailure.ScanContextReadFailed, error.InnerException);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            return new(default, RootEnumerationFailure.ConsumerFailed, error);
        }
    }

    private static async ValueTask<RootMetadataOutcome> ConsumeDiscoveryAsync(
        RootEnumerationConsumer consume, RootEnumerationEntry entry, Guid correlationId, CancellationToken token)
    {
        await consume(entry, correlationId, token).ConfigureAwait(false);
        return RootMetadataOutcome.Continue;
    }

    private static async ValueTask<RootMetadataOutcome> ConsumeHashAsync(
        RootMetadataHashConsumer consume, RootEnumerationRecord.VerifiedEntry entry, Guid correlationId, CancellationToken token)
    {
        try
        {
            return await consume(entry.Metadata, entry.Hash, correlationId, token).ConfigureAwait(false);
        }
        finally
        {
            entry.Hash?.Invalidate();
        }
    }

    private static async Task<(RootEnumerationFailure? Failure, Exception? Cause)> CheckScanContextAsync(
        MetadataWalk metadata, IndexRoot root, CancellationToken token)
    {
        try
        {
            return (await metadata.IsContextCurrent(root, token).ConfigureAwait(false)
                ? null : RootEnumerationFailure.ScanContextStale, null);
        }
        catch (ScanContextReadException error)
        {
            return (RootEnumerationFailure.ScanContextReadFailed, error.InnerException);
        }
    }

    private sealed record MetadataWalk(
        Guid CorrelationId,
        RootEnumerationMode Mode,
        Func<RootEnumerationRecord.VerifiedEntry, Guid, CancellationToken, ValueTask<RootMetadataOutcome>> Consume,
        Func<IndexRoot, CancellationToken, Task<bool>> IsContextCurrent,
        MetadataGapCheckpoint? Checkpoint);

    private readonly record struct ConsumerResult(RootMetadataOutcome Outcome, RootEnumerationFailure? Failure, Exception? Error = null);

    private static bool IsEligible(IndexRoot root) =>
        root.Enabled && root.CacheState != RootCacheState.Pending && root.Status is IndexRootStatus.Pending or IndexRootStatus.Ready
            or IndexRootStatus.Scanning or IndexRootStatus.Error;

    private static async Task<(IndexRoot? Root, RootEnumerationFailure? Failure, Exception? Cause)> ReadRootAsync(
        IIndexRootRepository roots, long id, CancellationToken token)
    {
        try
        {
            IndexRoot? root = await roots.GetByIdAsync(id, token).ConfigureAwait(false);
            return root is null || root.Id == id ? (root, null, null) : (null, RootEnumerationFailure.PolicyReadFailed, null);
        }
        catch (IndexRootReadException error)
        {
            return (null, RootEnumerationFailure.PolicyReadFailed, error.InnerException);
        }
    }

    private sealed class RootPolicy(IIndexRootRepository roots, IndexRoot original, TimeProvider clock, long lastLookup)
    {
        private long _lastLookup = lastLookup;

        internal TimeSpan UntilRefresh
        {
            get
            {
                TimeSpan remaining = PolicyInterval - clock.GetElapsedTime(_lastLookup);
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }

        internal async Task<(RootEnumerationFailure? Failure, Exception? Cause)> RefreshAsync(bool force, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!force && UntilRefresh > TimeSpan.Zero)
            {
                return default;
            }

            _lastLookup = clock.GetTimestamp();
            var (current, failure, cause) = await ReadRootAsync(roots, original.Id, token).ConfigureAwait(false);
            if (failure is not null)
            {
                return (failure, cause);
            }

            if (current is null)
            {
                return (RootEnumerationFailure.RootNotFound, null);
            }

            return (IsEligible(current)
                && current.PolicyRevision == original.PolicyRevision
                && string.Equals(current.Path, original.Path, StringComparison.OrdinalIgnoreCase)
                && string.Equals(current.VolumeIdentity, original.VolumeIdentity, StringComparison.OrdinalIgnoreCase)
                && string.Equals(current.DirectoryIdentity, original.DirectoryIdentity, StringComparison.Ordinal)
                ? null : RootEnumerationFailure.PolicyChanged, null);
        }
    }
}
