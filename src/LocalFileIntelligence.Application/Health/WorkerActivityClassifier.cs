using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Health;

public static class WorkerActivityClassifier
{
    public static (ActivityReason Reason, bool RecordedFailure) Scan(
        ScanStatus status, ScanTerminalReason? reason, IEnumerable<RootEnumerationGap> gaps)
    {
        if (status is ScanStatus.Running or ScanStatus.Completed or ScanStatus.Cancelled)
        {
            return (ActivityReason.None, false);
        }

        if (status is not (ScanStatus.Failed or ScanStatus.Incomplete))
        {
            throw new InvalidDataException("Unclassified scan status.");
        }

        ActivityReason category = ActivityReason.Unknown;
        bool degrading = false;
        if (reason is ScanTerminalReason.CoverageGaps)
        {
            foreach (RootEnumerationGap gap in gaps.Order())
            {
                ActivityReason gapCategory = Gap(gap);
                bool degrades = ScanHealthClassifier.IsDegradingGap(gap);
                if (gapCategory == ActivityReason.Permission || (degrades && !degrading)
                    || category == ActivityReason.Unknown)
                {
                    category = gapCategory;
                }

                degrading |= degrades;
            }
        }
        else if (reason is { } terminal)
        {
            category = ScanReason(terminal);
            degrading = ScanHealthClassifier.ClassifyReason(terminal) == ScanReasonHealth.Degraded;
        }

        return (category, status == ScanStatus.Failed || degrading);
    }

    public static ActivityReason ScanReason(ScanTerminalReason reason) => reason switch
    {
        ScanTerminalReason.RootAccessDenied => ActivityReason.Permission,
        ScanTerminalReason.RootMissing => ActivityReason.RootUnavailable,
        ScanTerminalReason.VolumeUnavailable => ActivityReason.VolumeUnavailable,
        ScanTerminalReason.RootReplaced or ScanTerminalReason.RootUnsafe or ScanTerminalReason.UnsupportedFileSystem =>
            ActivityReason.ChangedOrUnverified,
        ScanTerminalReason.Deadline or ScanTerminalReason.Interrupted or ScanTerminalReason.PolicyReadFailed
            or ScanTerminalReason.ScanContextReadFailed or ScanTerminalReason.WriteFailed => ActivityReason.ServiceOrStorage,
        ScanTerminalReason.RootIneligible or ScanTerminalReason.RootNotFound or ScanTerminalReason.PolicyChanged
            or ScanTerminalReason.ScanContextStale => ActivityReason.ExpectedCoverage,
        ScanTerminalReason.ConsumerFailed or ScanTerminalReason.NativeProtocolError
            or ScanTerminalReason.NativeIoFailed or ScanTerminalReason.ExclusionPolicyMismatch
            or ScanTerminalReason.ProgressMismatch => ActivityReason.IndexingFailure,
        ScanTerminalReason.Cancelled => ActivityReason.None,
        ScanTerminalReason.CoverageGaps or ScanTerminalReason.Legacy => ActivityReason.Unknown,
        _ => throw new InvalidDataException("Unclassified scan reason."),
    };

    public static ActivityReason Gap(RootEnumerationGap gap) => gap switch
    {
        RootEnumerationGap.ChildDenied => ActivityReason.Permission,
        RootEnumerationGap.ChildReplaced or RootEnumerationGap.DirectoryVanished or RootEnumerationGap.FileVanished =>
            ActivityReason.ChangedOrUnverified,
        RootEnumerationGap.ChildBusy => ActivityReason.ItemInUse,
        RootEnumerationGap.InvalidMetadata or RootEnumerationGap.NormalizedPathConflict => ActivityReason.IndexingFailure,
        RootEnumerationGap.DepthLimit or RootEnumerationGap.UnsupportedName or RootEnumerationGap.UnsupportedCaseSensitivity
            or RootEnumerationGap.UnsupportedEntryType or RootEnumerationGap.ReparseNotFollowed
            or RootEnumerationGap.PlaceholderSkipped => ActivityReason.ExpectedCoverage,
        _ => throw new InvalidDataException("Unclassified scan gap."),
    };

    public static ActivityReason Path(PathJobOutcome outcome) => outcome switch
    {
        PathJobOutcome.PathAccessDenied or PathJobOutcome.RootAccessDenied => ActivityReason.Permission,
        PathJobOutcome.RootUnavailable => ActivityReason.RootUnavailable,
        PathJobOutcome.RootUnverified or PathJobOutcome.RootRecheckRequired or PathJobOutcome.PathUnsafe
            or PathJobOutcome.FileChanged => ActivityReason.ChangedOrUnverified,
        PathJobOutcome.PathBusy or PathJobOutcome.HashBusy => ActivityReason.ItemInUse,
        PathJobOutcome.JobDeadline or PathJobOutcome.ReconciliationDeferred or PathJobOutcome.StorageBusy
            or PathJobOutcome.StorageUnavailable or PathJobOutcome.LeaseLost => ActivityReason.ServiceOrStorage,
        PathJobOutcome.PathInvalidMetadata or PathJobOutcome.HashReadFailed or PathJobOutcome.NativeIoFailed
            or PathJobOutcome.NativeProtocolError => ActivityReason.IndexingFailure,
        PathJobOutcome.HashVerified or PathJobOutcome.HashCurrent or PathJobOutcome.HashRecent or PathJobOutcome.HashDeferred
            or PathJobOutcome.PathTombstoned or PathJobOutcome.PathAbsent or PathJobOutcome.JobStale or PathJobOutcome.Stopped =>
            ActivityReason.None,
        _ => throw new InvalidDataException("Unclassified path outcome."),
    };

    public static ActivityReason Probe(RootProbeFailure failure) => failure switch
    {
        RootProbeFailure.Unavailable => ActivityReason.RootUnavailable,
        RootProbeFailure.AccessDenied => ActivityReason.Permission,
        RootProbeFailure.Unverified => ActivityReason.ChangedOrUnverified,
        _ => throw new InvalidDataException("Unclassified root probe failure."),
    };

    public static ActivityReason Reconciliation(RootReconciliationIssue issue) => issue switch
    {
        RootReconciliationIssue.ClockRegression or RootReconciliationIssue.FinishDeadline
            or RootReconciliationIssue.WriteFailed or RootReconciliationIssue.StorageUnavailable
            or RootReconciliationIssue.StorageBusy or RootReconciliationIssue.SettlementRejected =>
            ActivityReason.ServiceOrStorage,
        _ => throw new InvalidDataException("Unclassified reconciliation issue."),
    };
}
