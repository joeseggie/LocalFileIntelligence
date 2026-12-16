using LocalFileIntelligence.Indexer;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class RootScanCancellationTests
{
    [Fact]
    public void PolicyChangeCancelsOnlyStaleScansAndRejectsLaterStaleAdmission()
    {
        RootScanCancellation cancellation = new();
        using CancellationTokenSource stopping = new();
        using RootScanCancellation.Lease stale = cancellation.BeginScan(1, 1, stopping.Token);
        using RootScanCancellation.Lease current = cancellation.BeginScan(1, 2, stopping.Token);
        using RootScanCancellation.Lease otherRoot = cancellation.BeginScan(2, 1, stopping.Token);

        cancellation.CancelStale(1, currentPolicyRevision: 2);

        Assert.True(stale.Token.IsCancellationRequested);
        Assert.False(current.Token.IsCancellationRequested);
        Assert.False(otherRoot.Token.IsCancellationRequested);

        using RootScanCancellation.Lease lateStale = cancellation.BeginScan(1, 1, stopping.Token);
        Assert.True(lateStale.Token.IsCancellationRequested);

        cancellation.CancelStale(2, currentPolicyRevision: null);
        Assert.True(otherRoot.Token.IsCancellationRequested);
    }
}
