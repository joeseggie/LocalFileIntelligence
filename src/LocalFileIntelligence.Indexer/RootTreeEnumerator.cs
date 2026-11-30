using System.Collections.Frozen;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Indexer;

public sealed class RootTreeEnumerator
{
    private static readonly TimeSpan PolicyInterval = TimeSpan.FromMilliseconds(250);

    private readonly IIndexRootRepository _roots;
    private readonly IEnrolledTreeReader _reader;
    private readonly TimeProvider _clock;
    private readonly int _maximumDepth;

    public RootTreeEnumerator(IIndexRootRepository roots, IEnrolledTreeReader reader)
        : this(roots, reader, TimeProvider.System, RootEnumerationLimits.MaximumDepth) { }

    internal RootTreeEnumerator(
        IIndexRootRepository roots, IEnrolledTreeReader reader, TimeProvider clock, int maximumDepth)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumDepth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumDepth, RootEnumerationLimits.MaximumDepth);
        _roots = roots ?? throw new ArgumentNullException(nameof(roots));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _maximumDepth = maximumDepth;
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
        long rootId,
        RootMetadataConsumer consume,
        Func<IndexRoot, CancellationToken, Task<bool>> isContextCurrent,
        TimeSpan perRootBudget,
        CancellationToken cancellationToken)
    {
        ValidateBudget(perRootBudget);
        return EnumerateRootAsync(rootId, perRootBudget, cancellationToken, metadata: new(consume, isContextCurrent));
    }

    private static void ValidateBudget(TimeSpan perRootBudget)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(perRootBudget, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(perRootBudget, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
    }

    private async Task<RootEnumerationResult> EnumerateRootAsync(
        long id, TimeSpan budget, CancellationToken callerToken,
        RootEnumerationConsumer? discovery = null, MetadataWalk? metadata = null)
    {
        Guid correlationId = Guid.NewGuid();
        Dictionary<RootEnumerationGap, long> gaps = [];
        long startedAt = _clock.GetTimestamp();
        using CancellationTokenSource deadline = new(budget, _clock);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(callerToken, deadline.Token);
        CancellationToken token = stop.Token;

        RootEnumerationResult Result(RootEnumerationFailure? failure, bool verifiedEnd = false) =>
            new(id, correlationId, gaps.ToFrozenDictionary(), failure, verifiedEnd);

        bool DeadlineElapsed() => deadline.IsCancellationRequested || _clock.GetElapsedTime(startedAt) >= budget;

        void CheckStop()
        {
            token.ThrowIfCancellationRequested();
            if (DeadlineElapsed())
            {
                throw new OperationCanceledException("The enumeration deadline elapsed.");
            }
        }

        try
        {
            CheckStop();
            long lookupAt = _clock.GetTimestamp();
            var (root, readFailure) = await ReadRootAsync(_roots, id, token).ConfigureAwait(false);
            CheckStop();
            if (readFailure is not null)
            {
                return Result(readFailure);
            }

            if (root is null || !IsEligible(root))
            {
                return Result(metadata is not null ? RootEnumerationFailure.ScanContextStale
                    : root is null ? RootEnumerationFailure.RootNotFound : RootEnumerationFailure.RootIneligible);
            }

            if (metadata is not null)
            {
                RootEnumerationFailure? contextFailure = await CheckScanContextAsync(metadata, root, token)
                    .ConfigureAwait(false);
                CheckStop();
                if (contextFailure is not null)
                {
                    return Result(contextFailure);
                }
            }

            RootPolicy policy = new(_roots, root, _clock, lookupAt);
            using IEnrolledTreeCursor cursor = _reader.Open(root, _maximumDepth,
                metadata is null ? RootEnumerationMode.Discovery : RootEnumerationMode.Metadata);
            while (true)
            {
                // Every delivered record (including directory opens and coverage gaps) is a checkpoint.
                RootEnumerationFailure? failure = await policy.RefreshAsync(force: false, token).ConfigureAwait(false);
                CheckStop();
                if (failure is not null)
                {
                    return Result(failure);
                }

                bool hasRecord = cursor.TryReadNext(out RootEnumerationRecord? record, token);
                CheckStop();
                if (!hasRecord)
                {
                    break;
                }

                switch (record)
                {
                    case RootEnumerationRecord.Gap gap:
                        gaps[gap.Reason] = gaps.GetValueOrDefault(gap.Reason) + 1;
                        continue;
                    case RootEnumerationRecord.Fatal fatal:
                        return Result(fatal.Reason);
                }

                Func<ValueTask<RootMetadataOutcome>> invoke = record switch
                {
                    RootEnumerationRecord.Entry entry when discovery is not null =>
                        () => ConsumeDiscoveryAsync(discovery, entry.Discovery, correlationId, token),
                    RootEnumerationRecord.VerifiedEntry entry when metadata is not null =>
                        () => metadata.Consume(entry.Metadata, correlationId, token),
                    _ => throw new InvalidOperationException("The tree cursor returned an unexpected enumeration record."),
                };
                failure = await policy.RefreshAsync(force: false, token).ConfigureAwait(false);
                CheckStop();
                if (failure is not null)
                {
                    return Result(failure);
                }

                var (outcome, consumerFailure) = await ConsumeAsync(invoke, policy, stop).ConfigureAwait(false);
                callerToken.ThrowIfCancellationRequested();
                if (DeadlineElapsed())
                {
                    return Result(RootEnumerationFailure.Deadline);
                }

                if (consumerFailure is not null)
                {
                    return Result(consumerFailure);
                }

                if (outcome == RootMetadataOutcome.StopStale)
                {
                    return Result(RootEnumerationFailure.ScanContextStale);
                }

                if (outcome == RootMetadataOutcome.ConflictGap)
                {
                    const RootEnumerationGap conflict = RootEnumerationGap.NormalizedPathConflict;
                    gaps[conflict] = gaps.GetValueOrDefault(conflict) + 1;
                    if (record is RootEnumerationRecord.VerifiedEntry { Metadata.EntryType: IndexEntryType.Directory })
                    {
                        cursor.SkipLastDirectory();
                    }
                }
                else if (outcome != RootMetadataOutcome.Continue)
                {
                    throw new InvalidOperationException("The consumer returned an unknown metadata outcome.");
                }
            }

            if (gaps.Count != 0)
            {
                return Result(null);
            }

            RootEnumerationFailure? rootFailure = cursor.RecheckRoot(token);
            if (rootFailure is null)
            {
                rootFailure = await policy.RefreshAsync(force: true, token).ConfigureAwait(false);
            }

            if (rootFailure is null && metadata is not null)
            {
                CheckStop();
                rootFailure = await CheckScanContextAsync(metadata, root, token).ConfigureAwait(false);
            }

            CheckStop();
            return Result(rootFailure, verifiedEnd: rootFailure is null);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested || DeadlineElapsed())
        {
            return Result(callerToken.IsCancellationRequested
                ? RootEnumerationFailure.Cancelled : RootEnumerationFailure.Deadline);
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
                    if (await policy.RefreshAsync(force: false, token).ConfigureAwait(false) is { } failure)
                    {
                        await stop.CancelAsync().ConfigureAwait(false);
                        return new(default, failure);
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
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(default, RootEnumerationFailure.Cancelled);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new(default, RootEnumerationFailure.ConsumerFailed);
        }
    }

    private static async ValueTask<RootMetadataOutcome> ConsumeDiscoveryAsync(
        RootEnumerationConsumer consume, RootEnumerationEntry entry, Guid correlationId, CancellationToken token)
    {
        await consume(entry, correlationId, token).ConfigureAwait(false);
        return RootMetadataOutcome.Continue;
    }

    private static async Task<RootEnumerationFailure?> CheckScanContextAsync(
        MetadataWalk metadata, IndexRoot root, CancellationToken token)
    {
        try
        {
            return await metadata.IsContextCurrent(root, token).ConfigureAwait(false)
                ? null : RootEnumerationFailure.ScanContextStale;
        }
        catch (ScanContextReadException)
        {
            return RootEnumerationFailure.ScanContextReadFailed;
        }
    }

    private sealed record MetadataWalk(
        RootMetadataConsumer Consume, Func<IndexRoot, CancellationToken, Task<bool>> IsContextCurrent);

    private readonly record struct ConsumerResult(RootMetadataOutcome Outcome, RootEnumerationFailure? Failure);

    private static bool IsEligible(IndexRoot root) =>
        root.Enabled && root.Status is IndexRootStatus.Pending or IndexRootStatus.Ready
            or IndexRootStatus.Scanning or IndexRootStatus.Error;

    private static async Task<(IndexRoot? Root, RootEnumerationFailure? Failure)> ReadRootAsync(
        IIndexRootRepository roots, long id, CancellationToken token)
    {
        try
        {
            IndexRoot? root = await roots.GetByIdAsync(id, token).ConfigureAwait(false);
            return root is null || root.Id == id ? (root, null) : (null, RootEnumerationFailure.PolicyReadFailed);
        }
        catch (IndexRootReadException)
        {
            return (null, RootEnumerationFailure.PolicyReadFailed);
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

        internal async Task<RootEnumerationFailure?> RefreshAsync(bool force, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!force && UntilRefresh > TimeSpan.Zero)
            {
                return null;
            }

            _lastLookup = clock.GetTimestamp();
            var (current, failure) = await ReadRootAsync(roots, original.Id, token).ConfigureAwait(false);
            if (failure is not null)
            {
                return failure;
            }

            return current is not null && IsEligible(current)
                && current.PolicyRevision == original.PolicyRevision
                && string.Equals(current.Path, original.Path, StringComparison.OrdinalIgnoreCase)
                && string.Equals(current.VolumeIdentity, original.VolumeIdentity, StringComparison.OrdinalIgnoreCase)
                && string.Equals(current.DirectoryIdentity, original.DirectoryIdentity, StringComparison.Ordinal)
                ? null : RootEnumerationFailure.PolicyChanged;
        }
    }
}
