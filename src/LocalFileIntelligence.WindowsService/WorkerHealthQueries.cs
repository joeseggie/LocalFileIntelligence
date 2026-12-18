using System.Collections.Immutable;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.WindowsService;

internal sealed class WorkerHealthQueries(TimeProvider clock, TimeSpan readBudget) : IServiceHealthQueries, IStartupPassObserver
{
    private readonly object _gate = new();
    private HashSet<long> _registrations = [];
    private ServiceLifecycle _lifecycle = new(ServicePhase.Starting);
    private ImmutableDictionary<long, StartupRootObservation> _observations = ImmutableDictionary<long, StartupRootObservation>.Empty;
    private ImmutableDictionary<long, RuntimeState> _runtime = ImmutableDictionary<long, RuntimeState>.Empty;
    private long _runtimeSequence;
    private SqliteIndexStatusReader? _reader;
    private CancellationToken _hostStopping;
    private CancellationToken _readStopping;
    private Task<IndexStatusResult>? _inFlight;
    private Task<IndexStatusResult>? _dashboardInFlight;

    public ServiceLifecycle GetLifecycle()
    {
        lock (_gate)
        {
            return CurrentLifecycle();
        }
    }

    public Task<IndexStatusResult> GetIndexStatusAsync(CancellationToken cancellationToken = default) =>
        GetStatusAsync(dashboard: false, cancellationToken);

    public async Task<DashboardStatusResult> GetDashboardStatusAsync(CancellationToken cancellationToken = default)
    {
        IndexStatusResult status = await GetStatusAsync(dashboard: true, cancellationToken).ConfigureAwait(false);
        return status switch
        {
            IndexStatusResult.Success success => ProjectDashboard(success),
            IndexStatusResult.Failure failure => new DashboardStatusResult.Unavailable(
                failure.Lifecycle, DashboardIssue(failure), failure.CorrelationId),
            _ => throw new InvalidOperationException("The status read did not return a known result."),
        };
    }

    private Task<IndexStatusResult> GetStatusAsync(bool dashboard, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IndexStatusResult>(cancellationToken);
        }

        TaskCompletionSource<IndexStatusResult>? reservation = null;
        Task<IndexStatusResult> shared;
        lock (_gate)
        {
            ServiceLifecycle lifecycle = CurrentLifecycle();
            if (!lifecycle.IsReady)
            {
                return Task.FromResult<IndexStatusResult>(new IndexStatusResult.Failure(lifecycle, IndexStatusErrors.Unavailable, Guid.NewGuid()));
            }

            ref Task<IndexStatusResult>? inFlight = ref ReadSlot(dashboard);
            if (inFlight is null)
            {
                reservation = new(TaskCreationOptions.RunContinuationsAsynchronously);
                inFlight = reservation.Task;
            }

            shared = inFlight;
        }

        if (reservation is not null)
        {
            long start = clock.GetTimestamp();
            // SQLite may finish every await synchronously. Publish the slot before queuing it.
            _ = Task.Run(() => CompleteReadAsync(reservation, start, dashboard));
        }

