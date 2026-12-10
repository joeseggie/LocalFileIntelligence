using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Health;

public enum ScanReasonHealth
{
    Degraded,
    CoverageOnly,
    Cancelled,
    Unknown,
}

public static class ScanHealthClassifier
{
    public static bool HasOnlyExpectedGaps(IReadOnlyDictionary<RootEnumerationGap, long> gaps) =>
        gaps.Count > 0 && !gaps.Keys.Any(IsDegradingGap);

    internal static bool HasVerifiedExpectedCoverage(RootEnumerationResult result) =>
        result.Failure is null && result.BindingVerifiedAtEnd && HasOnlyExpectedGaps(result.GapCounts);

    public static ScanReasonHealth ClassifyReason(ScanTerminalReason reason) => reason switch
    {
        ScanTerminalReason.RootMissing or ScanTerminalReason.RootAccessDenied or ScanTerminalReason.RootReplaced
            or ScanTerminalReason.RootUnsafe or ScanTerminalReason.VolumeUnavailable or ScanTerminalReason.UnsupportedFileSystem
            or ScanTerminalReason.PolicyReadFailed or ScanTerminalReason.Deadline or ScanTerminalReason.ConsumerFailed
            or ScanTerminalReason.NativeProtocolError or ScanTerminalReason.NativeIoFailed or ScanTerminalReason.ScanContextReadFailed
            or ScanTerminalReason.ExclusionPolicyMismatch or ScanTerminalReason.WriteFailed or ScanTerminalReason.ProgressMismatch
            or ScanTerminalReason.Interrupted => ScanReasonHealth.Degraded,
        ScanTerminalReason.RootIneligible or ScanTerminalReason.RootNotFound or ScanTerminalReason.PolicyChanged
            or ScanTerminalReason.ScanContextStale or ScanTerminalReason.CoverageGaps => ScanReasonHealth.CoverageOnly,
        ScanTerminalReason.Cancelled => ScanReasonHealth.Cancelled,
        ScanTerminalReason.Legacy => ScanReasonHealth.Unknown,
        _ => throw new InvalidDataException("The scan reason has no health classification."),
    };

    public static bool IsDegradingGap(RootEnumerationGap gap) => gap switch
    {
        RootEnumerationGap.ChildDenied or RootEnumerationGap.ChildBusy or RootEnumerationGap.ChildReplaced
            or RootEnumerationGap.DirectoryVanished or RootEnumerationGap.FileVanished or RootEnumerationGap.InvalidMetadata
            or RootEnumerationGap.NormalizedPathConflict => true,
        RootEnumerationGap.DepthLimit or RootEnumerationGap.UnsupportedName or RootEnumerationGap.UnsupportedCaseSensitivity
            or RootEnumerationGap.UnsupportedEntryType or RootEnumerationGap.ReparseNotFollowed
            or RootEnumerationGap.PlaceholderSkipped => false,
        _ => throw new InvalidDataException("The scan gap has no health classification."),
    };
}
