using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class DashboardViewModelTests
{
    [Theory]
    [InlineData(DashboardReadState.Ready, "Service status: Idle.")]
    [InlineData(DashboardReadState.AccessDenied, "Access to the service was denied.")]
    [InlineData(DashboardReadState.ServiceNotReachable, "The service is unavailable or busy.")]
    public async Task PresentsServiceOutcomes(DashboardReadState outcome, string expected)
    {
        TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using DashboardViewModel viewModel = CreateViewModel(
            _ => Task.FromResult(new DashboardReadOutcome(outcome, DashboardServicePhase.Idle)));
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.Status) && viewModel.Status == expected)
            {
                changed.TrySetResult();
            }
        };

        viewModel.SetVisible(true);

        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expected, viewModel.Status);
    }

    [Fact]
    public async Task HidingCancelsPendingRead()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using DashboardViewModel viewModel = CreateViewModel(async token =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                canceled.TrySetResult();
                throw;
            }
        });

        viewModel.SetVisible(true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        viewModel.SetVisible(false);

        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static DashboardViewModel CreateViewModel(Func<CancellationToken, Task<DashboardReadOutcome>> read) =>
        new(new(read, TimeProvider.System, action => { action(); return true; }, new(), new()));
}
