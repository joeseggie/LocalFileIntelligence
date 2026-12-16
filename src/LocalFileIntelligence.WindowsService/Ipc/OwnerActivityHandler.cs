using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.WindowsService.Ipc;

internal sealed class OwnerActivityHandler(
    IServiceHealthQueries health, IWorkerActivityQueries activity, TimeProvider clock, Action<PipeObservation> observe)
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(3);
    private int _reading;

    internal async ValueTask<PipeReply> ReadAsync(PipeRequestContext context, IpcRequest request, CancellationToken token)
    {
        if (request is not IpcRequest<GetOwnerActivityRequest> decoded)
        {
            throw new InvalidOperationException("The activity handler received a different request.");
        }

        token.ThrowIfCancellationRequested();
        GetOwnerActivityRequest selection = decoded.Payload;
        ServiceLifecycle lifecycle = health.GetLifecycle();
        if (!lifecycle.IsReady)
        {
            return Unavailable(selection, lifecycle);
        }

        if (Interlocked.CompareExchange(ref _reading, 1, 0) != 0)
        {
            return Reply(selection, OwnerActivityIssue.Busy);
        }

        try
        {
            long start = clock.GetTimestamp();
            using CancellationTokenSource deadline = new(ReadBudget, clock);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                ActivityPage page = await activity.ReadAsync(ToQuery(selection), clock.GetUtcNow(), linked.Token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                lifecycle = health.GetLifecycle();
                if (!lifecycle.IsReady)
                {
                    return Unavailable(selection, lifecycle);
                }

                return Expired() ? Reply(selection, OwnerActivityIssue.Deadline) : Reply(selection, page: Project(page, selection.View));
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
            {
                return Reply(selection, OwnerActivityIssue.Deadline);
            }
            catch (SqliteException error) when (WorkerHealthQueries.IsBusy(error))
            {
                token.ThrowIfCancellationRequested();
                return Reply(selection, Expired() ? OwnerActivityIssue.Deadline : OwnerActivityIssue.Busy);
            }
            catch (Exception error) when (error is SqliteException or InvalidDataException or FormatException
                or IOException or UnauthorizedAccessException or OverflowException)
            {
                token.ThrowIfCancellationRequested();
                if (Expired())
                {
                    return Reply(selection, OwnerActivityIssue.Deadline);
                }
            }

            bool Expired() => deadline.IsCancellationRequested || clock.GetElapsedTime(start) >= ReadBudget;
        }
        finally
        {
            Volatile.Write(ref _reading, 0);
        }

        observe(new(PipeEvent.RequestFailed, PipeReason.OwnerActivityUnreadable, context.Endpoint, context.CorrelationId));
        return Reply(selection, OwnerActivityIssue.Unreadable);
    }

    private static PipeReply Unavailable(GetOwnerActivityRequest request, ServiceLifecycle lifecycle) => lifecycle switch
    {
        { FatalCode: not null } => new PipeReply.Failure(IpcErrorCodes.ServiceUnavailable),
        { Phase: ServicePhase.Starting or ServicePhase.Migrating or ServicePhase.Recovering } =>
            Reply(request, OwnerActivityIssue.NotReady),
        { Phase: ServicePhase.Stopping } => Reply(request, OwnerActivityIssue.Stopping),
        _ => new PipeReply.Failure(IpcErrorCodes.ServiceUnavailable),
    };

    private static PipeReply Reply(GetOwnerActivityRequest request, OwnerActivityIssue? issue = null, OwnerActivityPage? page = null) =>
        new PipeReply.Result<GetOwnerActivityResult>(new()
        {
            View = request.View,
            Filter = request.Filter,
            Page = page,
            Unavailable = issue,
        });

    private static ActivityQuery ToQuery(GetOwnerActivityRequest request) =>
        new(request.View switch
        {
            OwnerActivityView.Scans => ActivityView.Scans,
            OwnerActivityView.Jobs => ActivityView.Jobs,
            _ => throw new InvalidOperationException("Invalid owner activity view."),
        }, request.Filter switch
        {
            OwnerActivityFilter.All => ActivityFilter.All,
            OwnerActivityFilter.RecordedFailures => ActivityFilter.RecordedFailures,
            _ => throw new InvalidOperationException("Invalid owner activity filter."),
        }, request.BeforeId, request.Limit);

    private static OwnerActivityPage Project(ActivityPage page, OwnerActivityView view) => new()
    {
        EvaluatedAt = page.EvaluatedAt,
        NextBeforeId = page.NextBeforeId,
        Scans = view == OwnerActivityView.Scans ? page.Entries.Cast<ScanActivity>().Select(Scan).ToArray() : null,
        Jobs = view == OwnerActivityView.Jobs ? page.Entries.Cast<JobActivity>().Select(Job).ToArray() : null,
    };

    private static OwnerScanActivity Scan(ScanActivity scan) => new()
    {
        Id = scan.Id,
        RootId = scan.RootId,
        Kind = scan.Type switch
        {
            ScanType.Initial => OwnerScanKind.Initial,
            ScanType.Manual => OwnerScanKind.Manual,
            ScanType.Reconciliation => OwnerScanKind.Reconciliation,
            _ => throw new InvalidOperationException("Invalid activity scan kind."),
        },
        Status = scan.Status switch
        {
            ScanStatus.Running => OwnerScanStatus.Running,
            ScanStatus.Completed => OwnerScanStatus.Completed,
            ScanStatus.Incomplete => OwnerScanStatus.Incomplete,
            ScanStatus.Failed => OwnerScanStatus.Failed,
            ScanStatus.Cancelled => OwnerScanStatus.Cancelled,
            _ => throw new InvalidOperationException("Invalid activity scan status."),
        },
        StartedAt = scan.StartedAt,
        CompletedAt = scan.CompletedAt,
        FilesDiscovered = scan.Progress.FilesDiscovered,
        FilesProcessed = scan.Progress.FilesProcessed,
        FilesFailed = scan.Progress.FilesFailed,
        CorrelationId = scan.CorrelationId,
        VerifiedEnd = scan.VerifiedEnd,
        ClockSkew = scan.ClockSkew,
        Reason = Reason(scan.Reason),
    };

    private static OwnerJobActivity Job(JobActivity job) => new()
    {
        Id = job.Id,
        RootId = job.RootId,
        Kind = job.Type switch
        {
            IndexJobType.Scan => OwnerJobKind.Scan,
            IndexJobType.Hash => OwnerJobKind.Hash,
            IndexJobType.Extract => OwnerJobKind.Extract,
            IndexJobType.Reconcile => OwnerJobKind.Reconcile,
            IndexJobType.Purge => OwnerJobKind.Purge,
            _ => throw new InvalidOperationException("Invalid activity job kind."),
        },
        State = job.State switch
        {
            ActivityJobState.Queued => OwnerJobState.Queued,
            ActivityJobState.RetryWaiting => OwnerJobState.RetryWaiting,
            ActivityJobState.RetryDue => OwnerJobState.RetryDue,
            ActivityJobState.Reserved => OwnerJobState.Reserved,
            ActivityJobState.RunningLease => OwnerJobState.RunningLease,
            ActivityJobState.ExpiredLease => OwnerJobState.ExpiredLease,
            ActivityJobState.Completed => OwnerJobState.Completed,
            ActivityJobState.LimitedCoverage => OwnerJobState.LimitedCoverage,
            ActivityJobState.Superseded => OwnerJobState.Superseded,
            ActivityJobState.Failed => OwnerJobState.Failed,
            ActivityJobState.Resolved => OwnerJobState.Resolved,
            ActivityJobState.Cancelled => OwnerJobState.Cancelled,
            _ => throw new InvalidOperationException("Invalid activity job state."),
        },
        Attempts = job.Attempts,
        CreatedAt = job.CreatedAt,
        CompletedAt = job.CompletedAt,
        NextRetryAt = job.NextRetryAt,
        Reason = Reason(job.Reason),
    };

    private static OwnerActivityReason Reason(ActivityReason reason) => reason switch
    {
        ActivityReason.None => OwnerActivityReason.None,
        ActivityReason.Unknown => OwnerActivityReason.Unknown,
        ActivityReason.Permission => OwnerActivityReason.Permission,
        ActivityReason.RootUnavailable => OwnerActivityReason.RootUnavailable,
        ActivityReason.VolumeUnavailable => OwnerActivityReason.VolumeUnavailable,
        ActivityReason.ChangedOrUnverified => OwnerActivityReason.ChangedOrUnverified,
        ActivityReason.ItemInUse => OwnerActivityReason.ItemInUse,
        ActivityReason.ServiceOrStorage => OwnerActivityReason.ServiceOrStorage,
        ActivityReason.ExpectedCoverage => OwnerActivityReason.ExpectedCoverage,
        ActivityReason.IndexingFailure => OwnerActivityReason.IndexingFailure,
        ActivityReason.Extraction => OwnerActivityReason.Extraction,
        _ => throw new InvalidOperationException("Invalid activity reason."),
    };
}
