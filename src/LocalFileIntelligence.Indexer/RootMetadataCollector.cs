using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Indexer;

public sealed record RootMetadataCollectionResult(ScanObservationContext Context, RootEnumerationResult Enumeration);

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

    public async Task<RootMetadataCollectionResult> CollectAsync(
        ScanRun run, long expectedPolicyRevision, TimeSpan perRootBudget, CancellationToken cancellationToken = default)
    {
        ScanObservationContext context = new(run, expectedPolicyRevision);
        RootEnumerationResult result = await _enumerator.EnumerateMetadataAsync(run.RootId, ConsumeAsync,
            (root, token) => root.PolicyRevision == expectedPolicyRevision && root.Status == IndexRootStatus.Scanning
                ? _entries.IsScanContextCurrentAsync(context, token) : Task.FromResult(false),
            perRootBudget, cancellationToken).ConfigureAwait(false);
        return new(context, result);

        async ValueTask<RootMetadataOutcome> ConsumeAsync(VerifiedRootMetadata entry, Guid _, CancellationToken token)
        {
            if (entry.RootId != run.RootId || entry.PolicyRevision != expectedPolicyRevision)
            {
                return RootMetadataOutcome.StopStale;
            }

            FileEntryObservation observation = new(entry.RelativePath, entry.EntryType, entry.SizeBytes,
                entry.CreatedAtFs, entry.ModifiedAtFs, _clock.GetUtcNow(), entry.VolumeFileIdentity, run.Generation);
            ScanObservationOutcome outcome = await _entries.UpsertFromScanAsync(context, observation, token)
                .ConfigureAwait(false);
            return outcome switch
            {
                ScanObservationOutcome.Applied => RootMetadataOutcome.Continue,
                ScanObservationOutcome.Conflict => RootMetadataOutcome.ConflictGap,
                ScanObservationOutcome.Stale => RootMetadataOutcome.StopStale,
                _ => throw new InvalidOperationException("The repository returned an unknown scan observation outcome."),
            };
        }
    }
}
