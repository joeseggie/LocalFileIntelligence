using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Desktop.Search;
using LocalFileIntelligence.Desktop.Tray;
using LocalFileIntelligence.Infrastructure.Ipc;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace LocalFileIntelligence.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly SearchViewModel _search;
    private readonly AppWindow _appWindow;
    private SearchState? _rendered;
    private SearchRootOption[] _rootOptions = [];
    private IReadOnlyList<SearchResultRow>? _rows;
    private bool _ready;
    private bool _rendering;
    private bool _searchPresented;
    private bool _windowVisible = true;

    internal DashboardViewModel ViewModel { get; }

    public MainWindow()
    {
        DashboardStatusReader reader = new();
        DashboardRefreshController dashboard = new(reader.ReadAsync, TimeProvider.System,
            action => DispatcherQueue.TryEnqueue(() => action()), OwnerControlAdmission.Shared, OwnerControlGate.Shared);
        ViewModel = new DashboardViewModel(dashboard);
        _search = new SearchViewModel(new DirectoryExplorerReader(), TryPostSearch);
        InitializeComponent();
        _appWindow = AppWindow;
        Sections.SelectedItem = StatusTab;
        _search.StateChanged += RenderSearch;
        _search.StatusChanged += OnSearchStatusChanged;
        VisibilityChanged += OnVisibilityChanged;
        Activated += OnActivationChanged;
        _appWindow.Changed += OnPlacementChanged;
        Closed += OnClosed;
        _ready = true;
        UpdatePresentation();
    }

    private bool TryPostSearch(Action action)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            return DispatcherQueue.TryEnqueue(() => action());
        }

        action();
        return true;
    }

    private void OnSectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => UpdatePresentation();

    private void OnVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
    {
        _windowVisible = args.Visible;
        UpdatePresentation();
    }

    private void OnActivationChanged(object sender, WindowActivatedEventArgs args) => UpdatePresentation();
    private void OnPlacementChanged(AppWindow sender, AppWindowChangedEventArgs args) => UpdatePresentation();

    private void UpdatePresentation()
    {
        if (!_ready)
        {
            return;
        }

        bool selected = Sections.SelectedItem == SearchTab;
        bool visible = _windowVisible && _appWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        _searchPresented = visible && selected;
        SearchSection.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        StatusSection.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        ViewModel.SetVisible(visible && !selected);
        _search.SetPresentation(visible, selected);
    }

    private void OnModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_ready && !_rendering && ModeBox.SelectedIndex >= 0)
        {
            _search.SetMode(ModeBox.SelectedIndex == 0 ? SearchMode.Metadata : SearchMode.FullText);
        }
    }

    private void OnRootChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_ready && !_rendering && RootBox.SelectedItem is SearchRootOption root)
        {
            _search.SelectRoot(root.Id);
        }
    }

    private void OnQueryChanged(object sender, TextChangedEventArgs args)
    {
        if (_ready && sender is TextBox input)
        {
            _search.SetQuery(input.Text);
        }
    }

    private void OnExtensionsChanged(object sender, TextChangedEventArgs args)
    {
        if (_ready && sender is TextBox input)
        {
            _search.SetExtensions(input.Text);
        }
    }

    private void OnSearchInputKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter && _search.State.CanSearch)
        {
            args.Handled = true;
            _search.Submit();
        }
    }

    private void OnSubmit(object sender, RoutedEventArgs args) => _search.Submit();
    private void OnCancel(object sender, RoutedEventArgs args) => _search.Cancel();
    private void OnNext(object sender, RoutedEventArgs args) => _search.Continue();
    private void OnRetry(object sender, RoutedEventArgs args) => _search.Retry();
    private void OnRefreshRoots(object sender, RoutedEventArgs args) => _search.RefreshRoots();

    private void RenderSearch(SearchState state)
    {
        _rendering = true;
        try
        {
            if (_rendered?.Mode != state.Mode || !ReferenceEquals(_rendered?.Roots, state.Roots))
            {
                var roots = state.EligibleRoots.ToArray();
                _rootOptions = roots.Length > 0 ? [SearchRootOption.All, .. roots] : [];
                RootBox.ItemsSource = _rootOptions;
            }

            RootBox.SelectedItem = state.MustSelectRoot ? null : _rootOptions.FirstOrDefault(root => root.Id == state.RootId);
            ModeBox.IsEnabled = state.View != SearchView.LoadingRoots;
            RootBox.IsEnabled = ModeBox.IsEnabled && _rootOptions.Length > 0;
            ExtensionBox.IsEnabled = state.Mode == SearchMode.Metadata;
            SubmitButton.IsEnabled = state.CanSearch;
            CancelButton.IsEnabled = state.IsLoading;
            NextButton.IsEnabled = state.CanContinue;
            RetryButton.IsEnabled = state.CanRetry;
            RestartButton.IsEnabled = state.CanRestart;
            RefreshRootsButton.IsEnabled = !state.IsLoading;

            var rows = state.View == SearchView.LoadingRoots ? null : state.Page?.Rows;
            if (!ReferenceEquals(_rows, rows))
            {
                ResultList.ItemsSource = _rows = rows;
            }

            _rendered = state;
        }
        finally
        {
            _rendering = false;
        }
    }

    private void OnSearchStatusChanged(string status)
    {
        SearchStatus.Text = status;
        if (_searchPresented)
        {
            FrameworkElementAutomationPeer.CreatePeerForElement(SearchStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        _ready = false;
        VisibilityChanged -= OnVisibilityChanged;
        Activated -= OnActivationChanged;
        _appWindow.Changed -= OnPlacementChanged;
        Closed -= OnClosed;
        _search.StateChanged -= RenderSearch;
        _search.StatusChanged -= OnSearchStatusChanged;
        ResultList.ItemsSource = null;
        _rows = null;
        _rendered = null;
        RootBox.ItemsSource = null;
        _rootOptions = [];
        Task drain = Task.WhenAll(_search.DisposeAsync().AsTask(), ViewModel.DisposeAsync().AsTask());
        await DesktopOperation.WaitAsync(drain, TimeProvider.System).ConfigureAwait(false);
    }
}
