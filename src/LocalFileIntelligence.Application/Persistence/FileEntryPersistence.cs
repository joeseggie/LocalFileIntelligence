namespace LocalFileIntelligence.Application.Persistence;

public enum IndexEntryType
{
    File,
    Directory,
}

public enum FileEntryExtractionStatus
{
    Pending,
    Extracted,
    Unsupported,
    Failed,
}

public enum FileEntryIndexingStatus
{
    Pending,
    Indexed,
    Excluded,
    Inaccessible,
    Failed,
}

public sealed record FileEntry(
    long Id,
    long RootId,
    string RelativePath,
    string PathKey,
    string ParentPathKey,
    string Name,
    string Extension,
    IndexEntryType EntryType,
    long SizeBytes,
    DateTimeOffset CreatedAtFs,
    DateTimeOffset ModifiedAtFs,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? LastIndexedAt,
    string? Sha256,
    FileEntryExtractionStatus ExtractionStatus,
    FileEntryIndexingStatus IndexingStatus,
    bool IsDeleted,
    DateTimeOffset? DeletedAt,
    string? VolumeFileIdentity,
    long Revision,
    long LastSeenGeneration,
    long? NtfsChangeTimeTicks = null);

public sealed record FileEntryObservation(
    string RelativePath,
    IndexEntryType EntryType,
    long SizeBytes,
    DateTimeOffset CreatedAtFs,
    DateTimeOffset ModifiedAtFs,
    DateTimeOffset LastSeenAt,
    string? VolumeFileIdentity = null,
    long LastSeenGeneration = 0,
    long? NtfsChangeTimeTicks = null);

public sealed record ScanObservationContext
{
    public ScanObservationContext(ScanRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(run.Id, nameof(run));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(run.RootId, nameof(run));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(run.Generation, nameof(run));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(run.ExpectedPolicyRevision, nameof(run));
        if (run.CorrelationId == Guid.Empty)
        {
            throw new ArgumentException("A scan requires a correlation ID.", nameof(run));
        }

        Run = run;
    }

    public ScanRun Run { get; }
    public long ExpectedPolicyRevision => Run.ExpectedPolicyRevision;
}

public sealed class ScanContextReadException(Exception cause)
    : Exception("The scan observation context could not be read.", cause);

public sealed class IndexEntryExcludedException()
    : InvalidOperationException("The entry is excluded by the current root policy.");

public enum ScanObservationOutcome
{
    Applied,
    Conflict,
    Stale,
    Excluded,
}

public sealed record ScanObservationResult(
    ScanObservationOutcome Outcome, FileEntry? Entry = null, bool FirstObservation = false);

public enum HashEligibility
{
    Eligible,
    FileStale,
    ScanStale,
    Excluded,
}

public enum HashCommitOutcome
{
    Committed,
    Unchanged,
    FileStale,
    ScanStale,
    Excluded,
}

public interface IScanFileEntryRepository
{
    /// <exception cref="ScanContextReadException">Storage access prevented the check.</exception>
    Task<bool> IsScanContextCurrentAsync(ScanObservationContext context, CancellationToken cancellationToken = default);

    /// <exception cref="ScanContextReadException">Storage access prevented an eligibility check before writing.</exception>
    Task<ScanObservationResult> UpsertFromScanAsync(
        ScanObservationContext context,
        FileEntryObservation observation,
        CancellationToken cancellationToken = default);

    /// <exception cref="ScanContextReadException">Storage access prevented the check.</exception>
    Task<HashEligibility> CheckHashEligibilityAsync(
        ScanObservationContext context,
        long fileId,
        long expectedRevision,
        string expectedIdentity,
        CancellationToken cancellationToken = default);

    /// <exception cref="ScanContextReadException">Storage access prevented an eligibility check before publication.</exception>
    Task<HashCommitOutcome> TryCommitHashAsync(
        ScanObservationContext context,
        long fileId,
        long expectedRevision,
        string expectedIdentity,
        string sha256,
        CancellationToken cancellationToken = default);
}

public interface IFileEntryRepository
{
    // ID and path lookups return raw rows, including excluded entries. They do not authorize access.
    Task<FileEntry?> GetByIdAsync(long rootId, long id, CancellationToken cancellationToken = default);

    Task<FileEntry?> GetByPathAsync(
        long rootId,
        string relativePath,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FileEntry>> ListChildrenAsync(
        long rootId,
        string parentRelativePath,
        string? afterRelativePath,
        int limit,
        CancellationToken cancellationToken = default);

    /// <exception cref="IndexEntryExcludedException">The observation would insert a new excluded entry.</exception>
    Task<FileEntry> UpsertAsync(
        long rootId,
        FileEntryObservation observation,
        CancellationToken cancellationToken = default);

    Task<FileEntry?> RenameAsync(
        long rootId,
        string oldRelativePath,
        FileEntryObservation observation,
        CancellationToken cancellationToken = default);
}

public interface IIndexMaintenance
{
    Task<int> PurgeExpiredTombstonesAsync(DateTimeOffset now, CancellationToken cancellationToken);
    Task<RootCacheDrainResult?> DrainRootCacheAsync(long afterRootId, CancellationToken cancellationToken);
}

public readonly record struct RootCacheDrainResult(long RootId, bool Finished);
