using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.Desktop.Dashboard;

internal sealed class DashboardViewModel : ObservableObject, IAsyncDisposable
{
    private readonly DashboardRefreshController _controller;
    private string _status = "Connecting to the service.";

    internal DashboardViewModel(Func<CancellationToken, Task<DashboardReadOutcome>> read, Func<Action, bool> tryPost)
    {
        _controller = new DashboardRefreshController(read, TimeProvider.System, tryPost);
        _controller.StateChanged += OnStateChanged;
        RefreshCommand = new RelayCommand(_controller.Refresh);
    }

    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public IRelayCommand RefreshCommand { get; }

    internal void SetVisible(bool visible) => _controller.SetVisible(visible);

    public async ValueTask DisposeAsync()
    {
        _controller.StateChanged -= OnStateChanged;
        await _controller.DisposeAsync();
    }

    private void OnStateChanged(DashboardState state)
    {
        Status = state.IsRefreshing ? "Checking service status." : state.Outcome.State switch
        {
            DashboardReadState.Connecting => "Connecting to the service.",
            DashboardReadState.Ready => $"Service status: {state.Outcome.Phase}.",
            DashboardReadState.Starting => "The service is starting.",
            DashboardReadState.Stopping => "The service is stopping.",
            DashboardReadState.AccessDenied => "Access to the service was denied.",
            DashboardReadState.IdentityUnverified => "The service identity could not be verified.",
            DashboardReadState.Incompatible => "The service is not compatible with this app.",
            DashboardReadState.TimedOut => "The service did not respond in time.",
            DashboardReadState.ServiceNotReachable or DashboardReadState.ServiceBusyOrUnavailable =>
                "The service is unavailable or busy.",
            _ => "Service status is unavailable.",
        };
        if (state.IsStale)
        {
            Status += " The last status may be out of date.";
        }

        if (state.RefreshNotice is { } notice)
        {
            Status = notice;
        }
    }
}
