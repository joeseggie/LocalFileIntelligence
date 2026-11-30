using System.Collections.Frozen;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Indexer;

public enum RootHashOutcome
{
    Hashed,
    SkippedCurrent,
    Busy,
    Changed,
    ReadFailed,
    Deferred,
    PolicyBlocked,
}

public sealed record RootMetadataCollectionResult(ScanObservationContext Context, RootEnumerationResult Enumeration)
{
    public IReadOnlyDictionary<RootHashOutcome, long> HashCounts { get; internal init; } =
        FrozenDictionary<RootHashOutcome, long>.Empty;

    public bool HashCoverageComplete { get; internal init; }
}

public sealed class RootMetadataCollector
{
    private readonly RootTreeEnumerator _enumerator;
    private readonly IScanFileEntryRepository _entries;
    private readonly TimeProvider _clock;

    public RootMetadataCollector(RootTreeEnumerator enumerator, IScanFileEntryRepository entries)
        : this(enumerator, entries, TimeProvider.System) { }

    internal RootMetadataCollector(RootTreeEnumerator enumerator, IScanFileEntryRepository entries, TimeProvider clock)
    {
        _enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
        _entries = entries ?? throw new ArgumentNullException(nameof(entries));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public Task<RootMetadataCollectionResult> CollectAsync(
        ScanRun run, long expectedPolicyRevision, TimeSpan perRootBudget, CancellationToken cancellationToken = default)
        => CollectCoreAsync(run, expectedPolicyRevision, perRootBudget, perFileHashBudget: null, cancellationToken);

    public Task<RootMetadataCollectionResult> CollectAndHashAsync(
        ScanRun run, long expectedPolicyRevision, TimeSpan perRootBudget, TimeSpan perFileHashBudget,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(perFileHashBudget, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(perFileHashBudget, perRootBudget);
        return CollectCoreAsync(run, expectedPolicyRevision, perRootBudget, perFileHashBudget, cancellationToken);
    }

    private async Task<RootMetadataCollectionResult> CollectCoreAsync(
        ScanRun run, long expectedPolicyRevision, TimeSpan perRootBudget, TimeSpan? perFileHashBudget,
        CancellationToken cancellationToken)
    {
        ScanObservationContext context = new(run, expectedPolicyRevision);
        bool hashBlocked = false;
        Dictionary<RootHashOutcome, long> hashes = [];
        RootEnumerationResult result = perFileHashBudget is not null
            ? await _enumerator.EnumerateMetadataAndHashAsync(run.RootId, ConsumeAsync, CheckContextAsync,
                perRootBudget, cancellationToken).ConfigureAwait(false)
            : await _enumerator.EnumerateMetadataAsync(run.RootId, (entry, id, token) => ConsumeAsync(entry, null, id, token),
                CheckContextAsync, perRootBudget, cancellationToken).ConfigureAwait(false);
        return new(context, result)
        {
            HashCounts = hashes.ToFrozenDictionary(),
            HashCoverageComplete = perFileHashBudget is not null && result.Exhausted && !hashBlocked
                && hashes.Keys.All(static outcome => outcome is RootHashOutcome.Hashed or RootHashOutcome.SkippedCurrent),
        };

        async Task<bool> IsHashBlockedAsync(CancellationToken token)
        {
            hashBlocked = hashBlocked || await _entries.HasHashBlockingExclusionsAsync(run.RootId, token).ConfigureAwait(false);
            return hashBlocked;
        }

        async Task<bool> CheckContextAsync(IndexRoot root, CancellationToken token)
        {
            if (root.PolicyRevision != expectedPolicyRevision || root.Status != IndexRootStatus.Scanning
                || !await _entries.IsScanContextCurrentAsync(context, token).ConfigureAwait(false))
            {
                return false;
            }

            if (perFileHashBudget is not null)
            {
                await IsHashBlockedAsync(token).ConfigureAwait(false);
            }

            return true;
        }

        RootMetadataOutcome Count(RootHashOutcome outcome)
        {
            hashes[outcome] = hashes.GetValueOrDefault(outcome) + 1;
            return RootMetadataOutcome.Continue;
        }

        async ValueTask<RootMetadataOutcome> ConsumeAsync(
            VerifiedRootMetadata entry, IVerifiedFileHash? hash, Guid _, CancellationToken token)
        {
            if (entry.RootId != run.RootId || entry.PolicyRevision != expectedPolicyRevision)
            {
                return RootMetadataOutcome.StopStale;
            }

            FileEntryObservation observation = new(entry.RelativePath, entry.EntryType, entry.SizeBytes,
                entry.CreatedAtFs, entry.ModifiedAtFs, _clock.GetUtcNow(), entry.VolumeFileIdentity, run.Generation,
                entry.NtfsChangeTimeTicks);
            ScanObservationResult applied = await _entries.UpsertFromScanAsync(context, observation, token)
                .ConfigureAwait(false);
            return applied.Outcome switch
            {
                ScanObservationOutcome.Applied when perFileHashBudget is { } budget && entry.EntryType == IndexEntryType.File =>
                    await HashFileAsync(entry, applied.Entry, hash, budget, token).ConfigureAwait(false),
                ScanObservationOutcome.Applied => RootMetadataOutcome.Continue,
                ScanObservationOutcome.Conflict => RootMetadataOutcome.ConflictGap,
                ScanObservationOutcome.Stale => RootMetadataOutcome.StopStale,
                _ => throw new InvalidOperationException("The repository returned an unknown scan observation outcome."),
            };
        }

        async ValueTask<RootMetadataOutcome> HashFileAsync(
            VerifiedRootMetadata entry, FileEntry? applied, IVerifiedFileHash? hash, TimeSpan budget, CancellationToken token)
        {
            if (hash is null || applied is not { IsDeleted: false, EntryType: IndexEntryType.File }
                || entry.NtfsChangeTimeTicks is null || applied.NtfsChangeTimeTicks != entry.NtfsChangeTimeTicks)
            {
                throw new InvalidOperationException("Hashing requires a capability and an applied NTFS file revision.");
            }

            if (hashBlocked)
            {
                return Count(RootHashOutcome.PolicyBlocked);
            }

            if (applied.Sha256 is not null)
            {
                return Count(RootHashOutcome.SkippedCurrent);
            }

            try
            {
                if (await IsHashBlockedAsync(token).ConfigureAwait(false))
                {
                    return Count(RootHashOutcome.PolicyBlocked);
                }
            }
            catch (ScanContextReadException)
            {
                return RootMetadataOutcome.StopContextReadFailed;
            }

            FileHashResult file;
            long startedAt = _clock.GetTimestamp();
            using (CancellationTokenSource deadline = new(budget, _clock))
            using (CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token))
            {
                try
                {
                    file = await hash.HashAsync(stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    return Count(RootHashOutcome.Deferred);
                }

                token.ThrowIfCancellationRequested();
                if (file.Outcome == FileHashOutcome.VolumeUnavailable)
                {
                    return RootMetadataOutcome.StopVolumeUnavailable;
                }

                if (deadline.IsCancellationRequested || _clock.GetElapsedTime(startedAt) >= budget)
                {
                    return Count(RootHashOutcome.Deferred);
                }
            }

            if (file.Outcome != FileHashOutcome.Verified)
            {
                return file.Outcome switch
                {
                    FileHashOutcome.Busy => Count(RootHashOutcome.Busy),
                    FileHashOutcome.Changed => Count(RootHashOutcome.Changed),
                    FileHashOutcome.ReadFailed => Count(RootHashOutcome.ReadFailed),
                    _ => throw new InvalidOperationException("The reader returned an unknown hash outcome."),
                };
            }

            string digest = file.Digest ?? throw new InvalidOperationException("A verified hash must include a digest.");
            HashCommitOutcome commit = await _entries.TryCommitHashAsync(
                context, applied.Id, applied.Revision, entry.VolumeFileIdentity, digest, token).ConfigureAwait(false);
            if (commit == HashCommitOutcome.PolicyBlocked)
            {
                hashBlocked = true;
            }

            return commit switch
            {
                HashCommitOutcome.Committed or HashCommitOutcome.Unchanged => Count(RootHashOutcome.Hashed),
                HashCommitOutcome.FileStale => Count(RootHashOutcome.Changed),
                HashCommitOutcome.ScanStale => RootMetadataOutcome.StopStale,
                HashCommitOutcome.PolicyBlocked => Count(RootHashOutcome.PolicyBlocked),
                _ => throw new InvalidOperationException("The repository returned an unknown hash commit outcome."),
            };
        }
    }
}
