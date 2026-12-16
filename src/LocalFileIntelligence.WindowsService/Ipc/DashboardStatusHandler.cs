using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.WindowsService.Ipc;

internal sealed class DashboardStatusHandler(IServiceHealthQueries health)
{
    internal async ValueTask<PipeReply> ReadAsync(PipeRequestContext _, IpcRequest request, CancellationToken token)
    {
        if (request is not IpcRequest<GetDashboardStatusRequest>)
        {
            throw new InvalidOperationException("The dashboard handler received a different request.");
        }

        DashboardStatusResult status = await health.GetDashboardStatusAsync(token).ConfigureAwait(false);
        return status switch
        {
            DashboardStatusResult.Available available => new PipeReply.Result<GetDashboardStatusResult>(new()
            {
                Phase = Phase(available.Lifecycle.Phase),
                Snapshot = new()
                {
                    EvaluatedAt = available.EvaluatedAt,
                    Health = Grade(available.Health),
                    Roots = available.Roots.Select(Root).ToArray(),
                    Totals = new()
                    {
                        RegisteredRoots = available.Totals.RegisteredRoots,
                        EnabledRoots = available.Totals.EnabledRoots,
                        CountedRoots = available.Totals.CountedRoots,
                        Inventory = Inventory(available.Totals.CountedInventory),
                        Jobs = Jobs(available.Totals.Jobs),
                    },
                },
                SnapshotUnavailable = null,
            }),
            DashboardStatusResult.Unavailable { Issue: not DashboardStatusIssue.ServiceUnavailable } unavailable =>
                new PipeReply.Result<GetDashboardStatusResult>(new()
                {
                    Phase = Phase(unavailable.Lifecycle.Phase),
                    Snapshot = null,
                    SnapshotUnavailable = Issue(unavailable.Issue),
                }),
            _ => new PipeReply.Failure(IpcErrorCodes.ServiceUnavailable),
        };
    }

    private static DashboardRootSummary Root(DashboardRootHealth root) => new()
    {
        RootId = root.RootId,
        Enabled = root.Enabled,
        Status = root.Status switch
        {
            IndexRootStatus.Pending => RootStatus.Pending,
            IndexRootStatus.Scanning => RootStatus.Scanning,
            IndexRootStatus.Ready => RootStatus.Ready,
            IndexRootStatus.Paused => RootStatus.Paused,
            IndexRootStatus.Offline => RootStatus.Offline,
            IndexRootStatus.AccessDenied => RootStatus.AccessDenied,
            IndexRootStatus.Error => RootStatus.Error,
            _ => throw new InvalidOperationException("Invalid dashboard root status."),
        },
        Health = Grade(root.Health),
        Inventory = root.Inventory is RootInventory.Counted inventory ? Inventory(inventory) : null,
        InventoryOmission = root.Inventory is RootInventory.NotCounted omitted ? Omission(omitted.Reason) : null,
        Jobs = Jobs(root.Jobs),
        LatestScan = root.LatestScan is { } scan ? Scan(scan) : null,
    };

    private static DashboardInventory Inventory(RootInventory.Counted inventory) =>
        new() { Files = inventory.Files.Total, Directories = inventory.Directories.Total };

    private static DashboardJobCounts Jobs(DashboardActiveJobs jobs) =>
        new() { Queued = jobs.Queued, Running = jobs.Running, ExpiredRunning = jobs.ExpiredRunning };

    private static DashboardScanSummary Scan(DashboardScanProgress scan) => new()
    {
        Generation = scan.Generation,
        Status = scan.Status switch
        {
            ScanStatus.Completed => DashboardScanStatus.Completed,
            ScanStatus.Incomplete => DashboardScanStatus.Incomplete,
            ScanStatus.Cancelled => DashboardScanStatus.Cancelled,
            ScanStatus.Failed => DashboardScanStatus.Failed,
            ScanStatus.Running => DashboardScanStatus.Running,
            _ => throw new InvalidOperationException("Invalid dashboard scan status."),
        },
        Coverage = scan.Coverage switch
        {
            ScanCoverage.Unknown => DashboardScanCoverage.Unknown,
            ScanCoverage.InProgress => DashboardScanCoverage.InProgress,
            ScanCoverage.Incomplete => DashboardScanCoverage.Incomplete,
            ScanCoverage.Verified => DashboardScanCoverage.Verified,
            _ => throw new InvalidOperationException("Invalid dashboard scan coverage."),
        },
        RunningState = scan.RunningState switch
        {
            null => null,
            RunningScanState.Observed => DashboardRunningState.Observed,
            RunningScanState.Active => DashboardRunningState.Active,
            RunningScanState.ClockSkew => DashboardRunningState.ClockSkew,
            RunningScanState.Stranded => DashboardRunningState.Stranded,
            _ => throw new InvalidOperationException("Invalid dashboard running scan state."),
        },
        FilesDiscovered = scan.Progress.FilesDiscovered,
        FilesProcessed = scan.Progress.FilesProcessed,
        FilesFailed = scan.Progress.FilesFailed,
    };

    private static DashboardServicePhase Phase(ServicePhase phase) => phase switch
    {
        ServicePhase.Starting => DashboardServicePhase.Starting,
        ServicePhase.Migrating => DashboardServicePhase.Migrating,
        ServicePhase.Recovering => DashboardServicePhase.Recovering,
        ServicePhase.Indexing => DashboardServicePhase.Indexing,
        ServicePhase.Idle => DashboardServicePhase.Idle,
        ServicePhase.Stopping => DashboardServicePhase.Stopping,
        _ => throw new InvalidOperationException("Invalid dashboard service phase."),
    };

    private static DashboardHealth Grade(IndexHealth health) => health switch
    {
        IndexHealth.Healthy => DashboardHealth.Healthy,
        IndexHealth.Unknown => DashboardHealth.Unknown,
        IndexHealth.Degraded => DashboardHealth.Degraded,
        _ => throw new InvalidOperationException("Invalid dashboard health."),
    };

    private static DashboardSnapshotIssue Issue(DashboardStatusIssue issue) => issue switch
    {
        DashboardStatusIssue.NotReady => DashboardSnapshotIssue.NotReady,
        DashboardStatusIssue.Stopping => DashboardSnapshotIssue.Stopping,
        DashboardStatusIssue.Busy => DashboardSnapshotIssue.Busy,
        DashboardStatusIssue.Deadline => DashboardSnapshotIssue.Deadline,
        DashboardStatusIssue.Unreadable => DashboardSnapshotIssue.Unreadable,
        _ => throw new InvalidOperationException("Invalid dashboard snapshot issue."),
    };

    private static DashboardInventoryOmission Omission(InventoryOmission omission) => omission switch
    {
        InventoryOmission.Disabled => DashboardInventoryOmission.Disabled,
        InventoryOmission.Offline => DashboardInventoryOmission.Offline,
        InventoryOmission.AccessDenied => DashboardInventoryOmission.AccessDenied,
        InventoryOmission.Error => DashboardInventoryOmission.Error,
        InventoryOmission.CacheFenced => DashboardInventoryOmission.CacheFenced,
        _ => throw new InvalidOperationException("Invalid dashboard inventory omission."),
    };
}
