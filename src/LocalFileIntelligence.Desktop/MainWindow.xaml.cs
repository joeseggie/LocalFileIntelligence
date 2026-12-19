using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Infrastructure.Ipc;
using Microsoft.UI.Xaml;

namespace LocalFileIntelligence.Desktop;

public sealed partial class MainWindow : Window
{
    internal DashboardViewModel ViewModel { get; }

    public MainWindow()
    {
        DashboardStatusReader reader = new();
        ViewModel = new DashboardViewModel(reader.ReadAsync, action => DispatcherQueue.TryEnqueue(() => action()));
        InitializeComponent();
        VisibilityChanged += OnVisibilityChanged;
        Closed += OnClosed;
        ViewModel.SetVisible(true);
    }

    private void OnVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args) =>
        ViewModel.SetVisible(args.Visible);

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        VisibilityChanged -= OnVisibilityChanged;
        Closed -= OnClosed;
        await ViewModel.DisposeAsync();
    }
}
