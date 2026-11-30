using System.Collections.Frozen;
using System.Data.Common;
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
        Func<RootEnumerationEntry, CancellationToken, ValueTask> consume,
        TimeSpan perRootBudget,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedRootIds);
        ArgumentNullException.ThrowIfNull(consume);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(selectedRootIds.Count, IndexingConfiguration.MaximumSelectedFolders);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(perRootBudget, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(perRootBudget, TimeSpan.FromMilliseconds(uint.MaxValue - 1));

        long[] ids = selectedRootIds.ToArray();
        if (ids.Any(static id => id <= 0) || ids.Distinct().Count() != ids.Length)
        {
            throw new ArgumentException("Selected root IDs must be positive and unique.", nameof(selectedRootIds));
        }

        List<RootEnumerationResult> results = new(ids.Length);
        foreach (long id in ids)
        {
            RootEnumerationResult result = await EnumerateRootAsync(id, consume, perRootBudget, cancellationToken)
                .ConfigureAwait(false);
            results.Add(result);
            if (result.Failure == RootEnumerationFailure.Cancelled)
            {
                break;
            }
        }

        return results.AsReadOnly();
    }

    private async Task<RootEnumerationResult> EnumerateRootAsync(
        long id, Func<RootEnumerationEntry, CancellationToken, ValueTask> consume,
        TimeSpan budget, CancellationToken callerToken)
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
            if (readFailure is not null || root is null || !IsEligible(root))
            {
                return Result(readFailure ?? (root is null
                    ? RootEnumerationFailure.RootNotFound : RootEnumerationFailure.RootIneligible));
            }

            RootPolicy policy = new(_roots, root, _clock, lookupAt);
            using IEnrolledTreeCursor cursor = _reader.Open(root, _maximumDepth);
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
                        break;
                    case RootEnumerationRecord.Fatal fatal:
                        return Result(fatal.Reason);
                    case RootEnumerationRecord.Entry entry:
                        failure = await policy.RefreshAsync(force: false, token).ConfigureAwait(false);
                        CheckStop();
                        if (failure is not null)
                        {
                            return Result(failure);
                        }

                        failure = await ConsumeAsync(entry.Discovery, consume, policy, stop).ConfigureAwait(false);
                        callerToken.ThrowIfCancellationRequested();
                        if (DeadlineElapsed())
                        {
                            return Result(RootEnumerationFailure.Deadline);
                        }

                        if (failure is not null)
                        {
                            return Result(failure);
                        }

                        break;
                    default:
                        throw new InvalidOperationException("The tree cursor returned no enumeration record.");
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

            CheckStop();
            return Result(rootFailure, verifiedEnd: rootFailure is null);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested || DeadlineElapsed())
        {
            return Result(callerToken.IsCancellationRequested
                ? RootEnumerationFailure.Cancelled : RootEnumerationFailure.Deadline);
        }
    }

    private async Task<RootEnumerationFailure?> ConsumeAsync(
        RootEnumerationEntry entry, Func<RootEnumerationEntry, CancellationToken, ValueTask> consumer,
        RootPolicy policy, CancellationTokenSource stop)
    {
        CancellationToken token = stop.Token;
        ValueTask<RootEnumerationFailure?> operation = InvokeConsumerAsync(entry, consumer, token);
        if (operation.IsCompletedSuccessfully)
        {
            return operation.Result;
        }

        Task<RootEnumerationFailure?> pending = operation.AsTask();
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
                        return failure;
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

    private static async ValueTask<RootEnumerationFailure?> InvokeConsumerAsync(
        RootEnumerationEntry entry, Func<RootEnumerationEntry, CancellationToken, ValueTask> consumer,
        CancellationToken token)
    {
        try
        {
            await consumer(entry, token).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return RootEnumerationFailure.Cancelled;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return RootEnumerationFailure.ConsumerFailed;
        }
    }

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
        catch (Exception error) when (error is DbException or IOException or UnauthorizedAccessException
            or InvalidOperationException or FormatException)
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
