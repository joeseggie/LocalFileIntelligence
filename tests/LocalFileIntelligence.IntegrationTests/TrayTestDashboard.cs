using System.Threading.Channels;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Desktop.Tray;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.IntegrationTests;

internal static class TrayTestDashboard
{
    internal static DashboardRefreshController Create(
        Func<CancellationToken, Task<DashboardReadOutcome>> read, TimeProvider clock, TrayTestDispatcher dispatcher) =>
        new(read, clock, dispatcher.TryPost);

    internal static DashboardReadOutcome Ready(DashboardHealth health = DashboardHealth.Healthy) =>
        new(DashboardReadState.Ready, DashboardServicePhase.Idle, new()
        {
            EvaluatedAt = new(2026, 8, 24, 0, 0, 0, TimeSpan.Zero),
            Health = health,
            Totals = new()
            {
                RegisteredRoots = 1,
                EnabledRoots = 1,
                CountedRoots = 1,
                Inventory = new() { Files = 867539, Directories = 0 },
                Jobs = new() { Queued = 0, Running = 0, ExpiredRunning = 0 },
            },
            Roots =
            [
                new()
                {
                    RootId = 921486,
                    Enabled = true,
                    Status = RootStatus.Ready,
                    Health = health,
                    Inventory = new() { Files = 867539, Directories = 0 },
                    InventoryOmission = null,
                    Jobs = new() { Queued = 0, Running = 0, ExpiredRunning = 0 },
                    LatestScan = null,
                },
            ],
        }, CorrelationId: new Guid("69f029e0-38a3-4f91-a101-cb11817931bb"));
}

internal sealed class TrayTestDispatcher
{
    private readonly Channel<Action> _posts = Channel.CreateUnbounded<Action>();

    internal bool TryPost(Action action) => _posts.Writer.TryWrite(action);

    internal async Task RunUntilAsync(Func<bool> done, CancellationToken token)
    {
        while (!done())
        {
            Action callback = await _posts.Reader.ReadAsync(token);
            callback();
        }
    }

    internal void RunPending()
    {
        while (_posts.Reader.TryRead(out Action? callback))
        {
            callback();
        }
    }
}

internal sealed class TrayTestShell : ITrayWindow, ITrayEntry
{
    internal List<string> Calls { get; } = [];
    internal bool CanRegister { get; set; } = true;
    internal bool Registered { get; private set; }
    internal string? Status { get; private set; }
    internal Action? Closing { get; set; }

    public void ShowAndRestore() => Calls.Add("show");

    public void Activate() => Calls.Add("activate");

    public void Hide() => Calls.Add("hide");

    public void Close()
    {
        Calls.Add("close");
        Closing?.Invoke();
    }

    public bool TryRegister(string status)
    {
        Calls.Add("register");
        Registered = CanRegister;
        Status = Registered ? status : null;
        return Registered;
    }

    public bool TryUpdate(string status)
    {
        Assert.True(Registered);
        Status = status;
        return true;
    }

    public void Remove()
    {
        Calls.Add("remove");
        Registered = false;
        Status = null;
    }
}
