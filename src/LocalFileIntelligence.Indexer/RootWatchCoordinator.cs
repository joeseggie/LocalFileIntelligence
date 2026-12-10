using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Indexer;

public enum WatchStorageFailureReason { Unexpected, Contention, Unavailable }

public readonly record struct WatchStorageFailure(WatchStorageFailureReason Reason, int? SqliteExtendedError = null);

public enum RootWatchEvent { Suspended, Resumed, Overflow, ScheduleFailed, SnapshotFailed, HintRejected, HintSaturated }

public readonly record struct RootWatchObservation(
    RootWatchEvent Event, long? RootId, RootWatchFailure? Failure, int SuppressedCount,
    WatchStorageFailure? StorageFailure = null);

public interface IRootWatchObserver
{
    void Observe(RootWatchObservation observation);
}

public sealed class RootWatchCoordinator(
    IIndexRootRepository roots, IRootReconciliationScheduler scheduler, IRootWatcherFactory factory,
    Func<IndexRoot, bool> overlapsStorage, Func<Exception, WatchStorageFailure> classifyStorageFailure,
    IRootWatchObserver observer, TimeProvider clock, IPathRecheckScheduler? pathScheduler = null, Action? wakeJobs = null,
    TimeProvider? indexingClock = null, Func<long, bool>? isRecoveryHeld = null, Action<long, long>? notifyRearmed = null)
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FreshProbeInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DiagnosticInterval = TimeSpan.FromMinutes(5);
    private readonly Dictionary<long, Slot> _slots = [];
    private readonly long _origin = clock.GetTimestamp();
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite,
    });
    private TimeSpan _refreshDue;
    private Retry _snapshotRetry;
    private Notice _snapshotNotice;
    private long _sweepAfter;
    private int _refreshRequested;

    private TimeSpan Now => clock.GetElapsedTime(_origin);

    internal Func<IndexRoot, bool>? SkipInitialCatchUp { get; init; }

    public void RequestRefresh()
    {
        Interlocked.Exchange(ref _refreshRequested, 1);
        Wake();
    }

    public async Task RunAsync(CancellationToken stoppingToken, Func<Task>? stopPeer = null)
    {
        try
        {
            while (true)
            {
                stoppingToken.ThrowIfCancellationRequested();
                _wake.Reader.TryRead(out _);
                await RefreshAsync(stoppingToken).ConfigureAwait(false);
                await WaitAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                if (stopPeer is not null)
                {
                    await stopPeer().ConfigureAwait(false);
                }
            }
            finally
            {
                await StopAsync().ConfigureAwait(false);
            }
        }
    }

    internal async Task RefreshAsync(CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        bool refresh = Interlocked.Exchange(ref _refreshRequested, 0) != 0 || Now >= _refreshDue;
        ReadSignalsAndDrains();
        if (_snapshotRetry.Pending ? Now >= _snapshotRetry.Due : refresh)
        {
            await RefreshSnapshotAsync(stoppingToken).ConfigureAwait(false);
        }

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30), clock);
        using CancellationTokenSource pass = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);
        try
        {
            foreach (Slot slot in _slots.Values.OrderBy(slot => slot.Id <= _sweepAfter).ThenBy(static slot => slot.Id).ToArray())
            {
                pass.Token.ThrowIfCancellationRequested();
                if (!slot.Eligible || slot.Drain is not null)
                {
                    continue;
                }

                _sweepAfter = slot.Id;
                await RefreshSlotAsync(slot, refresh, pass.Token, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException error) when (IsOwnedCancellation(error, pass.Token))
        {
            stoppingToken.ThrowIfCancellationRequested();
        }

        if (refresh)
        {
            _refreshDue = Now + RefreshInterval;
        }
    }

    private async Task RefreshSnapshotAsync(CancellationToken token)
    {
        IReadOnlyList<IndexRoot> snapshot;
        try
        {
            snapshot = await AwaitStorageAsync(roots.ListAsync(token), token).ConfigureAwait(false);
            if (snapshot.Count > IndexingConfiguration.MaximumSelectedFolders)
            {
                throw new InvalidDataException("The root watch snapshot exceeds the registration limit.");
            }
        }
        catch (Exception error) when (classifyStorageFailure(error) is var failure && failure.Reason != WatchStorageFailureReason.Unexpected)
        {
            _snapshotRetry.Fail(Now);
            Report(null, RootWatchEvent.SnapshotFailed, storageFailure: failure);
            if (failure.Reason != WatchStorageFailureReason.Contention || _snapshotRetry.Exhausted)
            {
                foreach (Slot slot in _slots.Values)
                {
                    Suspend(slot);
                }
            }

            return;
        }

        token.ThrowIfCancellationRequested();
        _snapshotRetry = default;
        Dictionary<long, IndexRoot> current = snapshot.ToDictionary(static root => root.Id);
        foreach (Slot slot in _slots.Values)
        {
            ApplyRegistration(slot, current.GetValueOrDefault(slot.Id));
        }

        ReadSignalsAndDrains();
        foreach (IndexRoot root in snapshot)
        {
            if (_slots.Count == IndexingConfiguration.MaximumSelectedFolders)
            {
                break;
            }

            if (!_slots.ContainsKey(root.Id))
            {
                Slot slot = new(root);
                ApplyRegistration(slot, root);
                _slots.Add(root.Id, slot);
            }
        }
    }

    private bool IsEligible([NotNullWhen(true)] IndexRoot? root) =>
        StartupIndexingPass.CanAcceptRootWork(root) && !overlapsStorage(root) && isRecoveryHeld?.Invoke(root.Id) != true;

    private void ApplyRegistration(Slot slot, IndexRoot? root)
    {
        slot.Present = root is not null;
        if (!IsEligible(root) || !SameEnrollment(slot.Root, root))
        {
            slot.Eligible = false;
            Suspend(slot);
            return;
        }

        slot.Eligible = true;
        if (slot.Root.PolicyRevision != root.PolicyRevision)
        {
            slot.SuspendedUnavailable = false;
            slot.RetryRequest = false;
            slot.PolicyReadDue = default;
            slot.AttachmentGap = slot.Watch is null;
            slot.Signals?.InvalidatePolicy(root.PolicyRevision);
        }

        slot.Root = root;
    }

    private static bool SameEnrollment(IndexRoot saved, IndexRoot current) =>
        saved.Path.Equals(current.Path, StringComparison.OrdinalIgnoreCase)
        && saved.VolumeIdentity.Equals(current.VolumeIdentity, StringComparison.OrdinalIgnoreCase)
        && saved.DirectoryIdentity.Equals(current.DirectoryIdentity, StringComparison.Ordinal);

    private async Task RefreshSlotAsync(Slot slot, bool refresh, CancellationToken passToken, CancellationToken stoppingToken)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5), clock);
        using CancellationTokenSource operation = CancellationTokenSource.CreateLinkedTokenSource(passToken, deadline.Token);
        bool wasArmed = slot.Watch is not null;
        try
        {
            await CheckAndScheduleAsync(slot, refresh, operation.Token, passToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (IsOwnedCancellation(error, operation.Token))
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (!passToken.IsCancellationRequested || (!wasArmed && slot.Watch is not null))
            {
                FailProbe(slot, new(RootWatchFailureReason.Deadline));
            }

            passToken.ThrowIfCancellationRequested();
        }
    }

    private async Task CheckAndScheduleAsync(Slot slot, bool refresh, CancellationToken token, CancellationToken passToken)
    {
        TimeSpan now = Now;
        bool mayAdmit = !_snapshotRetry.Pending && now >= slot.StoreRetry.Due && now >= slot.ProbeRetry.Due;
        bool schedule = mayAdmit && ScheduleAt(slot) <= now;
        bool fresh = mayAdmit && now >= slot.FreshProbeDue;
        if (slot.Watch is { } watch && (refresh || schedule || fresh))
        {
            RootWatchFailure? failure = await Task.Run(() => watch.Recheck(slot.Root, token), token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (failure is not null)
            {
                FailProbe(slot, failure);
                return;
            }
        }

        if (!mayAdmit || now < slot.PolicyReadDue)
        {
            return;
        }

        if (slot.Watch is null)
        {
            if (!await ReadAdmissionAsync(slot, token, passToken).ConfigureAwait(false))
            {
                return;
            }

            RootExclusionSnapshot? policy = await ReadPolicyAsync(slot, token, passToken).ConfigureAwait(false);
            if (policy is null)
            {
                return;
            }

            Inbox inbox = new(policy, () => Now, Wake);
            bool needsAttachmentGap = slot.AttachmentGap || slot.Interrupted || SkipInitialCatchUp?.Invoke(slot.Root) != true;
            if (needsAttachmentGap)
            {
                inbox.MarkGap();
            }

            RootWatchArmResult result = await Task.Run(() => factory.Arm(slot.Root, inbox.Add, token), token)
                .ConfigureAwait(false);
            switch (result)
            {
                case RootWatchArmResult.Armed armed:
                    slot.Watch = armed.Subscription;
                    slot.Signals = inbox;
                    token.ThrowIfCancellationRequested();
                    slot.VerifiedArm = true;
                    slot.AttachmentGap = false;
                    if (!needsAttachmentGap)
                    {
                        // Pre-arm storage failures must not shorten the retry budget for new hints.
                        slot.StoreRetry = default;
                    }

                    if (slot.Interrupted)
                    {
                        Report(slot, RootWatchEvent.Resumed);
                    }

                    slot.ProbeRetry = default;
                    slot.FreshProbeDue = Now + FreshProbeInterval;
                    schedule = ScheduleAt(slot) <= Now;
                    fresh = false;
                    break;
                case RootWatchArmResult.Rejected rejected:
                    inbox.Close();
                    FailProbe(slot, rejected.Failure);
                    return;
                default:
                    throw new InvalidOperationException("The watcher factory returned an invalid arm result.");
            }
        }

        if (schedule && !await ReadAdmissionAsync(slot, token, passToken).ConfigureAwait(false))
        {
            return;
        }

        Inbox signals = slot.Signals ?? throw new InvalidOperationException("The armed watch has no inbox.");
        if (!signals.HasPolicy)
        {
            RootExclusionSnapshot? policy = await ReadPolicyAsync(slot, token, passToken).ConfigureAwait(false);
            if (policy is null)
            {
                return;
            }

            signals.SetPolicy(policy);
        }

        if (schedule || fresh)
        {
            RootWatchFailure? failure = await Task.Run(() => factory.Probe(slot.Root, token), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (failure is not null)
            {
                if (failure.Reason == RootWatchFailureReason.SharingViolation)
                {
                    slot.ProbeRetry.Fail(Now);
                }
                else
                {
                    FailProbe(slot, failure);
                }

                return;
            }

            slot.ProbeRetry = default;
            slot.FreshProbeDue = Now + FreshProbeInterval;
        }

        if (schedule && !ReadSignal(slot) && signals.Capture(Now, slot.RetryRequest) is { } intent)
        {
            await ScheduleAsync(slot, signals, intent, token, passToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> ReadAdmissionAsync(Slot slot, CancellationToken token, CancellationToken passToken)
    {
        IndexRoot? current;
        try
        {
            current = await AwaitStorageAsync(roots.GetByIdAsync(slot.Id, token), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception error) when (ClassifySlotStorageFailure(error, token, passToken) is var failure
            && failure.Reason != WatchStorageFailureReason.Unexpected)
        {
            FailStorage(slot, failure);
            return false;
        }

        ApplyRegistration(slot, current);
        return slot.Eligible;
    }

    private async Task<RootExclusionSnapshot?> ReadPolicyAsync(Slot slot, CancellationToken token, CancellationToken passToken)
    {
        long revision = slot.Root.PolicyRevision;
        try
        {
            RootExclusionSnapshot? snapshot = await AwaitStorageAsync(roots.GetExclusionsAsync(slot.Id, revision, token), token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (snapshot is not null)
            {
                if (snapshot.RootId != slot.Id || snapshot.PolicyRevision != revision)
                {
                    throw new InvalidDataException("The exclusions do not match the watch registration.");
                }

                slot.PolicyReadDue = default;
                return snapshot;
            }

            slot.AttachmentGap |= slot.Watch is null;
            slot.PolicyReadDue = Now + RefreshInterval;
            RequestRefresh();
        }
        catch (Exception error) when (ClassifySlotStorageFailure(error, token, passToken) is var failure
            && failure.Reason != WatchStorageFailureReason.Unexpected)
        {
            slot.AttachmentGap |= slot.Watch is null;
            FailStorage(slot, failure);
        }
        catch (OperationCanceledException error) when (IsOwnedCancellation(error, token))
        {
            slot.AttachmentGap |= slot.Watch is null;
            throw;
        }

        return null;
    }

    private async Task ScheduleAsync(
        Slot slot, Inbox inbox, RootRecheckBatch batch, CancellationToken token, CancellationToken passToken)
    {
        bool admitPaths = pathScheduler is not null && !batch.RootOnly && !batch.CoverageGap && batch.Keys.Count != 0;
        PathBatchOutcome result;
        try
        {
            token.ThrowIfCancellationRequested();
            DateTimeOffset requestedAt = (indexingClock ?? clock).GetUtcNow();
            if (admitPaths && pathScheduler is { } paths)
            {
                result = await AwaitStorageAsync(
                    paths.TryEnqueuePathsAsync(batch.RootId, batch.PolicyRevision, batch.Keys, requestedAt, token), token)
                    .ConfigureAwait(false);
            }
            else
            {
                result = (await AwaitStorageAsync(
                    scheduler.TryEnqueueAsync(batch.RootId, batch.PolicyRevision, requestedAt, token), token)
                    .ConfigureAwait(false)) switch
                {
                    ReconcileEnqueueOutcome.Queued => PathBatchOutcome.RootQueued,
                    ReconcileEnqueueOutcome.AlreadyRunning => PathBatchOutcome.RootAlreadyRunning,
                    ReconcileEnqueueOutcome.NotAdmitted => PathBatchOutcome.NotAdmitted,
                    _ => throw new InvalidOperationException("The scheduler returned an invalid reconciliation outcome."),
                };
            }
        }
        catch (Exception error) when (ClassifySlotStorageFailure(error, token, passToken) is var failure
            && failure.Reason != WatchStorageFailureReason.Unexpected)
        {
            ReturnWork();
            FailStorage(slot, failure);
            return;
        }
        catch (OperationCanceledException error) when (IsOwnedCancellation(error, token))
        {
            ReturnWork();
            throw;
        }

        switch (result)
        {
            case PathBatchOutcome.Queued:
            case PathBatchOutcome.RootQueued:
                slot.RetryRequest = false;
                slot.StoreRetry = default;
                slot.ScheduleDue = Now + RefreshInterval;
                if (result == PathBatchOutcome.RootQueued && slot.SuspendedUnavailable)
                {
                    slot.SuspendedUnavailable = false;
                    notifyRearmed?.Invoke(slot.Id, batch.PolicyRevision);
                }

                wakeJobs?.Invoke();
                break;
            case PathBatchOutcome.RootAlreadyRunning:
                slot.RetryRequest = true;
                slot.StoreRetry = default;
                slot.ScheduleDue = Now + FreshProbeInterval;
                break;
            case PathBatchOutcome.CapacityDeferred:
                ReturnWork();
                slot.StoreRetry = default;
                slot.ScheduleDue = Now + RefreshInterval;
                break;
            case PathBatchOutcome.NotAdmitted:
                inbox.MarkGap();
                if (await ReadAdmissionAsync(slot, token, passToken).ConfigureAwait(false))
                {
                    if (slot.Root.PolicyRevision == batch.PolicyRevision)
                    {
                        FailStorage(slot, new(WatchStorageFailureReason.Contention));
                    }
                    else
                    {
                        slot.StoreRetry = default;
                        slot.ScheduleDue = Now + TimeSpan.FromSeconds(1);
                    }
                }

                break;
            default:
                throw new InvalidOperationException("The scheduler returned an invalid reconciliation outcome.");
        }

        void ReturnWork()
        {
            if (!admitPaths)
            {
                inbox.MarkGap();
            }
            else if (inbox.RestoreDeferred(batch))
            {
                Report(slot, RootWatchEvent.HintSaturated);
            }
        }
    }

    private static async Task<T> AwaitStorageAsync<T>(Task<T> operation, CancellationToken token)
    {
        try
        {
            return await operation.ConfigureAwait(false);
        }
        catch (TaskCanceledException error) when (token.IsCancellationRequested && error.CancellationToken == new CancellationToken(canceled: true))
        {
            // ADO.NET can return a task canceled with its generic token instead of the supplied token.
            throw new OperationCanceledException(error.Message, error, token);
        }
    }

    private WatchStorageFailure ClassifySlotStorageFailure(Exception error, CancellationToken token, CancellationToken passToken) =>
        error is OperationCanceledException cancelled && IsOwnedCancellation(cancelled, token) && !passToken.IsCancellationRequested
            ? new(WatchStorageFailureReason.Contention)
            : classifyStorageFailure(error);

    private void FailStorage(Slot slot, WatchStorageFailure failure)
    {
        slot.StoreRetry.Fail(Now);
        Report(slot, RootWatchEvent.ScheduleFailed, storageFailure: failure);
        if (failure.Reason != WatchStorageFailureReason.Contention || slot.StoreRetry.Exhausted)
        {
            Suspend(slot);
        }
    }

    private void FailProbe(Slot slot, RootWatchFailure failure)
    {
        slot.ProbeRetry.Fail(Now);
        slot.Interrupted = true;
        Suspend(slot, failure);
    }

    private void Suspend(Slot slot, RootWatchFailure? failure = null, bool report = true)
    {
        slot.RetryRequest = false;
        if (failure?.Reason is RootWatchFailureReason.Replaced or RootWatchFailureReason.Unsafe or RootWatchFailureReason.AccessDenied)
        {
            slot.SuspendedUnavailable = false;
        }

        if (slot.Watch is { } watch)
        {
            slot.SuspendedUnavailable = slot.VerifiedArm
                && failure?.Reason is RootWatchFailureReason.Unavailable or RootWatchFailureReason.Missing;
            slot.VerifiedArm = false;
            slot.Signals?.Close();
            slot.Signals = null;
            slot.Watch = null;
            slot.Interrupted = true;
            slot.Drain = DrainAsync(watch);
            RootWatchFailure? cancellationFailure = watch.CancellationFailure;
            if (report || cancellationFailure is not null)
            {
                Report(slot, RootWatchEvent.Suspended, cancellationFailure ?? failure);
            }
        }
        else if (report && failure is not null)
        {
            Report(slot, RootWatchEvent.Suspended, failure);
        }
    }

    private async Task DrainAsync(IRootWatchSubscription watch)
    {
        try
        {
            await watch.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            Wake();
        }
    }

    private void ReadSignalsAndDrains()
    {
        foreach (Slot slot in _slots.Values)
        {
            ReadSignal(slot);
            if (slot.Drain is { IsCompleted: true } drain)
            {
                slot.Drain = null;
                drain.GetAwaiter().GetResult();
            }

            if (!slot.Present && slot.Drain is null)
            {
                _slots.Remove(slot.Id);
                RequestRefresh();
            }
        }
    }

    private bool ReadSignal(Slot slot)
    {
        if (slot.Signals is not { } inbox)
        {
            return false;
        }

        (bool lost, int rejected, int saturated, RootWatchFailure? failure) = inbox.TakeNotices();
        if (lost)
        {
            Report(slot, RootWatchEvent.Overflow);
        }

        if (rejected != 0)
        {
            Report(slot, RootWatchEvent.HintRejected, count: rejected);
        }

        if (saturated != 0)
        {
            Report(slot, RootWatchEvent.HintSaturated, count: saturated);
        }

        if (failure is null)
        {
            return false;
        }

        FailProbe(slot, failure);
        return true;
    }

    internal async Task StopAsync()
    {
        foreach (Slot slot in _slots.Values)
        {
            Suspend(slot, report: false);
        }

        await Task.WhenAll(_slots.Values.Where(static slot => slot.Drain is not null)
            .Select(static slot => slot.Drain!)).ConfigureAwait(false);
        ReadSignalsAndDrains();
    }

    private Task WaitAsync(CancellationToken token)
    {
        TimeSpan now = Now;
        TimeSpan due = _refreshDue;
        if (_snapshotRetry.Pending)
        {
            due = EarlierFuture(due, _snapshotRetry.Due, now);
        }
        else
        {
            foreach (Slot slot in _slots.Values)
            {
                if (slot.Eligible && slot.Drain is null)
                {
                    TimeSpan available = Max(slot.StoreRetry.Due, slot.ProbeRetry.Due);
                    due = EarlierFuture(due, available, now);
                    due = EarlierFuture(due, Max(available, slot.PolicyReadDue), now);
                    if (ScheduleAt(slot) is { } schedule)
                    {
                        TimeSpan scheduled = Max(available, schedule);
                        if (scheduled < due)
                        {
                            due = scheduled;
                        }
                    }
                }
            }
        }

        return due > now ? WaitForWakeAsync(due - now, token) : Task.CompletedTask;
    }

    private async Task WaitForWakeAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        using CancellationTokenSource elapsed = new(delay, clock);
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(elapsed.Token, stoppingToken);
        try
        {
            await _wake.Reader.WaitToReadAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (IsOwnedCancellation(error, wait.Token))
        {
            stoppingToken.ThrowIfCancellationRequested();
        }
    }

    private void Wake() => _wake.Writer.TryWrite(0);

    private static bool IsOwnedCancellation(OperationCanceledException error, CancellationToken token) =>
        token.IsCancellationRequested && error.CancellationToken == token;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static TimeSpan? ScheduleAt(Slot slot) =>
        (slot.RetryRequest ? TimeSpan.Zero : slot.Signals?.Due) is { } work
            ? Max(work, Max(slot.ScheduleDue, slot.PolicyReadDue))
            : null;

    private static TimeSpan EarlierFuture(TimeSpan current, TimeSpan candidate, TimeSpan now) =>
        candidate > now && candidate < current ? candidate : current;

    private static int AddCount(int current, int count) => current > int.MaxValue - count ? int.MaxValue : current + count;

    private void Report(Slot? slot, RootWatchEvent kind, RootWatchFailure? failure = null,
        WatchStorageFailure? storageFailure = null, int count = 1)
    {
        ref Notice notice = ref (slot is null ? ref _snapshotNotice : ref slot.Notices[(int)kind]);
        TimeSpan now = Now;
        RootWatchEvent? transition = kind is RootWatchEvent.Suspended or RootWatchEvent.Resumed ? kind : null;
        if (now >= notice.Due || (transition.HasValue && slot?.LastTransition != transition)
            || failure?.Reason == RootWatchFailureReason.CancellationFailed)
        {
            observer.Observe(new(kind, slot?.Id, failure, AddCount(notice.Suppressed, count - 1), storageFailure));
            if (slot is not null && transition.HasValue)
            {
                slot.LastTransition = transition;
            }

            notice = new() { Due = now + DiagnosticInterval };
        }
        else
        {
            notice.Suppressed = AddCount(notice.Suppressed, count);
        }
    }

    private struct Retry
    {
        private int _failures;
        internal bool Pending => _failures != 0;
        internal bool Exhausted => _failures >= 4;
        internal TimeSpan Due { get; private set; }

        internal void Fail(TimeSpan now)
        {
            _failures = Math.Min(4, _failures + 1);
            Due = now + TimeSpan.FromSeconds(_failures switch { 1 => 1, 2 => 5, 3 => 30, _ => 60 });
        }
    }

    private struct Notice
    {
        internal TimeSpan Due;
        internal int Suppressed;
    }

    private sealed class Slot(IndexRoot root)
    {
        internal long Id => Root.Id;
        internal IndexRoot Root = root;
        internal bool Present;
        internal bool Eligible;
        internal bool Interrupted;
        internal bool VerifiedArm;
        internal bool SuspendedUnavailable;
        internal bool AttachmentGap;
        internal bool RetryRequest;
        internal Inbox? Signals;
        internal IRootWatchSubscription? Watch;
        internal Task? Drain;
        internal Retry StoreRetry;
        internal Retry ProbeRetry;
        internal TimeSpan FreshProbeDue;
        internal TimeSpan PolicyReadDue;
        internal TimeSpan ScheduleDue;
        internal RootWatchEvent? LastTransition;
        internal readonly Notice[] Notices = new Notice[(int)RootWatchEvent.HintSaturated + 1];
    }

    private sealed class Inbox(RootExclusionSnapshot policy, Func<TimeSpan> now, Action wake)
    {
        private readonly object _gate = new();
        private RootEventDebouncer? _work = new(policy);
        private bool _nativeLoss;
        private int _rejected;
        private int _saturated;
        private RootWatchFailure? _failure;

        internal TimeSpan? Due
        {
            get
            {
                lock (_gate)
                {
                    return _work?.Due;
                }
            }
        }

        internal bool HasPolicy
        {
            get
            {
                lock (_gate)
                {
                    return _work?.HasPolicy == true;
                }
            }
        }

        internal void Add(RootWatchNotification notification)
        {
            bool notify;
            lock (_gate)
            {
                if (_work is not { } work)
                {
                    return;
                }

                notify = (notification.Lost && !_nativeLoss) || (notification.Failure is not null && _failure is null);
                if (notification.Lost)
                {
                    _nativeLoss = true;
                    work.MarkGap();
                }

                _failure ??= notification.Failure;
                if (!notification.Records.IsEmpty && _failure is null)
                {
                    bool hadWork = work.Due.HasValue;
                    HintAdmission admission = work.Add(notification.Records.Span, now());
                    notify |= (!hadWork && work.Due.HasValue) || (admission.Saturated && _saturated == 0)
                        || (admission.Rejected != 0 && _rejected == 0);
                    _saturated = AddCount(_saturated, admission.Saturated ? 1 : 0);
                    _rejected = AddCount(_rejected, admission.Rejected);
                }
            }

            if (notify)
            {
                wake();
            }
        }

        internal (bool Loss, int Rejected, int Saturated, RootWatchFailure? Failure) TakeNotices()
        {
            lock (_gate)
            {
                var result = (_nativeLoss, _rejected, _saturated, _failure);
                _nativeLoss = false;
                _rejected = 0;
                _saturated = 0;
                _failure = null;
                return result;
            }
        }

        internal void InvalidatePolicy(long revision)
        {
            lock (_gate)
            {
                _work?.InvalidatePolicy(revision);
            }
        }

        internal void SetPolicy(RootExclusionSnapshot snapshot)
        {
            lock (_gate)
            {
                _work?.SetPolicy(snapshot);
            }
        }

        internal void MarkGap()
        {
            lock (_gate)
            {
                _work?.MarkGap();
            }
        }

        internal RootRecheckBatch? Capture(TimeSpan asOf, bool retry)
        {
            lock (_gate)
            {
                return _failure is null ? _work?.Take(asOf, retry) : null;
            }
        }

        internal bool RestoreDeferred(RootRecheckBatch batch)
        {
            lock (_gate)
            {
                return _failure is null && _work?.RestoreDeferred(batch, now()) == true;
            }
        }

        internal void Close()
        {
            lock (_gate)
            {
                _work = null;
            }
        }
    }
}
