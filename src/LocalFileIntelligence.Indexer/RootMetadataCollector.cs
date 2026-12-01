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
}

public sealed record RootMetadataCollectionResult(ScanObservationContext Context, RootEnumerationResult Enumeration)
{
    public IReadOnlyDictionary<RootHashOutcome, long> HashCounts { get; internal init; } =
        FrozenDictionary<RootHashOutcome, long>.Empty;

    public bool HashCoverageComplete { get; internal init; }

    internal long FirstObservations { get; init; }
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
        ScanRun run, TimeSpan perRootBudget, CancellationToken cancellationToken = default)
        => CollectCoreAsync(run, perRootBudget, perFileHashBudget: null, checkpoint: null, cancellationToken);

    public Task<RootMetadataCollectionResult> CollectAndHashAsync(
        ScanRun run, TimeSpan perRootBudget, TimeSpan perFileHashBudget,
        CancellationToken cancellationToken = default)
        => CollectCoreAsync(run, perRootBudget, perFileHashBudget, checkpoint: null, cancellationToken);

    internal static void ValidateBudgets(TimeSpan perRootBudget, TimeSpan? perFileHashBudget)
    {
        RootTreeEnumerator.ValidateBudget(perRootBudget);
        if (perFileHashBudget is { } hashBudget && (hashBudget <= TimeSpan.Zero || hashBudget >= perRootBudget))
        {
            throw new ArgumentOutOfRangeException(nameof(perFileHashBudget), "The hash budget must be positive and shorter than the root budget.");
        }
    }

    internal async Task<RootMetadataCollectionResult> CollectCoreAsync(
        ScanRun run, TimeSpan perRootBudget, TimeSpan? perFileHashBudget,
        MetadataGapCheckpoint? checkpoint, CancellationToken cancellationToken)
    {
        ValidateBudgets(perRootBudget, perFileHashBudget);
        ScanObservationContext context = new(run);
        long firstObservations = 0;
        Dictionary<RootHashOutcome, long> hashes = [];
        RootEnumerationResult result = perFileHashBudget is not null
            ? await _enumerator.EnumerateMetadataAndHashAsync(run, ConsumeAsync, CheckContextAsync, checkpoint,
                perRootBudget, cancellationToken).ConfigureAwait(false)
            : await _enumerator.EnumerateMetadataAsync(run, (entry, id, token) => ConsumeAsync(entry, null, id, token),
                CheckContextAsync, checkpoint, perRootBudget, cancellationToken).ConfigureAwait(false);
        return new(context, result)
        {
            FirstObservations = firstObservations,
            HashCounts = hashes.ToFrozenDictionary(),
            HashCoverageComplete = perFileHashBudget is not null && result.Exhausted
                && hashes.Keys.All(static outcome => outcome is RootHashOutcome.Hashed or RootHashOutcome.SkippedCurrent),
        };

        Task<bool> CheckContextAsync(IndexRoot root, CancellationToken token) =>
            root.PolicyRevision == run.ExpectedPolicyRevision && root.Status == IndexRootStatus.Scanning
                ? _entries.IsScanContextCurrentAsync(context, token) : Task.FromResult(false);

        RootMetadataOutcome Count(RootHashOutcome outcome)
        {
            hashes[outcome] = hashes.GetValueOrDefault(outcome) + 1;
            return RootMetadataOutcome.Continue;
        }

        async ValueTask<RootMetadataOutcome> ConsumeAsync(
            VerifiedRootMetadata entry, IVerifiedFileHash? hash, Guid _, CancellationToken token)
        {
            if (entry.RootId != run.RootId || entry.PolicyRevision != run.ExpectedPolicyRevision)
            {
                return RootMetadataOutcome.StopStale;
            }

            FileEntryObservation observation = new(entry.RelativePath, entry.EntryType, entry.SizeBytes,
                entry.CreatedAtFs, entry.ModifiedAtFs, _clock.GetUtcNow(), entry.VolumeFileIdentity, run.Generation,
                entry.NtfsChangeTimeTicks);
            ScanObservationResult applied;
            try
            {
                applied = await _entries.UpsertFromScanAsync(context, observation, token).ConfigureAwait(false);
            }
            catch (ScanContextReadException)
            {
                return RootMetadataOutcome.StopContextReadFailed;
            }

            if (applied.FirstObservation)
            {
                firstObservations = checked(firstObservations + 1);
            }

            return applied.Outcome switch
            {
                ScanObservationOutcome.Applied when perFileHashBudget is { } budget && entry.EntryType == IndexEntryType.File =>
                    await HashFileAsync(entry, applied.Entry, hash, budget, token).ConfigureAwait(false),
                ScanObservationOutcome.Applied => RootMetadataOutcome.Continue,
                ScanObservationOutcome.Conflict => RootMetadataOutcome.ConflictGap,
                ScanObservationOutcome.Stale => RootMetadataOutcome.StopStale,
                ScanObservationOutcome.Excluded => RootMetadataOutcome.StopExclusionPolicyMismatch,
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

            HashEligibility eligibility;
            try
            {
                eligibility = await _entries.CheckHashEligibilityAsync(
                    context, applied.Id, applied.Revision, entry.VolumeFileIdentity, token).ConfigureAwait(false);
            }
            catch (ScanContextReadException)
            {
                return RootMetadataOutcome.StopContextReadFailed;
            }

            token.ThrowIfCancellationRequested();
            switch (eligibility)
            {
                case HashEligibility.Eligible:
                    break;
                case HashEligibility.FileStale:
                    return Count(RootHashOutcome.Changed);
                case HashEligibility.ScanStale:
                    return RootMetadataOutcome.StopStale;
                case HashEligibility.Excluded:
                    return RootMetadataOutcome.StopExclusionPolicyMismatch;
                default:
                    throw new InvalidOperationException("The hash eligibility outcome is unknown.");
            }

            if (applied.Sha256 is not null)
            {
                return Count(RootHashOutcome.SkippedCurrent);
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
            HashCommitOutcome commit;
            try
            {
                commit = await _entries.TryCommitHashAsync(
                    context, applied.Id, applied.Revision, entry.VolumeFileIdentity, digest, token).ConfigureAwait(false);
            }
            catch (ScanContextReadException)
            {
                return RootMetadataOutcome.StopContextReadFailed;
            }

            return commit switch
            {
                HashCommitOutcome.Committed or HashCommitOutcome.Unchanged => Count(RootHashOutcome.Hashed),
                HashCommitOutcome.FileStale => Count(RootHashOutcome.Changed),
                HashCommitOutcome.ScanStale => RootMetadataOutcome.StopStale,
                HashCommitOutcome.Excluded => RootMetadataOutcome.StopExclusionPolicyMismatch,
                _ => throw new InvalidOperationException("The repository returned an unknown hash commit outcome."),
            };
        }
    }
}
