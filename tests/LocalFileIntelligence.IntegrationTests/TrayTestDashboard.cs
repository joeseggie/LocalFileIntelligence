using System.Threading.Channels;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop;
using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Desktop.Tray;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.IntegrationTests;

internal static class TrayTestDashboard
{
    internal static DashboardRefreshController Create(
        Func<CancellationToken, Task<DashboardReadOutcome>> read, TimeProvider clock, TrayTestDispatcher dispatcher,
        OwnerControlAdmission? admission = null) =>
        new(read, clock, dispatcher.TryPost, admission ?? new OwnerControlAdmission(), new());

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
    internal List<string> StatusHistory { get; } = [];
    internal bool CanRegister { get; set; } = true;
    internal bool CanUpdate { get; set; } = true;
    internal bool Registered { get; private set; }
    internal string? Status { get; private set; }
    internal Action<string>? BeforeEffect { get; set; }
    internal Action? Closing { get; set; }

    public void ShowAndRestore() => Record("show");

    public void Activate() => Record("activate");

    public void Hide() => Record("hide");

    public void Close()
    {
        Record("close");
        Closing?.Invoke();
    }

    public bool TryRegister(string status)
    {
        Record("register");
        StatusHistory.Add(status);
        Registered = CanRegister;
        Status = Registered ? status : null;
        return Registered;
    }

    public bool TryUpdate(string status)
    {
        Assert.True(Registered);
        StatusHistory.Add(status);
        BeforeEffect?.Invoke("update");
        if (!CanUpdate)
        {
            return false;
        }

        Status = status;
        return true;
    }

    public void Remove()
    {
        Record("remove");
        Registered = false;
        Status = null;
    }

    private void Record(string effect)
    {
        Calls.Add(effect);
        BeforeEffect?.Invoke(effect);
    }
}
