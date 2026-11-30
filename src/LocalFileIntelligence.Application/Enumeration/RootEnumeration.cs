using System.Diagnostics.CodeAnalysis;
using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Enumeration;

public static class RootEnumerationLimits
{
    public const int MaximumDepth = 128;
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
}

public sealed record RootEnumerationEntry(
    long RootId,
    long PolicyRevision,
    string RelativePath,
    IndexEntryType EntryType,
    string ObservedFileIdentity,
    FileAttributes ObservedAttributes);

public delegate ValueTask RootEnumerationConsumer(
    RootEnumerationEntry entry, Guid correlationId, CancellationToken cancellationToken);

public abstract record RootEnumerationRecord
{
    private RootEnumerationRecord() { }

    public sealed record Entry(RootEnumerationEntry Discovery) : RootEnumerationRecord;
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
    public bool Exhausted => VerifiedEnd && Failure is null && GapCounts.Count == 0;

    public ScanStatus? ToNonSuccessStatus() => Exhausted ? null
        : Failure == RootEnumerationFailure.Cancelled ? ScanStatus.Cancelled
        : ScanStatus.Incomplete;
}

public interface IEnrolledTreeReader
{
    IEnrolledTreeCursor Open(IndexRoot root, int maximumDepth);
}

public interface IEnrolledTreeCursor : IDisposable
{
    // False means explicit exhaustion, not failure. A fatal record ends the walk.
    bool TryReadNext([NotNullWhen(true)] out RootEnumerationRecord? record, CancellationToken cancellationToken);

    RootEnumerationFailure? RecheckRoot(CancellationToken cancellationToken);
}
