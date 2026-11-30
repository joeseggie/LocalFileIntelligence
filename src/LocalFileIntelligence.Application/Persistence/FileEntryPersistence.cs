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
    public ScanObservationContext(ScanRun run, long expectedPolicyRevision)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(run.Id, nameof(run));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(run.RootId, nameof(run));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(run.Generation, nameof(run));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedPolicyRevision);
        Run = run;
        ExpectedPolicyRevision = expectedPolicyRevision;
    }

    public ScanRun Run { get; }
    public long ExpectedPolicyRevision { get; }
}

public sealed class ScanContextReadException(Exception cause)
    : Exception("The scan observation context could not be read.", cause);

public enum ScanObservationOutcome
{
    Applied,
    Conflict,
    Stale,
}

public sealed record ScanObservationResult(ScanObservationOutcome Outcome, FileEntry? Entry = null);

public enum HashCommitOutcome
{
    Committed,
    Unchanged,
    FileStale,
    ScanStale,
    PolicyBlocked,
}

public interface IScanFileEntryRepository
{
    /// <exception cref="ScanContextReadException">Storage access prevented the check.</exception>
    Task<bool> IsScanContextCurrentAsync(ScanObservationContext context, CancellationToken cancellationToken = default);

    Task<ScanObservationResult> UpsertFromScanAsync(
        ScanObservationContext context,
        FileEntryObservation observation,
        CancellationToken cancellationToken = default);

    /// <exception cref="ScanContextReadException">Storage access prevented the check.</exception>
    Task<bool> HasHashBlockingExclusionsAsync(long rootId, CancellationToken cancellationToken = default);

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

    Task<FileEntry> UpsertAsync(
        long rootId,
        FileEntryObservation observation,
        CancellationToken cancellationToken = default);

    Task<FileEntry?> RenameAsync(
        long rootId,
        string oldRelativePath,
        FileEntryObservation observation,
        CancellationToken cancellationToken = default);

    Task<FileEntry?> TombstoneAsync(
        long rootId,
        string relativePath,
        DateTimeOffset deletedAt,
        CancellationToken cancellationToken = default);
}
