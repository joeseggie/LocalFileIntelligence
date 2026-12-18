namespace LocalFileIntelligence.Desktop.Tray;

internal enum DesktopOperationOutcome
{
    Completed,
    Failed,
    TimedOut,
}

internal static class DesktopOperation
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);

    internal static async Task<DesktopOperationOutcome> WaitAsync(
        Task work, TimeProvider clock, CancellationToken cancellationToken = default)
    {
        // Observe faults even when the caller can no longer wait for the underlying operation.
        Task<DesktopOperationOutcome> result = work.ContinueWith(static completed =>
        {
            _ = completed.Exception;
            return completed.IsCompletedSuccessfully ? DesktopOperationOutcome.Completed : DesktopOperationOutcome.Failed;
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        try
        {
            return await result.WaitAsync(Budget, clock, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return DesktopOperationOutcome.TimedOut;
        }
    }

    internal static bool TryPost(Func<Action, bool> tryPost, Action action)
    {
        try
        {
            return tryPost(action);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
