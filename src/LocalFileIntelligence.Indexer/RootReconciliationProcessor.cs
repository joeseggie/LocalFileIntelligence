using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Indexer;

public enum RootReconciliationEvent { Started, Result, ProbeFailed, AccessVerified, Uncommitted, Recovered, OutcomeUnrecorded }

public readonly record struct RootReconciliationObservation(
    RootReconciliationEvent Event, long RootId, long PolicyRevision, Guid? CorrelationId = null,
    RootMarkerOutcome? Outcome = null, ScanStatus? Status = null, bool? HashCoverageComplete = null,
    RootReconciliationIssue? Issue = null);

public sealed class RootReconciliationProcessor(
    IIndexRootRepository roots, IRootReconciliationJobs jobs, IRootReconciliationScheduler scheduler,
    IScanRunRepository scans, RootScanRunner runner, Func<IndexRoot, bool> overlapsStorage,
    Func<Exception, PathJobOutcome?> classifyStorageFailure, TimeProvider clock, ILocalSettingsReader settings,
    IReadOnlyCollection<long> deferredStartupRoots, Action<RootReconciliationObservation> observe,
    Action requestWatchRefresh, Func<ScanRun, CancellationToken, Task>? beforeWalk = null,
    Action<LocalSettingsStatus>? observeSettingsFault = null, RootScanCancellation? scanCancellation = null)
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CleanupBudget = TimeSpan.FromSeconds(5);
    private readonly long _origin = clock.GetTimestamp();
    private readonly object _gate = new();
    private readonly Dictionary<long, Recovery> _recoveries = deferredStartupRoots.ToDictionary(static id => id,
        static _ => new Recovery(RefreshInterval));
    private readonly Dictionary<long, long> _rearmed = [];
    private readonly Dictionary<long, long> _expedited = [];
    private readonly Dictionary<long, Cadence> _cadence = [];
    private readonly Dictionary<LocalSettingsStatus, TimeSpan> _settingsNotices = [];
    private LocalIndexSettings? _lastSettings;
    private TimeSpan _nextCheck;

    private TimeSpan Now => clock.GetElapsedTime(_origin);

    internal TimeSpan UntilNextCheck => _nextCheck - Now;

    public bool IsRecoveryHeld(long rootId)
    {
        lock (_gate)
        {
            return _recoveries.ContainsKey(rootId);
        }
    }

    internal IReadOnlyCollection<long> RecoveryRootIds()
    {
        lock (_gate)
        {
            return [.. _recoveries.Keys];
        }
    }

    public void NotifyRearmed(long rootId, long policyRevision)
    {
        lock (_gate)
        {
            if (_rearmed.Count < IndexingConfiguration.MaximumSelectedFolders || _rearmed.ContainsKey(rootId))
            {
                _rearmed[rootId] = policyRevision;
            }
        }
    }

    internal void ObserveVerifiedAccess(IndexRoot root) =>
        observe(new(RootReconciliationEvent.AccessVerified, root.Id, root.PolicyRevision));

    internal async Task<bool> TryRunTurnAsync(
        bool signalled, Func<IndexRoot, CancellationToken, Task<VerifiedRootProbe>> probeRoot,
        Action<IndexRoot, PathJobOutcome?> pathProbeResult, CancellationToken token)
    {
        if (!signalled && UntilNextCheck > TimeSpan.Zero)
        {
            return false;
        }

        IReadOnlyList<IndexRoot> snapshot = await roots.ListAsync(token).ConfigureAwait(false);
        if (snapshot.Count > IndexingConfiguration.MaximumSelectedFolders)
        {
            throw new InvalidDataException("The reconciliation snapshot exceeds the registration limit.");
        }

        await RefreshRecoveryAsync(snapshot, token).ConfigureAwait(false);
        Dictionary<long, IndexRoot> eligible = snapshot.Where(CanDispatch).ToDictionary(static root => root.Id);
        foreach (long id in _cadence.Keys.Except(eligible.Keys).ToArray())
        {
            _cadence.Remove(id);
        }

        Dictionary<long, long> rearmed;
        lock (_gate)
        {
            rearmed = new(_rearmed);
            _rearmed.Clear();
        }

        _nextCheck = Now + RefreshInterval;
        foreach (Recovery recovery in _recoveries.Values)
        {
            ScheduleCheck(recovery.Due);
        }

        LocalIndexSettings? effective = await ReadEffectiveSettingsAsync(token).ConfigureAwait(false);
        TimeSpan interval = TimeSpan.FromMinutes(effective?.IntervalMinutes ?? LocalIndexSettings.MaximumInterval);
        IReadOnlyList<RootReconciliationState> states = await jobs.ReadRootWorkAsync(eligible.Keys, token)
            .ConfigureAwait(false);
        bool admitted = false;
        foreach (RootReconciliationState state in states)
        {
            if (state.Blocked || eligible[state.RootId].PolicyRevision != state.PolicyRevision)
            {
                continue;
            }

            DateTimeOffset utc = clock.GetUtcNow();
            TimeSpan now = Now;
            bool sameScan = _cadence.TryGetValue(state.RootId, out Cadence cadence)
                && cadence.Policy == state.PolicyRevision && cadence.Generation == state.Generation && cadence.Finish == state.FinishedAt;
            bool policyChanged = state.FinishedAt.HasValue
                && (state.ScanPolicyRevision is null || state.ScanPolicyRevision < state.PolicyRevision);
            if (!sameScan || cadence.SettingsRevision != effective?.Revision || cadence.Interval != interval)
            {
                if (sameScan && !policyChanged)
                {
                    // Keep the first-observation anchors independent of settings changes and clock steps.
                    TimeSpan change = interval - cadence.Interval;
                    cadence = cadence with
                    {
                        UtcDue = cadence.UtcDue + change,
                        ElapsedDue = cadence.ElapsedDue + change,
                        SettingsRevision = effective?.Revision,
                        Interval = interval,
                    };
                }
                else
                {
                    DateTimeOffset due = policyChanged ? utc : (state.FinishedAt ?? utc) + interval;
                    cadence = new(state.PolicyRevision, state.Generation, state.FinishedAt, due,
                        now + BoundElapsedProjection(due - utc, interval), effective?.Revision, interval);
                }
                _cadence[state.RootId] = cadence;
            }

            if (state.Marker is null)
            {
                if (utc >= cadence.UtcDue || now >= cadence.ElapsedDue)
                {
                    admitted |= await jobs.TryEnqueuePeriodicAsync(state, cadence.UtcDue, token).ConfigureAwait(false);
                }
                else
                {
                    ScheduleCheck(now + Min(cadence.UtcDue - utc, cadence.ElapsedDue - now));
                }
            }
        }

        if (admitted)
        {
            states = await jobs.ReadRootWorkAsync(eligible.Keys, token).ConfigureAwait(false);
        }

        foreach (long id in _expedited.Keys.Except(snapshot.Select(static root => root.Id)).ToArray())
        {
            _expedited.Remove(id);
        }

        DateTimeOffset current = clock.GetUtcNow();
        Candidate? selected = null;
        foreach (RootReconciliationState state in states)
        {
            if (!state.Blocked && !state.Pacing.UnavailableUntil.HasValue)
            {
                _expedited.Remove(state.RootId);
            }

            if (state.Marker is not { } marker || eligible[marker.RootId].PolicyRevision != marker.PolicyRevision)
            {
                continue;
            }

            DateTimeOffset normalDue = state.Pacing.DueAt(marker, expedite: false);
            DateTimeOffset earlyDue = state.Pacing.DueAt(marker, expedite: true);
            bool expedite = rearmed.GetValueOrDefault(marker.RootId) == marker.PolicyRevision
                && _expedited.GetValueOrDefault(marker.RootId) != marker.PolicyRevision
                && earlyDue <= current && current < normalDue;
            DateTimeOffset due = expedite ? earlyDue : normalDue;
            if (due > current)
            {
                ScheduleCheck(Now + (due - current));
            }
            else if (selected is null || (due, marker.RootId).CompareTo((selected.Due, selected.Marker.RootId)) < 0)
            {
                selected = new(marker, due, expedite);
            }

            // Only the selected turn may consume its rearm intent.
            if (expedite)
            {
                lock (_gate)
                {
                    if (_rearmed.Count < IndexingConfiguration.MaximumSelectedFolders)
                    {
                        _rearmed.TryAdd(marker.RootId, marker.PolicyRevision);
                    }
                }
            }
        }

        if (selected is not { } candidate)
        {
            return false;
        }

        RootMarker request = candidate.Marker;
        IndexRoot root = eligible[request.RootId];
        VerifiedRootProbe preflight = await probeRoot(root, token).ConfigureAwait(false);
        if (overlapsStorage(root))
        {
            return false;
        }

        pathProbeResult(root, preflight.Failure);
        if (preflight.Failure is { } probe)
        {
            RootProbeFailure failure = probe switch
            {
                PathJobOutcome.RootUnavailable => RootProbeFailure.Unavailable,
                PathJobOutcome.RootAccessDenied => RootProbeFailure.AccessDenied,
                PathJobOutcome.RootUnverified => RootProbeFailure.Unverified,
                _ => throw new InvalidOperationException("The root preflight returned an invalid outcome."),
            };
            RootMarkerOutcome outcome = new(failure == RootProbeFailure.Unavailable && CanRetry(request, candidate.Expedite)
                ? RootMarkerDisposition.RetryScheduled : RootMarkerDisposition.Failed,
                ProbeFailure: failure, BindingLoss: preflight.Loss);
            if (!await jobs.RecordRootOutcomeAsync(request, null, candidate.Expedite, outcome, token).ConfigureAwait(false))
            {
                return false;
            }

            ChargeExpedite(candidate);
            observe(new(RootReconciliationEvent.ProbeFailed, root.Id, root.PolicyRevision, Outcome: outcome));
        }
        else
        {
            ObserveVerifiedAccess(root);
            using RootScanCancellation.Lease? activeScan = scanCancellation?.BeginScan(
                root.Id, root.PolicyRevision, token);
            if (activeScan?.Token.IsCancellationRequested == true
                || await jobs.TryStartRootScanAsync(request, candidate.Expedite, token).ConfigureAwait(false) is not { } run)
            {
                return false;
            }

            ChargeExpedite(candidate);
            await RunScanAsync(candidate, run, activeScan?.Token ?? token).ConfigureAwait(false);
        }

        _nextCheck = Now;
        return true;
    }

    private async Task RunScanAsync(Candidate candidate, ScanRun run, CancellationToken token)
    {
        observe(ForRun(RootReconciliationEvent.Started, run));
        RootScanResult result;
        try
        {
            if (beforeWalk is not null)
            {
                try
                {
                    await beforeWalk(run, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException error) when (BackgroundJobProcessor.IsOwnedCancellation(error, token))
                {
                    // Let the runner close the started generation without walking.
                }
            }

            result = await runner.RunStartedAsync(run, RootScanRunner.RootBudget, RootScanRunner.HashBudget, token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (ClassifyUncommitted(error) is { } issue)
        {
            observe(ForRun(RootReconciliationEvent.Uncommitted, run) with { Issue = issue });
            lock (_gate)
            {
                _recoveries.Add(run.RootId, new(Now, candidate, run, issue,
                    (error as ScanRunWriteException)?.TerminalReason));
            }

            requestWatchRefresh();
            return;
        }

        RootMarkerOutcome outcome = SelectOutcome(candidate, result);
        bool recorded = await RecordOutcomeAsync(candidate, run, outcome).ConfigureAwait(false);
        observe(ForRun(RootReconciliationEvent.Result, run) with
        {
            Outcome = recorded ? outcome : null,
            Status = result.Finish.Status,
            HashCoverageComplete = result.Collection.HashCoverageComplete,
        });
    }

    private RootMarkerOutcome SelectOutcome(Candidate candidate, RootScanResult result)
    {
        if (result.Finish.Status == ScanStatus.Completed)
        {
            return new(RootMarkerDisposition.Completed);
        }

        ScanTerminalReason reason = result.Finish.Reason
            ?? throw new InvalidOperationException("The unverified scan returned no reason.");
        if (reason == ScanTerminalReason.Cancelled)
        {
            return new(RootMarkerDisposition.Stopped, reason);
        }

        if (reason is ScanTerminalReason.RootNotFound or ScanTerminalReason.RootIneligible
            or ScanTerminalReason.PolicyChanged or ScanTerminalReason.ScanContextStale)
        {
            return new(RootMarkerDisposition.Superseded, reason);
        }

        bool gaps = reason == ScanTerminalReason.CoverageGaps && result.Collection.Enumeration.GapCounts.Count != 0;
        if (gaps && ScanHealthClassifier.HasVerifiedExpectedCoverage(result.Collection.Enumeration))
        {
            return new(RootMarkerDisposition.CoverageOnly, reason);
        }

        bool churn = gaps && candidate.Marker.Attempts == 0 && result.Collection.Enumeration.GapCounts.Keys.All(
            static gap => gap is RootEnumerationGap.ChildBusy or RootEnumerationGap.DirectoryVanished or RootEnumerationGap.FileVanished);
        bool busy = reason is ScanTerminalReason.WriteFailed or ScanTerminalReason.ConsumerFailed
            or ScanTerminalReason.PolicyReadFailed or ScanTerminalReason.ScanContextReadFailed
            && (result.WriteFailure?.InnerException ?? result.Collection.Enumeration.FailureCause) is { } cause
            && classifyStorageFailure(cause) == PathJobOutcome.StorageBusy;
        return new(CanRetry(candidate.Marker, candidate.Expedite) && (churn || busy || IsUnavailable(reason))
            ? RootMarkerDisposition.RetryScheduled : RootMarkerDisposition.Failed, reason);
    }

    private async Task RefreshRecoveryAsync(IReadOnlyList<IndexRoot> snapshot, CancellationToken token)
    {
        foreach ((long rootId, Recovery recovery) in _recoveries.ToArray())
        {
            if (recovery.Due > Now)
            {
                continue;
            }

            IndexRoot? current = snapshot.FirstOrDefault(root => root.Id == rootId);
            try
            {
                ScanRecoveryOutcome recovered = await scans.TryRecoverInterruptedAsync(rootId, clock.GetUtcNow(), token)
                    .ConfigureAwait(false);
                if (recovered == ScanRecoveryOutcome.DeferredClockSkew)
                {
                    Defer();
                    continue;
                }

                if (recovered is not (ScanRecoveryOutcome.Recovered or ScanRecoveryOutcome.NoRunningScan))
                {
                    throw new InvalidOperationException("The scan returned an unknown recovery outcome.");
                }

                bool retryScheduled = false;
                if (recovery.Candidate is { } candidate && recovery.Run is { } run && recovery.Issue is { } issue)
                {
                    bool retry = CanRetry(candidate.Marker, candidate.Expedite)
                        && (issue == RootReconciliationIssue.StorageBusy || IsUnavailable(recovery.Reason));
                    retryScheduled = await RecordOutcomeAsync(candidate, run, new(
                        retry ? RootMarkerDisposition.RetryScheduled : RootMarkerDisposition.Failed,
                        IsUnavailable(recovery.Reason) ? recovery.Reason : null, Issue: issue)).ConfigureAwait(false) && retry;
                }

                if (!retryScheduled && StartupIndexingPass.CanStartScan(current) && !overlapsStorage(current))
                {
                    await scheduler.TryEnqueueAsync(rootId, current.PolicyRevision, clock.GetUtcNow(), token)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception error) when (ClassifyUncommitted(error) is { })
            {
                Defer();
                continue;
            }

            lock (_gate)
            {
                _recoveries.Remove(rootId);
            }

            if ((recovery.Run?.ExpectedPolicyRevision ?? current?.PolicyRevision) is { } policy)
            {
                observe(new(RootReconciliationEvent.Recovered, rootId, policy, recovery.Run?.CorrelationId));
            }

            requestWatchRefresh();

            void Defer()
            {
                lock (_gate)
                {
                    _recoveries[rootId] = recovery with { Due = Now + RefreshInterval };
                }
            }
        }
    }

    private async Task<bool> RecordOutcomeAsync(Candidate candidate, ScanRun run, RootMarkerOutcome outcome)
    {
        using CancellationTokenSource cleanup = new(CleanupBudget, clock);
        RootReconciliationIssue issue;
        try
        {
            if (await jobs.RecordRootOutcomeAsync(candidate.Marker, run, candidate.Expedite, outcome, cleanup.Token)
                .ConfigureAwait(false))
            {
                return true;
            }

            issue = RootReconciliationIssue.SettlementRejected;
        }
        catch (OperationCanceledException error) when (BackgroundJobProcessor.IsOwnedCancellation(error, cleanup.Token))
        {
            issue = RootReconciliationIssue.FinishDeadline;
        }
        catch (Exception error) when (ClassifyUncommitted(error) is { } failure)
        {
            issue = failure;
        }

        observe(ForRun(RootReconciliationEvent.OutcomeUnrecorded, run) with { Issue = issue });
        return false;
    }

    private RootReconciliationIssue? ClassifyUncommitted(Exception error) => error switch
    {
        ScanClockRegressionException => RootReconciliationIssue.ClockRegression,
        ScanFinishDeadlineException => RootReconciliationIssue.FinishDeadline,
        ScanRunWriteException { InnerException: { } cause } => classifyStorageFailure(cause) == PathJobOutcome.StorageBusy
            ? RootReconciliationIssue.StorageBusy : RootReconciliationIssue.WriteFailed,
        _ => classifyStorageFailure(error) switch
        {
            PathJobOutcome.StorageUnavailable => RootReconciliationIssue.StorageUnavailable,
            PathJobOutcome.StorageBusy => RootReconciliationIssue.StorageBusy,
            _ => null,
        },
    };

    private void ChargeExpedite(Candidate candidate)
    {
        if (candidate.Expedite)
        {
            _expedited[candidate.Marker.RootId] = candidate.Marker.PolicyRevision;
            lock (_gate)
            {
                _rearmed.Remove(candidate.Marker.RootId);
            }
        }
    }

    private bool CanDispatch(IndexRoot root) =>
        StartupIndexingPass.CanStartScan(root) && !overlapsStorage(root) && !IsRecoveryHeld(root.Id);

    private void ScheduleCheck(TimeSpan due) => _nextCheck = Min(_nextCheck, due);

    private async Task<LocalIndexSettings?> ReadEffectiveSettingsAsync(CancellationToken token)
    {
        LocalSettingsRead read = await settings.ReadAsync(token).ConfigureAwait(false);
        if (read is { Status: LocalSettingsStatus.Current, Settings: { } valid })
        {
            return _lastSettings = valid;
        }

        TimeSpan now = Now;
        if (!_settingsNotices.TryGetValue(read.Status, out TimeSpan nextNotice) || now >= nextNotice)
        {
            _settingsNotices[read.Status] = now + TimeSpan.FromMinutes(5);
            observeSettingsFault?.Invoke(read.Status);
        }
        if (read.Status is not (LocalSettingsStatus.Busy or LocalSettingsStatus.Unavailable))
        {
            _lastSettings = null;
        }
        return _lastSettings;
    }

    private static TimeSpan BoundElapsedProjection(TimeSpan wait, TimeSpan interval) =>
        // A negative projection is already due; preserve it so a later interval increase keeps the true anchor.
        Min(wait, interval);

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a <= b ? a : b;

    private static bool CanRetry(RootMarker marker, bool expedited) => !expedited && marker.Attempts < 2;

    private static bool IsUnavailable(ScanTerminalReason? reason) =>
        reason is ScanTerminalReason.VolumeUnavailable or ScanTerminalReason.RootMissing;

    private static RootReconciliationObservation ForRun(RootReconciliationEvent kind, ScanRun run) =>
        new(kind, run.RootId, run.ExpectedPolicyRevision, run.CorrelationId);

    private sealed record Candidate(RootMarker Marker, DateTimeOffset Due, bool Expedite);

    private readonly record struct Cadence(long Policy, long? Generation, DateTimeOffset? Finish,
        DateTimeOffset UtcDue, TimeSpan ElapsedDue, Guid? SettingsRevision, TimeSpan Interval);

    private sealed record Recovery(TimeSpan Due, Candidate? Candidate = null, ScanRun? Run = null,
        RootReconciliationIssue? Issue = null, ScanTerminalReason? Reason = null);
}