        return shared.WaitAsync(cancellationToken);
    }

    internal void AttachHost(CancellationToken hostStopping)
    {
        lock (_gate)
        {
            _hostStopping = hostStopping;
        }
    }

    internal void BeginMigration() => Advance(ServicePhase.Migrating);

    internal void BeginRecovery(SqliteIndexStatusReader reader, CancellationToken readStopping)
    {
        lock (_gate)
        {
            if (CurrentLifecycle().Phase == ServicePhase.Migrating)
            {
                _reader = reader;
                _readStopping = readStopping;
                _lifecycle = new(ServicePhase.Recovering);
            }
        }
    }

    public void RecoveryCompleted() => Advance(ServicePhase.Indexing);

    public void ScanStarted(ScanRun run) => RootObserved(run.RootId, new(RootStartupState.ScanStarted, run.CorrelationId));

    public void RootsRead(IReadOnlyList<IndexRoot> roots)
    {
        lock (_gate)
        {
            _registrations = roots.Select(static root => root.Id).ToHashSet();
            _observations = _observations.RemoveRange(_observations.Keys.Where(id => !_registrations.Contains(id)));
            _runtime = _runtime.RemoveRange(_runtime.Keys.Where(id => !_registrations.Contains(id)));
        }
    }

    internal void RootAdded(long id)
    {
        lock (_gate)
        {
            _registrations.Add(id);
        }
    }

    internal void RootRemoved(long id)
    {
        lock (_gate)
        {
            _registrations.Remove(id);
            _observations = _observations.Remove(id);
            _runtime = _runtime.Remove(id);
        }
    }

    public void RootObserved(long rootId, StartupRootObservation observation)
    {
        lock (_gate)
        {
            if (CurrentLifecycle().Phase is not (ServicePhase.Recovering or ServicePhase.Indexing)
                || !_registrations.Contains(rootId))
            {
                return;
            }

            _observations = _observations.SetItem(rootId, observation);
        }
    }

    internal void PassCompleted() => Advance(ServicePhase.Idle);

    internal void RuntimeObserved(RootReconciliationObservation observation)
    {
        lock (_gate)
        {
            if (CurrentLifecycle().Phase != ServicePhase.Idle || !_registrations.Contains(observation.RootId)
                || observation.Event == RootReconciliationEvent.OutcomeUnrecorded)
            {
                return;
            }

            RuntimeState state = _runtime.GetValueOrDefault(observation.RootId);
            switch (observation.Event)
            {
                case RootReconciliationEvent.Started:
                case RootReconciliationEvent.Result:
                case RootReconciliationEvent.Uncommitted:
                    state = state with { Scan = observation };
                    break;
                case RootReconciliationEvent.ProbeFailed when observation.Outcome is { Disposition: RootMarkerDisposition.Failed }:
                    state = state with { TerminalProbe = observation };
                    break;
                case RootReconciliationEvent.AccessVerified when state.TerminalProbe is not null:
                    state = state with { TerminalProbe = null };
                    break;
                case RootReconciliationEvent.Recovered:
                    state = state with { Scan = null, RecoveryReleased = true };
                    break;
                default:
                    return;
            }

            _runtime = _runtime.SetItem(observation.RootId, state with { Sequence = ++_runtimeSequence });
        }
    }

    internal void BeginStopping(WorkerFailure? failure = null)
    {
        lock (_gate)
        {
            if (failure is { } known && (_lifecycle.FatalCode is null || known == WorkerFailure.StopTimeout))
            {
                _lifecycle = _lifecycle with
                {
                    FatalCode = WorkerCommand.DescribeFailure(known).Code,
                    FailurePhase = known == WorkerFailure.StopTimeout ? ServicePhase.Stopping : _lifecycle.Phase,
                };
            }

            CloseAdmission();
        }
    }

    internal Task DrainAsync()
    {
        lock (_gate)
        {
            return Task.WhenAll(_inFlight ?? Task.CompletedTask, _dashboardInFlight ?? Task.CompletedTask);
        }
    }

    internal void MarkStopped()
    {
        lock (_gate)
        {
            _reader = null;
            _readStopping = default;
            _registrations.Clear();
            _observations = ImmutableDictionary<long, StartupRootObservation>.Empty;
            _runtime = ImmutableDictionary<long, RuntimeState>.Empty;
            _lifecycle = _lifecycle with { Phase = ServicePhase.Stopped };
        }
    }

    private void Advance(ServicePhase phase)
    {
        lock (_gate)
        {
            if (CurrentLifecycle().Phase is not (ServicePhase.Stopping or ServicePhase.Stopped))
            {
                _lifecycle = new(phase);
            }
        }
    }

    private ServiceLifecycle CurrentLifecycle()
    {
        if (_hostStopping.IsCancellationRequested)
        {
            CloseAdmission();
        }

        return _lifecycle;
    }

    private void CloseAdmission()
    {
        if (_lifecycle.Phase is not (ServicePhase.Stopping or ServicePhase.Stopped))
        {
            _lifecycle = _lifecycle with { Phase = ServicePhase.Stopping };
        }
    }

    private ref Task<IndexStatusResult>? ReadSlot(bool dashboard) =>
        ref (dashboard ? ref _dashboardInFlight : ref _inFlight);

    private async Task CompleteReadAsync(TaskCompletionSource<IndexStatusResult> completion, long start, bool dashboard)
    {
        Guid correlationId = Guid.NewGuid();
        try
        {
            IndexStatusResult result = await ReadAsync(start, correlationId, dashboard).ConfigureAwait(false);
            lock (_gate)
            {
                ServiceLifecycle lifecycle = CurrentLifecycle();
                if (!lifecycle.IsReady)
                {
                    result = new IndexStatusResult.Failure(lifecycle, IndexStatusErrors.Unavailable, correlationId);
                }
                else if (clock.GetElapsedTime(start) >= readBudget)
                {
                    result = new IndexStatusResult.Failure(lifecycle, IndexStatusErrors.Deadline, correlationId);
                }
                completion.SetResult(result);
                ReadSlot(dashboard) = null;
            }
        }
        catch (Exception error)
        {
            // Preserve unexpected faults for waiters and observe them if every waiter left.
            lock (_gate)
            {
                completion.SetException(error);
                _ = completion.Task.Exception;
                ReadSlot(dashboard) = null;
            }
        }
    }

    private async Task<IndexStatusResult> ReadAsync(long start, Guid correlationId, bool dashboard)
    {
        ServiceLifecycle lifecycle;
        SqliteIndexStatusReader reader;
        ImmutableDictionary<long, StartupRootObservation> observations;
        ImmutableDictionary<long, RuntimeState> runtimeBeforeRead;
        CancellationToken readStopping;
        lock (_gate)
        {
            lifecycle = CurrentLifecycle();
            if (!lifecycle.IsReady)
            {
                return new IndexStatusResult.Failure(lifecycle, IndexStatusErrors.Unavailable, correlationId);
            }

            reader = _reader ?? throw new InvalidOperationException("The ready worker has no index status reader.");
            readStopping = _readStopping;
            observations = _observations;
            runtimeBeforeRead = _runtime;
        }

        TimeSpan remaining = readBudget - clock.GetElapsedTime(start);
        if (remaining <= TimeSpan.Zero)
        {
            return new IndexStatusResult.Failure(lifecycle, IndexStatusErrors.Deadline, correlationId);
        }

        using CancellationTokenSource deadline = new(remaining, clock);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(readStopping, deadline.Token);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            DateTimeOffset now = clock.GetUtcNow();
            ImmutableArray<RootIndexStatus> roots = await (dashboard
                ? reader.ReadForDashboardAsync(now, linked.Token)
                : reader.ReadAsync(now, linked.Token)).ConfigureAwait(false);
            ImmutableDictionary<long, RuntimeState> runtimeAfterRead;
            lock (_gate)
            {
                runtimeAfterRead = _runtime;
            }

            return Project(lifecycle, now, roots, observations, runtimeBeforeRead, runtimeAfterRead);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return new IndexStatusResult.Failure(lifecycle,
                readStopping.IsCancellationRequested ? IndexStatusErrors.Unavailable : IndexStatusErrors.Deadline, correlationId);
        }
        catch (SqliteException error) when (IsBusy(error))
        {
            return new IndexStatusResult.Failure(lifecycle, IndexStatusErrors.Busy, correlationId);
        }
        catch (Exception error) when (error is SqliteException or InvalidDataException or FormatException
            or IOException or UnauthorizedAccessException or OverflowException)
        {
            return new IndexStatusResult.Failure(lifecycle, IndexStatusErrors.ReadFailed, correlationId);
        }
    }

    internal static bool IsBusy(SqliteException error) => (error.SqliteErrorCode & 0xFF) is 5 or 6;

    private static DashboardStatusIssue DashboardIssue(IndexStatusResult.Failure failure)
    {
        if (failure.Lifecycle.FatalCode is not null)
        {
            return DashboardStatusIssue.ServiceUnavailable;
        }

        return failure.Lifecycle.Phase switch
        {
            ServicePhase.Starting or ServicePhase.Migrating or ServicePhase.Recovering => DashboardStatusIssue.NotReady,
            ServicePhase.Stopping => DashboardStatusIssue.Stopping,
            _ => failure.Code switch
            {
                IndexStatusErrors.Busy => DashboardStatusIssue.Busy,
                IndexStatusErrors.Deadline => DashboardStatusIssue.Deadline,
                IndexStatusErrors.ReadFailed => DashboardStatusIssue.Unreadable,
                _ => DashboardStatusIssue.ServiceUnavailable,
            },
        };
    }

    private static DashboardStatusResult.Available ProjectDashboard(IndexStatusResult.Success source)
    {
        var roots = source.Roots.Select(static root => new DashboardRootHealth(
            root.Index.RootId, root.Index.Enabled, root.Index.Status, root.Health, root.Index.Inventory,
            DashboardActiveJobs.From(root.Index.Jobs), root.Index.LatestScan is { } scan
                ? new(scan.Generation, scan.Status, root.MetadataCoverage, root.RunningScan, scan.Progress) : null)).ToImmutableArray();
        IndexStatusTotals totals = source.Totals;
        return new(source.Lifecycle, source.EvaluatedAt, source.Health, roots,
            new(totals.RegisteredRoots, totals.EnabledRoots, totals.CountedRoots, totals.CountedInventory,
                DashboardActiveJobs.From(totals.Jobs)));
    }

    private static IndexStatusResult.Success Project(
        ServiceLifecycle lifecycle, DateTimeOffset now, ImmutableArray<RootIndexStatus> roots,
        ImmutableDictionary<long, StartupRootObservation> observations, ImmutableDictionary<long, RuntimeState> runtimeBeforeRead,
        ImmutableDictionary<long, RuntimeState> runtimeAfterRead)
    {
        ImmutableArray<RootIndexHealth>.Builder rows = ImmutableArray.CreateBuilder<RootIndexHealth>(roots.Length);
        IndexHealth health = IndexHealth.Healthy;
        IndexEntryCounts files = default;
        IndexEntryCounts directories = default;
        IndexJobCounts jobs = default;
        int enabled = 0;
        int paused = 0;
        int counted = 0;
        foreach (RootIndexStatus root in roots)
        {
            if (root.Enabled)
            {
                enabled++;
                if (root.Status == IndexRootStatus.Paused)
                {
                    paused++;
                }
            }

            if (root.Inventory is RootInventory.Counted inventory)
            {
                counted++;
                files = files.Add(inventory.Files);
                directories = directories.Add(inventory.Directories);
            }

            jobs = jobs.Add(root.Jobs);
            RootIndexHealth row = ProjectRoot(root, lifecycle.Phase, now, observations.GetValueOrDefault(root.RootId),
                runtimeBeforeRead.GetValueOrDefault(root.RootId), runtimeAfterRead.GetValueOrDefault(root.RootId));
            rows.Add(row);
            if (row.Health == IndexHealth.Degraded || (health == IndexHealth.Healthy && row.Health == IndexHealth.Unknown))
            {
                health = row.Health;
            }
        }

        return new(lifecycle, now, health, rows.MoveToImmutable(),
            new(roots.Length, enabled, roots.Length - enabled, paused, counted, roots.Length - counted, new(files, directories), jobs));
    }

    private static RootIndexHealth ProjectRoot(
        RootIndexStatus root, ServicePhase phase, DateTimeOffset now, StartupRootObservation observation,
        RuntimeState beforeRead, RuntimeState afterRead)
    {
        ScanRunSnapshot? scan = root.LatestScan;
        bool matches = scan?.CorrelationId is { } id && observation.CorrelationId == id;
        RootReconciliationObservation? runtimeScan = MatchRuntimeScan(afterRead.Scan) ?? MatchRuntimeScan(beforeRead.Scan);
        // A deferral carries an attempt correlation only when recovery follows an uncommitted finish.
        bool uncommitted = matches && observation.State is RootStartupState.FinishUncommitted or RootStartupState.ClockSkewDeferred;
        RootProbeFailure? terminalProbe = root.Enabled && root.Status is
            (IndexRootStatus.Ready or IndexRootStatus.Pending or IndexRootStatus.Scanning or IndexRootStatus.Error)
            && afterRead.TerminalProbe is { } probe && probe.PolicyRevision == root.PolicyRevision
            ? probe.Outcome?.ProbeFailure : null;
        RunningScanState? running = scan is { Status: ScanStatus.Running } ? RunningState(scan) : null;
        ScanCoverage coverage = scan switch
        {
            { VerifiedEnd: true } => ScanCoverage.Verified,
            null or { Reason: ScanTerminalReason.Legacy } or { Status: ScanStatus.Completed } => ScanCoverage.Unknown,
            { Status: ScanStatus.Running } => running switch
            {
                RunningScanState.Active => ScanCoverage.InProgress,
                RunningScanState.ClockSkew or RunningScanState.Stranded => ScanCoverage.Incomplete,
                _ => ScanCoverage.Unknown,
            },
            _ => ScanCoverage.Incomplete,
        };
        ScanReasonHealth? reason = scan?.Reason is { } terminal ? ScanHealthClassifier.ClassifyReason(terminal) : null;
        bool degradingGap = false;
        if (scan?.GapCounts is { } gaps)
        {
            foreach (var gap in gaps.Keys)
            {
                degradingGap |= ScanHealthClassifier.IsDegradingGap(gap);
            }
        }

        bool rootProblem = root.Inventory is RootInventory.NotCounted { Reason: InventoryOmission.CacheFenced }
            || root.Status is IndexRootStatus.Offline or IndexRootStatus.AccessDenied or IndexRootStatus.Error
            || scan?.Status == ScanStatus.Failed || reason == ScanReasonHealth.Degraded || degradingGap
            || (runtimeScan is null && observation.State == RootStartupState.StorageOverlap)
            || terminalProbe.HasValue
            || running is RunningScanState.ClockSkew or RunningScanState.Stranded;
        bool unknown = (runtimeScan is null && observation.State == RootStartupState.NotObserved) || reason == ScanReasonHealth.Unknown
            || scan is { Status: ScanStatus.Completed, VerifiedEnd: false } || running == RunningScanState.Observed;
        IndexHealth health = root.Jobs.ExpiredRunning > 0 || (root.Enabled && rootProblem)
            ? IndexHealth.Degraded : root.Enabled && unknown ? IndexHealth.Unknown : IndexHealth.Healthy;
        return new(root, observation.State, health, coverage, running,
            runtimeScan is { Event: RootReconciliationEvent.Result } result
                ? result.HashCoverageComplete : matches ? observation.HashCoverageComplete : null,
            uncommitted && running is not null ? observation.Reason : null, terminalProbe,
            running is not null && runtimeScan is { Event: RootReconciliationEvent.Uncommitted } failed ? failed.Issue : null);

        RootReconciliationObservation? MatchRuntimeScan(RootReconciliationObservation? attempt)
        {
            if (scan?.CorrelationId is not { } id || attempt is not { } candidate || candidate.CorrelationId != id)
            {
                return null;
            }

            bool compatible = scan.Status == ScanStatus.Running
                ? candidate.Event is RootReconciliationEvent.Started or RootReconciliationEvent.Uncommitted
                : candidate.Event == RootReconciliationEvent.Result && candidate.Status == scan.Status;
            return compatible ? candidate : null;
        }

        RunningScanState RunningState(ScanRunSnapshot current)
        {
            if (current.StartedAt > now || (runtimeScan is null && !afterRead.RecoveryReleased
                && observation.State == RootStartupState.ClockSkewDeferred))
            {
                return RunningScanState.ClockSkew;
            }

            if (runtimeScan is { Event: RootReconciliationEvent.Started })
            {
                return RunningScanState.Active;
            }

            if (uncommitted || runtimeScan is { Event: RootReconciliationEvent.Uncommitted })
            {
                return RunningScanState.Stranded;
            }

            if (phase == ServicePhase.Idle)
            {
                // A transition during the read can displace the observation for this snapshot.
                return beforeRead.Sequence == afterRead.Sequence ? RunningScanState.Stranded : RunningScanState.Observed;
            }

            return matches && observation.State == RootStartupState.ScanStarted
                ? RunningScanState.Active : RunningScanState.Observed;
        }
    }

    private readonly record struct RuntimeState(
        RootReconciliationObservation? Scan, RootReconciliationObservation? TerminalProbe, bool RecoveryReleased, long Sequence);
}
