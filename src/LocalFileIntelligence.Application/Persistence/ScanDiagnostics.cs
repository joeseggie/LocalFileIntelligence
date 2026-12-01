using System.Collections.Frozen;
using LocalFileIntelligence.Application.Enumeration;

namespace LocalFileIntelligence.Application.Persistence;

public enum ScanTerminalReason
{
    RootIneligible,
    RootNotFound,
    RootMissing,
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
    CoverageGaps,
    WriteFailed,
    ProgressMismatch,
    Interrupted,
    Legacy,
}

public enum ScanRootEffect
{
    None,
    ReadyOrPending,
    Pending,
    Error,
}

public readonly record struct ScanTermination(string Code, ScanStatus Status, ScanRootEffect RootEffect);

public static class ScanDiagnostics
{
    public const string LegacyCode = "legacy";

    private static readonly FrozenDictionary<ScanTerminalReason, ScanTermination> Terminations =
        new Dictionary<ScanTerminalReason, ScanTermination>
        {
            [ScanTerminalReason.RootIneligible] = Incomplete("root_ineligible"),
            [ScanTerminalReason.RootNotFound] = new("root_not_found", ScanStatus.Incomplete, ScanRootEffect.None),
            [ScanTerminalReason.RootMissing] = Failed("root_missing"),
            [ScanTerminalReason.RootAccessDenied] = Failed("root_access_denied"),
            [ScanTerminalReason.RootReplaced] = Failed("root_replaced"),
            [ScanTerminalReason.RootUnsafe] = Failed("root_unsafe"),
            [ScanTerminalReason.VolumeUnavailable] = Failed("volume_unavailable"),
            [ScanTerminalReason.UnsupportedFileSystem] = Failed("unsupported_file_system"),
            [ScanTerminalReason.PolicyChanged] = Incomplete("policy_changed"),
            [ScanTerminalReason.PolicyReadFailed] = Incomplete("policy_read_failed"),
            [ScanTerminalReason.Deadline] = Incomplete("deadline"),
            [ScanTerminalReason.Cancelled] = new("cancelled", ScanStatus.Cancelled, ScanRootEffect.Pending),
            [ScanTerminalReason.ConsumerFailed] = Incomplete("consumer_failed"),
            [ScanTerminalReason.NativeProtocolError] = Incomplete("native_protocol_error"),
            [ScanTerminalReason.NativeIoFailed] = Incomplete("native_io_failed"),
            [ScanTerminalReason.ScanContextStale] = Incomplete("scan_context_stale"),
            [ScanTerminalReason.ScanContextReadFailed] = Incomplete("scan_context_read_failed"),
            [ScanTerminalReason.ExclusionPolicyMismatch] = Incomplete("exclusion_policy_mismatch"),
            [ScanTerminalReason.CoverageGaps] = Incomplete("coverage_gaps"),
            [ScanTerminalReason.WriteFailed] = Incomplete("write_failed"),
            [ScanTerminalReason.ProgressMismatch] = Failed("progress_mismatch"),
            [ScanTerminalReason.Interrupted] = Incomplete("interrupted"),
        }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, ScanTerminalReason> TerminalCodes =
        Terminations.ToFrozenDictionary(pair => pair.Value.Code, pair => pair.Key, StringComparer.Ordinal);

    private static readonly FrozenDictionary<RootEnumerationGap, string> GapCodes =
        new Dictionary<RootEnumerationGap, string>
        {
            [RootEnumerationGap.DepthLimit] = "depth_limit",
            [RootEnumerationGap.UnsupportedName] = "unsupported_name",
            [RootEnumerationGap.UnsupportedCaseSensitivity] = "unsupported_case_sensitivity",
            [RootEnumerationGap.UnsupportedEntryType] = "unsupported_entry_type",
            [RootEnumerationGap.ReparseNotFollowed] = "reparse_not_followed",
            [RootEnumerationGap.PlaceholderSkipped] = "placeholder_skipped",
            [RootEnumerationGap.ChildDenied] = "child_denied",
            [RootEnumerationGap.ChildBusy] = "child_busy",
            [RootEnumerationGap.ChildReplaced] = "child_replaced",
            [RootEnumerationGap.DirectoryVanished] = "directory_vanished",
            [RootEnumerationGap.FileVanished] = "file_vanished",
            [RootEnumerationGap.InvalidMetadata] = "invalid_metadata",
            [RootEnumerationGap.NormalizedPathConflict] = "normalized_path_conflict",
        }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, RootEnumerationGap> Gaps =
        GapCodes.ToFrozenDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);

    public static ScanTermination Describe(ScanTerminalReason reason) =>
        Terminations.TryGetValue(reason, out ScanTermination termination)
            ? termination : throw new ArgumentOutOfRangeException(nameof(reason), "The scan reason cannot be written.");

    public static ScanTerminalReason? ParseTerminalCode(string code) =>
        TerminalCodes.TryGetValue(code, out ScanTerminalReason reason) ? reason : null;

    public static string GapCode(RootEnumerationGap gap) =>
        GapCodes.TryGetValue(gap, out string? code) ? code : throw new ArgumentOutOfRangeException(nameof(gap));

    public static RootEnumerationGap? ParseGapCode(string code) =>
        Gaps.TryGetValue(code, out RootEnumerationGap gap) ? gap : null;

    internal static ScanTerminalReason FromWalkFailure(RootEnumerationFailure failure) => failure switch
    {
        RootEnumerationFailure.RootIneligible => ScanTerminalReason.RootIneligible,
        RootEnumerationFailure.RootNotFound => ScanTerminalReason.RootNotFound,
        RootEnumerationFailure.RootMissing => ScanTerminalReason.RootMissing,
        RootEnumerationFailure.RootAccessDenied => ScanTerminalReason.RootAccessDenied,
        RootEnumerationFailure.RootReplaced => ScanTerminalReason.RootReplaced,
        RootEnumerationFailure.RootUnsafe => ScanTerminalReason.RootUnsafe,
        RootEnumerationFailure.VolumeUnavailable => ScanTerminalReason.VolumeUnavailable,
        RootEnumerationFailure.UnsupportedFileSystem => ScanTerminalReason.UnsupportedFileSystem,
        RootEnumerationFailure.PolicyChanged => ScanTerminalReason.PolicyChanged,
        RootEnumerationFailure.PolicyReadFailed => ScanTerminalReason.PolicyReadFailed,
        RootEnumerationFailure.Deadline => ScanTerminalReason.Deadline,
        RootEnumerationFailure.Cancelled => ScanTerminalReason.Cancelled,
        RootEnumerationFailure.ConsumerFailed => ScanTerminalReason.ConsumerFailed,
        RootEnumerationFailure.NativeProtocolError => ScanTerminalReason.NativeProtocolError,
        RootEnumerationFailure.NativeIoFailed => ScanTerminalReason.NativeIoFailed,
        RootEnumerationFailure.ScanContextStale => ScanTerminalReason.ScanContextStale,
        RootEnumerationFailure.ScanContextReadFailed => ScanTerminalReason.ScanContextReadFailed,
        RootEnumerationFailure.ExclusionPolicyMismatch => ScanTerminalReason.ExclusionPolicyMismatch,
        RootEnumerationFailure.CheckpointWriteFailed => ScanTerminalReason.WriteFailed,
        _ => throw new ArgumentOutOfRangeException(nameof(failure)),
    };

    private static ScanTermination Incomplete(string code) =>
        new(code, ScanStatus.Incomplete, ScanRootEffect.ReadyOrPending);

    private static ScanTermination Failed(string code) =>
        new(code, ScanStatus.Failed, ScanRootEffect.Error);
}
