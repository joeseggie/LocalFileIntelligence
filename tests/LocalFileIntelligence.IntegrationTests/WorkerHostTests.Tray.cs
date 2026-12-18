using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Desktop.Tray;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsFact]
    public async Task TrayHideAndExitLeaveForegroundWorkerIndexing()
    {
        string selected = CreateDirectory("synthetic-tray-root");
        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        using Process self = Process.GetCurrentProcess();
        Guid instance = Guid.NewGuid();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        TestClock workerClock = new(DateTimeOffset.UtcNow.AddHours(1));
        WatchingProbe watchProbe = new();
        WindowsEnrolledTreeReaderTests.StableFileChangeTimes changeTimes = new();
        TaskCompletionSource<ReconcileEnqueueOutcome> armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<(string? Key, PathJobObservation Result)> commits = Channel.CreateUnbounded<(string?, PathJobObservation)>();
        string? inspecting = null;
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            IndexingClock: workerClock,
            Reconciliation: new(Disabled: true),
            Watching: new(DecorateFactory: watchProbe.Decorate, DecorateScheduler: inner => ObserveScheduling(inner, armed)),
            PathJobs: new(DecorateReader: _ => new ObservingPathReader(
                new WindowsVerifiedPathReader(WindowsDirectoryCursor.QueryNamedPage, readBasic: changeTimes.Read),
                key => Volatile.Write(ref inspecting, key)),
                Observe: observation => commits.Writer.TryWrite((Interlocked.Exchange(ref inspecting, null), observation))),
            Ipc: new(NameSuffix: instance)));
        DashboardStatusReader reader = new(() => new(owner, IpcEndpoint.Control, instance, self.SafeHandle, ReadFixtureCapability));

        TrayTestDispatcher dispatcher = new();
        Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();
        TestClock desktopClock = new() { TimerCreated = due => timers.Writer.TryWrite(due) };
        Channel<DashboardSnapshot> snapshots = Channel.CreateUnbounded<DashboardSnapshot>();
        int firstReads = 0;
        int replacementReads = 0;
        TrayLifecycle? client = null;
        try
        {
            ObservedWatch watch = await watchProbe.GetWatchAsync(root.Id).WaitAsync(stop.Token);
            Assert.Equal(ReconcileEnqueueOutcome.Queued, await armed.Task.WaitAsync(stop.Token));
            client = NewClient(token =>
            {
                Interlocked.Increment(ref firstReads);
                return reader.ReadAsync(token);
            });
            client.Start();
            DashboardSnapshot initial = await NextSnapshotAsync();
            Assert.Equal(0, initial.Totals.Inventory.Files);
            Assert.Equal(TimeSpan.FromSeconds(10), await timers.Reader.ReadAsync(stop.Token));
            int beforeHide = Volatile.Read(ref firstReads);
            Assert.True(client.Process(TrayInput.CloseRequested));
            desktopClock.Advance(TimeSpan.FromSeconds(11));
            await AddAndCommitAsync(watch, "synthetic-while-hidden.txt");
            Assert.Equal(beforeHide, Volatile.Read(ref firstReads));

            client.Process(TrayInput.Open);
            DashboardSnapshot reopened = await NextSnapshotAsync(initial);
            Assert.Equal(1, reopened.Totals.Inventory.Files);
            Assert.True(reopened.EvaluatedAt > initial.EvaluatedAt);
            Assert.False(host.IsCompleted);

            DesktopExitResult exited = await ExitClientAsync(client);
            Assert.Equal(DesktopOperationOutcome.Completed, exited.Outcome);
            int afterExit = Volatile.Read(ref firstReads);
            desktopClock.Advance(TimeSpan.FromSeconds(11));
            await AddAndCommitAsync(watch, "synthetic-after-exit.txt");
            Assert.False(host.IsCompleted);
            client = NewClient(token =>
            {
                Interlocked.Increment(ref replacementReads);
                return reader.ReadAsync(token);
            });
            client.Start();
            DashboardSnapshot relaunched = await NextSnapshotAsync(reopened);
            Assert.Equal(2, relaunched.Totals.Inventory.Files);
            Assert.True(relaunched.EvaluatedAt > reopened.EvaluatedAt);
            Assert.Equal(afterExit, Volatile.Read(ref firstReads));
            Assert.Equal(1, Volatile.Read(ref replacementReads));
            Assert.False(host.IsCompleted);
        }
        finally
        {
            try
            {
                if (client is not null)
                {
                    Assert.Equal(DesktopOperationOutcome.Completed, (await ExitClientAsync(client)).Outcome);
                }
            }
            finally
            {
                await stop.CancelAsync();
                Assert.Equal(0, await host.WaitAsync(TestTimeout));
            }
        }

        Assert.Empty(error.ToString());

        TrayLifecycle NewClient(Func<CancellationToken, Task<DashboardReadOutcome>> read)
        {
            DashboardRefreshController dashboard = TrayTestDashboard.Create(read, desktopClock, dispatcher);
            dashboard.StateChanged += state =>
            {
                if (state is { IsRefreshing: false, Outcome.State: DashboardReadState.Ready, Snapshot: { } snapshot })
                {
                    snapshots.Writer.TryWrite(snapshot);
                }
            };
            TrayTestShell shell = new();
            return new(dashboard, shell, shell, dispatcher.TryPost, TimeProvider.System, () => { }, Assert.Fail);
        }

        async Task<DashboardSnapshot> NextSnapshotAsync(DashboardSnapshot? after = null)
        {
            while (true)
            {
                await dispatcher.RunUntilAsync(() => snapshots.Reader.TryPeek(out _), stop.Token);
                DashboardSnapshot snapshot = await snapshots.Reader.ReadAsync(stop.Token);
                if (after is null || snapshot.EvaluatedAt > after.EvaluatedAt)
                {
                    return snapshot;
                }
            }
        }

        async Task<DesktopExitResult> ExitClientAsync(TrayLifecycle lifecycle)
        {
            Task<DesktopExitResult> done = lifecycle.ExitAsync();
            await dispatcher.RunUntilAsync(() => done.IsCompleted, stop.Token);
            return await done;
        }

        async Task AddAndCommitAsync(ObservedWatch watch, string name)
        {
            string path = Path.Combine(selected, name);
            await File.WriteAllTextAsync(path, "Synthetic tray worker test", stop.Token);
            changeTimes.Capture(path);
            await watch.WaitForRecordAsync(RootWatchAction.Created, name).WaitAsync(stop.Token);
            while (true)
            {
                var (key, result) = await commits.Reader.ReadAsync(stop.Token);
                if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase)
                    && result is { Outcome: PathJobOutcome.HashVerified, Disposition: PathJobDisposition.Completed })
                {
                    workerClock.Advance(TimeSpan.FromMilliseconds(1));
                    return;
                }
            }
        }
    }
}
