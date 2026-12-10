using System.Diagnostics.CodeAnalysis;
using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Enumeration;

public static class RootEnumerationLimits
{
    public const int MaximumDepth = 128;
}

public enum RootEnumerationMode
{
    Discovery,
    Metadata,
    MetadataAndHash,
}

public enum RootEnumerationGap
{
    DepthLimit,
    UnsupportedName,
    UnsupportedCaseSensitivity,
    UnsupportedEntryType,
    ReparseNotFollowed,
    PlaceholderSkipped,
    ChildDenied,
    ChildBusy,
    ChildReplaced,
    DirectoryVanished,
    FileVanished,
    InvalidMetadata,
    NormalizedPathConflict,
}

public enum RootEnumerationFailure
{
    RootIneligible,
    RootNotFound,
    RootAccessDenied,
    RootReplaced,
    RootUnsafe,
    VolumeUnavailable,
    UnsupportedFileSystem,
    PolicyChanged,
    PolicyReadFailed,
    Deadline,
    Cancelled,
    ConsumerFailed,
    NativeProtocolError,
    NativeIoFailed,
    ScanContextStale,
    ScanContextReadFailed,
    ExclusionPolicyMismatch,
    RootMissing,
    CheckpointWriteFailed,
}

public enum RootBindingLossKind { Missing, Replaced }

public sealed record RootBindingLoss(IndexRoot Root, RootBindingLossKind Kind)
{
    public ScanTerminalReason Reason => Kind switch
    {
        RootBindingLossKind.Missing => ScanTerminalReason.RootMissing,
        RootBindingLossKind.Replaced => ScanTerminalReason.RootReplaced,
        _ => throw new ArgumentOutOfRangeException(nameof(Kind)),
    };
}

public readonly record struct VerifiedRootProbe(PathJobOutcome? Failure, RootBindingLoss? Loss = null);

public sealed record RootEnumerationEntry(
    long RootId,
    long PolicyRevision,
    string RelativePath,
    IndexEntryType EntryType,
    string ObservedFileIdentity,
    FileAttributes ObservedAttributes);

public delegate ValueTask RootEnumerationConsumer(
    RootEnumerationEntry entry, Guid correlationId, CancellationToken cancellationToken);

public sealed record VerifiedRootMetadata(
    long RootId,
    long PolicyRevision,
    string RelativePath,
    IndexEntryType EntryType,
    long SizeBytes,
    DateTimeOffset CreatedAtFs,
    DateTimeOffset ModifiedAtFs,
    string VolumeFileIdentity,
    long? NtfsChangeTimeTicks = null);

public enum RootMetadataOutcome
{
    Continue,
    ConflictGap,
    StopStale,
    StopContextReadFailed,
    StopVolumeUnavailable,
    StopExclusionPolicyMismatch,
    StopCheckpointWriteFailed,
}

public delegate ValueTask<RootMetadataOutcome> RootMetadataConsumer(
    VerifiedRootMetadata entry, Guid correlationId, CancellationToken cancellationToken);

public delegate ValueTask<RootMetadataOutcome> RootMetadataHashConsumer(
    VerifiedRootMetadata entry, IVerifiedFileHash? hash, Guid correlationId, CancellationToken cancellationToken);

public enum FileHashOutcome
{
    Verified,
    Busy,
    Changed,
    ReadFailed,
    VolumeUnavailable,
}

public sealed record FileHashResult(FileHashOutcome Outcome, string? Digest = null);

public interface IVerifiedFileHash
{
    // Must be awaited within the current file's consumer; the capability is single-use.
    ValueTask<FileHashResult> HashAsync(CancellationToken cancellationToken);

    void Invalidate();
}

public abstract record RootEnumerationRecord
{
    private RootEnumerationRecord() { }

    public sealed record Entry(RootEnumerationEntry Discovery) : RootEnumerationRecord;
    public sealed record VerifiedEntry(VerifiedRootMetadata Metadata, IVerifiedFileHash? Hash = null) : RootEnumerationRecord;
    public sealed record PolicySkip : RootEnumerationRecord;
    public sealed record Gap(RootEnumerationGap Reason) : RootEnumerationRecord;
    public sealed record Fatal(RootEnumerationFailure Reason) : RootEnumerationRecord;
}

public sealed record RootEnumerationResult(
    long RootId,
    Guid CorrelationId,
    IReadOnlyDictionary<RootEnumerationGap, long> GapCounts,
    RootEnumerationFailure? Failure,
    bool VerifiedEnd)
{
    internal Exception? FailureCause { get; init; }
    internal bool BindingVerifiedAtEnd { get; init; }
    internal RootBindingLoss? BindingLoss { get; init; }

    public bool Exhausted => VerifiedEnd && Failure is null && GapCounts.Count == 0;

    public ScanTerminalReason? ToTerminalReason() => Exhausted ? null
        : Failure is { } failure ? ScanDiagnostics.FromWalkFailure(failure) : ScanTerminalReason.CoverageGaps;
}

public interface IEnrolledTreeReader
{
    IEnrolledTreeCursor Open(
        IndexRoot root, RootExclusionSnapshot exclusions, int maximumDepth,
        RootEnumerationMode mode = RootEnumerationMode.Discovery);
}

public interface IEnrolledTreeCursor : IDisposable
{
    // False means explicit exhaustion, not failure. A fatal record ends the walk.
    bool TryReadNext([NotNullWhen(true)] out RootEnumerationRecord? record, CancellationToken cancellationToken);

    // Discard the subtree of the most recently delivered verified directory, before reading again.
    void SkipLastDirectory();

    RootEnumerationFailure? RecheckRoot(CancellationToken cancellationToken);
}
