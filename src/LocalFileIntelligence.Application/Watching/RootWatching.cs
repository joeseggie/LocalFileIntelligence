using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Watching;

public enum RootWatchAction
{
    Created,
    Changed,
    Deleted,
    RenameOld,
    RenameNew,
}

public readonly struct RootWatchRecord(RootWatchAction action, string relativeName)
{
    public RootWatchAction Action { get; } = action;
    public string RelativeName { get; } = relativeName;
}

public readonly struct RootWatchNotification
{
    private RootWatchNotification(ReadOnlyMemory<RootWatchRecord> records, bool lost, RootWatchFailure? failure) =>
        (Records, Lost, Failure) = (records, lost, failure);

    public ReadOnlyMemory<RootWatchRecord> Records { get; }
    public bool Lost { get; }
    public RootWatchFailure? Failure { get; }

    public static RootWatchNotification ForRecords(ReadOnlyMemory<RootWatchRecord> records) => new(records, false, null);
    public static RootWatchNotification Loss => new(default, true, null);
    public static RootWatchNotification Failed(RootWatchFailure failure) => new(default, false, failure);
}

public enum RootWatchFailureReason
{
    Missing,
    Replaced,
    Unsafe,
    AccessDenied,
    Unavailable,
    SharingViolation,
    NativeFailure,
    Deadline,
    CancellationFailed,
}

public sealed record RootWatchFailure(RootWatchFailureReason Reason, int? NativeError = null);

public abstract record RootWatchArmResult
{
    private RootWatchArmResult() { }

    public sealed record Armed(IRootWatchSubscription Subscription) : RootWatchArmResult;
    public sealed record Rejected(RootWatchFailure Failure) : RootWatchArmResult;
}

public interface IRootWatchSubscription : IAsyncDisposable
{
    RootWatchFailure? Recheck(IndexRoot root, CancellationToken cancellationToken);

    // Set synchronously by the first DisposeAsync call, before native completion drains.
    RootWatchFailure? CancellationFailure { get; }
}

public interface IRootWatcherFactory
{
    RootWatchFailure? Probe(IndexRoot root, CancellationToken cancellationToken);

    RootWatchArmResult Arm(
        IndexRoot root, Action<RootWatchNotification> report, CancellationToken cancellationToken);
}
