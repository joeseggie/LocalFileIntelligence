using System.Threading.Channels;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Indexer;

public readonly record struct PathJobObservation(
    long? JobId, long? RootId, PathJobOutcome Outcome, PathJobDisposition? Disposition = null);

public enum IndexMaintenanceIssue { StorageBusy, StorageUnavailable, Deadline }

public sealed class BackgroundJobProcessor(
    IPathRecheckJobRepository jobs, IIndexRootRepository roots, IVerifiedPathReader reader,
    Func<IndexRoot, bool> overlapsStorage, IReadOnlySet<long> deferredStartupRoots,
    Func<Exception, PathJobOutcome?> classifyStorageFailure,
    Action<PathJobObservation> observe, TimeProvider clock, RootReconciliationProcessor? reconciliation = null,
    IIndexMaintenance? maintenance = null, Action<IndexMaintenanceIssue>? observeMaintenance = null)
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WorkBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan HashBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaximumContentionDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PolicyInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RootHold = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CleanupBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaintenanceBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetentionInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PathTurnBudget = TimeSpan.FromSeconds(60);
    private const int PathTurnLimit = 32;
    private readonly string _owner = Guid.NewGuid().ToString("N");
    private readonly long _origin = clock.GetTimestamp();
    private readonly Dictionary<long, (long Policy, TimeSpan Due, PathJobOutcome? ReportedReason)> _held = [];
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite,
    });
    private bool _storageUnavailable;

    private TimeSpan Now => clock.GetElapsedTime(_origin);

    public void SignalWork() => _wake.Writer.TryWrite(0);

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        TimeSpan contentionDelay = PollInterval;
        TimeSpan pathTurnUntil = default;
        int pathTurnRemaining = 0;
        bool refreshRoots = false;
        TimeSpan nextRetention = default;
        TimeSpan nextCacheCheck = default;
        long lastDrainedRoot = 0;
        while (true)
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (maintenance is not null && Now >= nextCacheCheck)
            {
                RootCacheDrainResult? batch = null;
                await RunMaintenanceAsync(async token =>
                {
                    batch = await maintenance.DrainRootCacheAsync(lastDrainedRoot, token).ConfigureAwait(false);
                }, stoppingToken).ConfigureAwait(false);
                if (batch is { } drained)
                {
                    lastDrainedRoot = drained.RootId;
                    refreshRoots |= drained.Finished;
                }

                nextCacheCheck = batch is null ? Now + PollInterval : Now;
            }

            if (maintenance is not null && Now >= nextRetention)
            {
                nextRetention = Now + RetentionInterval;
                await RunMaintenanceAsync(
                    token => maintenance.PurgeExpiredTombstonesAsync(clock.GetUtcNow(), token), stoppingToken).ConfigureAwait(false);
            }

            refreshRoots |= _wake.Reader.TryRead(out _);
            PathRecheckLease? lease;
            try
            {
                if (reconciliation is not null && (pathTurnRemaining == 0 || Now >= pathTurnUntil))
                {
                    pathTurnRemaining = 0;
                    bool ran = await reconciliation.TryRunTurnAsync(refreshRoots, ProbeRootAsync, ApplyRootProbe, stoppingToken)
                        .ConfigureAwait(false);
                    refreshRoots = false;
                    if (ran)
                    {
                        pathTurnUntil = Now + PathTurnBudget;
                        pathTurnRemaining = PathTurnLimit;
                        contentionDelay = PollInterval;
                    }
                }

                IReadOnlyCollection<long> deferred = await RefreshHoldsAsync(stoppingToken).ConfigureAwait(false);
                lease = await jobs.ClaimPathAsync(_owner, LeaseDuration, deferred, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (IsOwnedCancellation(error, stoppingToken))
            {
                stoppingToken.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception error) when (classifyStorageFailure(error) is { } failure)
            {
                ReportDispatch(new(null, null, failure));
                if (failure == PathJobOutcome.StorageBusy)
                {
                    await Task.Delay(contentionDelay, clock, stoppingToken).ConfigureAwait(false);
                    contentionDelay = contentionDelay < MaximumContentionDelay / 2
                        ? contentionDelay * 2 : MaximumContentionDelay;
                }
                else
                {
                    await WaitForWorkAsync(PollInterval, stoppingToken).ConfigureAwait(false);
                }

                continue;
            }

            contentionDelay = PollInterval;
            if (lease is not null)
            {
                if (pathTurnRemaining > 0)
                {
                    pathTurnRemaining--;
                }

                await ProcessAsync(lease, stoppingToken).ConfigureAwait(false);
            }
            else
            {
                _storageUnavailable = false;
                if (pathTurnRemaining > 0)
                {
                    pathTurnRemaining = 0;
                    continue;
                }

                TimeSpan wait = reconciliation?.UntilNextCheck ?? PollInterval;
                if (wait > TimeSpan.Zero && (maintenance is null || Now < nextCacheCheck))
                {
                    await WaitForWorkAsync(wait < PollInterval ? wait : PollInterval, stoppingToken).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task RunMaintenanceAsync(Func<CancellationToken, Task> work, CancellationToken stoppingToken)
    {
        using CancellationTokenSource deadline = new(MaintenanceBudget, clock);
        using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, stoppingToken);
        try
        {
            await work(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (IsOwnedCancellation(error, budget.Token))
        {
            stoppingToken.ThrowIfCancellationRequested();
            observeMaintenance?.Invoke(IndexMaintenanceIssue.Deadline);
        }
        catch (Exception error) when (classifyStorageFailure(error) is { } failure
            && failure is PathJobOutcome.StorageBusy or PathJobOutcome.StorageUnavailable)
        {
            observeMaintenance?.Invoke(failure == PathJobOutcome.StorageBusy
                ? IndexMaintenanceIssue.StorageBusy : IndexMaintenanceIssue.StorageUnavailable);
        }
    }

    private async Task<IReadOnlyCollection<long>> RefreshHoldsAsync(CancellationToken token)
    {
        if (_held.Count == 0 && reconciliation is null)
        {
            return deferredStartupRoots;
        }

        if (_held.Count == 0 && reconciliation is not null)
        {
            return reconciliation.RecoveryRootIds();
        }

        IReadOnlyList<IndexRoot> snapshot = await roots.ListAsync(token).ConfigureAwait(false);
        if (snapshot.Count > IndexingConfiguration.MaximumSelectedFolders)
        {
            throw new InvalidDataException("The path dispatcher snapshot exceeds the registration limit.");
        }

        Dictionary<long, IndexRoot> eligible = snapshot.Where(root => CanRetainPathWork(root) && !overlapsStorage(root)
            && !IsRecoveryHeld(root.Id)).ToDictionary(static root => root.Id);
        foreach (long id in _held.Keys.ToArray())
        {
            if (!eligible.TryGetValue(id, out IndexRoot? root) || root.PolicyRevision != _held[id].Policy)
            {
                _held.Remove(id);
            }
        }

        TimeSpan now = Now;
        var next = _held.Where(hold => hold.Value.Due <= now && eligible[hold.Key].Status != IndexRootStatus.Scanning)
            .OrderBy(static hold => hold.Value.Due).FirstOrDefault();
        if (next.Key != 0)
        {
            IndexRoot root = eligible[next.Key];
            VerifiedRootProbe result = await ProbeRootAsync(root, token).ConfigureAwait(false);
            if (result.Failure is not { } reason)
            {
                _held.Remove(root.Id);
                reconciliation?.ObserveVerifiedAccess(root);
            }
            else
            {
                _held[root.Id] = (root.PolicyRevision, Now + RootHold, reason);
                if (reason != next.Value.ReportedReason)
                {
                    observe(new(null, root.Id, reason));
                }
            }
        }

        return snapshot.Select(static root => root.Id).Where(id => _held.ContainsKey(id) || IsRecoveryHeld(id))
            .ToArray();
    }

    private bool IsRecoveryHeld(long id) => reconciliation?.IsRecoveryHeld(id) ?? deferredStartupRoots.Contains(id);

    private async Task<VerifiedRootProbe> ProbeRootAsync(IndexRoot root, CancellationToken token)
    {
        using CancellationTokenSource deadline = new(ProbeBudget, clock);
        using CancellationTokenSource probe = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, token);
        try
        {
            VerifiedRootProbe result = await Task.Run(() => reader.ProbeRoot(root, probe.Token), probe.Token).ConfigureAwait(false);
            probe.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException error) when (IsOwnedCancellation(error, probe.Token))
        {
            token.ThrowIfCancellationRequested();
            return new(PathJobOutcome.RootUnverified);
        }
    }

    private void ApplyRootProbe(IndexRoot root, PathJobOutcome? outcome)
    {
        if (outcome is { } reason)
        {
            _held[root.Id] = (root.PolicyRevision, Now + RootHold, reason);
        }
        else
        {
            _held.Remove(root.Id);
        }
    }

    private static bool CanRetainPathWork(IndexRoot root) =>
        root is
        {
            Enabled: true, CacheState: RootCacheState.Current,
            Status: IndexRootStatus.Pending or IndexRootStatus.Ready or IndexRootStatus.Scanning,
        };

    private async Task ProcessAsync(PathRecheckLease lease, CancellationToken stoppingToken)
    {
        using CancellationTokenSource deadline = new(WorkBudget, clock);
        using CancellationTokenSource work = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, stoppingToken);
        CancellationToken token = work.Token;
        PathRecheckContext? context = null;
        PathJobOutcome? holdReason = null;
        PathJobSettlement settlement;
        try
        {
            context = await jobs.ReadPathContextAsync(lease, token).ConfigureAwait(false);
            PathRecheckResult result = context is not null && !overlapsStorage(context.Root)
                ? await InspectWithRevocationAsync(lease, context, token).ConfigureAwait(false)
                : new(PathJobOutcome.JobStale);
            token.ThrowIfCancellationRequested();
            if (result.Outcome is PathJobOutcome.RootUnavailable or PathJobOutcome.RootUnverified or PathJobOutcome.RootAccessDenied)
            {
                holdReason = result.Outcome;
            }

            settlement = await jobs.SettlePathAsync(lease, context, result, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (IsOwnedCancellation(error, token))
        {
            settlement = await ReleaseAsync(lease, context, stoppingToken.IsCancellationRequested
                ? PathJobOutcome.Stopped : PathJobOutcome.JobDeadline).ConfigureAwait(false);
        }
        catch (Exception error) when (classifyStorageFailure(error) is { } failure)
        {
            settlement = failure == PathJobOutcome.StorageBusy
                ? await ReleaseAsync(lease, context, failure).ConfigureAwait(false)
                : new(failure, PathJobDisposition.NotSettled);
        }

        if (holdReason is { } reason && context is not null)
        {
            _held[lease.RootId] = (context.Root.PolicyRevision, Now + RootHold, settlement.Outcome == reason ? reason : null);
        }

        if (settlement is
            {
                Disposition: PathJobDisposition.Completed,
                Outcome: PathJobOutcome.RootRecheckRequired or PathJobOutcome.FileChanged
            })
        {
            SignalWork();
        }

        ReportDispatch(new(lease.Id, lease.RootId, settlement.Outcome, settlement.Disposition));
    }

    private void ReportDispatch(PathJobObservation observation)
    {
        bool unavailable = observation.Outcome == PathJobOutcome.StorageUnavailable;
        bool repeat = unavailable && _storageUnavailable;
        _storageUnavailable = unavailable;
        if (!repeat)
        {
            observe(observation);
        }
    }

    // The native attempt is drained here. An unhandled fault never reaches this release.
    private async Task<PathJobSettlement> ReleaseAsync(PathRecheckLease lease, PathRecheckContext? context, PathJobOutcome outcome)
    {
        using CancellationTokenSource cleanup = new(CleanupBudget, clock);
        try
        {
            return await jobs.SettlePathAsync(lease, context, new(outcome), cleanup.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (IsOwnedCancellation(error, cleanup.Token))
        {
            return new(PathJobOutcome.JobDeadline, PathJobDisposition.NotSettled);
        }
        catch (Exception error) when (classifyStorageFailure(error) is { } failure)
        {
            return new(failure, PathJobDisposition.NotSettled);
        }
    }

    private async Task<PathRecheckResult> InspectWithRevocationAsync(
        PathRecheckLease lease, PathRecheckContext context, CancellationToken token)
    {
        using CancellationTokenSource operation = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<PathRecheckResult> pending = Task.Run(() => InspectAsync(lease, context, operation.Token));
        PathRecheckResult? result = null;
        bool stale = false;
        bool previousPollBusy = false;
        try
        {
            while (!pending.IsCompleted)
            {
                Task tick = Task.Delay(PolicyInterval, clock, operation.Token);
                if (await Task.WhenAny(pending, tick).ConfigureAwait(false) == pending)
                {
                    break;
                }

                token.ThrowIfCancellationRequested();
                if (overlapsStorage(context.Root))
                {
                    stale = true;
                    break;
                }

                try
                {
                    if (!await jobs.IsPathCurrentAsync(lease, context, token).ConfigureAwait(false))
                    {
                        stale = true;
                        break;
                    }

                    previousPollBusy = false;
                }
                catch (Exception error) when (!previousPollBusy && classifyStorageFailure(error) == PathJobOutcome.StorageBusy)
                {
                    // Allow one transient miss; sustained contention or a denied guard must still stop the read.
                    previousPollBusy = true;
                }
            }
        }
        finally
        {
            try
            {
                await operation.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    result = await pending.ConfigureAwait(false);
                }
                catch (OperationCanceledException error) when (IsOwnedCancellation(error, operation.Token))
                {
                }
            }
        }

        token.ThrowIfCancellationRequested();
        return stale ? new(PathJobOutcome.JobStale)
            : result ?? throw new InvalidOperationException("The path attempt ended without a result.");
    }

    private async Task<PathRecheckResult> InspectAsync(
        PathRecheckLease lease, PathRecheckContext context, CancellationToken token)
    {
        if (!await jobs.IsPathCurrentAsync(lease, context, token).ConfigureAwait(false) || overlapsStorage(context.Root))
        {
            return new(PathJobOutcome.JobStale);
        }

        token.ThrowIfCancellationRequested();
        IndexedPathEndpoint? indexed = context.Entry is { } entry
            ? new(entry.RelativePath, entry.EntryType, entry.IsDeleted) : null;
        VerifiedPathLookup lookup = reader.Open(context.Root, context.Exclusions, lease.PathKey, token, indexed);
        if (lookup is VerifiedPathLookup.Absent absent)
        {
            return new(PathJobOutcome.PathTombstoned, Absence: absent.Evidence);
        }

        if (lookup is VerifiedPathLookup.Rejected rejected)
        {
            return new(rejected.Outcome);
        }

        using IVerifiedPathFile file = ((VerifiedPathLookup.Opened)lookup).File;
        VerifiedPathObservation observation = file.Observation;
        PathObservationGate gate = await jobs.CheckPathObservationAsync(lease, context, observation, token).ConfigureAwait(false);
        if (gate == PathObservationGate.Stale || overlapsStorage(context.Root))
        {
            return new(PathJobOutcome.JobStale);
        }

        if (gate == PathObservationGate.Reconcile)
        {
            return new(PathJobOutcome.RootRecheckRequired);
        }

        VerifiedPathHash hash;
        if (gate == PathObservationGate.CurrentDigest)
        {
            hash = new(PathJobOutcome.HashCurrent);
        }
        else if (gate == PathObservationGate.Eligible)
        {
            DateTimeOffset quietBefore = clock.GetUtcNow() - QuietPeriod;
            hash = observation.File.ModifiedAtFs >= quietBefore || observation.File.NtfsChangeTimeTicks >= quietBefore.ToFileTime()
                ? new(PathJobOutcome.HashRecent)
                : await HashAsync(file, token).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidOperationException("The observation gate returned an invalid outcome.");
        }

        if (hash.Outcome is not (PathJobOutcome.HashVerified or PathJobOutcome.HashCurrent or PathJobOutcome.HashRecent
            or PathJobOutcome.HashDeferred or PathJobOutcome.HashBusy or PathJobOutcome.HashReadFailed))
        {
            return new(hash.Outcome);
        }

        token.ThrowIfCancellationRequested();
        return file.Recheck(token) is { } failure ? new(failure) : new(hash.Outcome, observation, hash.Digest);
    }

    private async ValueTask<VerifiedPathHash> HashAsync(IVerifiedPathFile file, CancellationToken token)
    {
        using CancellationTokenSource deadline = new(HashBudget, clock);
        using CancellationTokenSource hash = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, token);
        try
        {
            VerifiedPathHash result = await file.HashAsync(hash.Token).ConfigureAwait(false);
            hash.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException error) when (IsOwnedCancellation(error, hash.Token))
        {
            token.ThrowIfCancellationRequested();
            return new(PathJobOutcome.HashDeferred);
        }
    }

    private async Task WaitForWorkAsync(TimeSpan delay, CancellationToken token)
    {
        using CancellationTokenSource elapsed = new(delay, clock);
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(elapsed.Token, token);
        try
        {
            await _wake.Reader.WaitToReadAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (IsOwnedCancellation(error, wait.Token))
        {
            token.ThrowIfCancellationRequested();
        }
    }

    internal static bool IsOwnedCancellation(OperationCanceledException error, CancellationToken token) =>
        token.IsCancellationRequested && (error.CancellationToken == token
            || (error is TaskCanceledException && error.CancellationToken == new CancellationToken(canceled: true)));
}
