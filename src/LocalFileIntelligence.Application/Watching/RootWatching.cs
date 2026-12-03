using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Watching;

[Flags]
public enum RootWatchSignal
{
    None = 0,
    Created = 1,
    Changed = 2,
    Renamed = 4,
    Deleted = 8,
    Loss = 16,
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

    // Available once disposal has drained all native access to the subscription.
    RootWatchFailure? CancellationFailure { get; }
}

public interface IRootWatcherFactory
{
    RootWatchFailure? Probe(IndexRoot root, CancellationToken cancellationToken);

    RootWatchArmResult Arm(
        IndexRoot root, Action<RootWatchSignal, RootWatchFailure?> report, CancellationToken cancellationToken);
}
