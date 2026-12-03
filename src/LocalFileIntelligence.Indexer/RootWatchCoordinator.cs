using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Indexer;

public enum WatchStorageFailureReason { Unexpected, Contention, Unavailable }

public readonly record struct WatchStorageFailure(WatchStorageFailureReason Reason, int? SqliteExtendedError = null);

public enum RootWatchEvent { Suspended, Resumed, Overflow, ScheduleFailed, SnapshotFailed }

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
    IReadOnlyDictionary<long, long> completedStartupPolicies, IReadOnlySet<long> deferredStartupRoots,
    IRootWatchObserver observer, TimeProvider clock)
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

    public void RequestRefresh()
    {
        Interlocked.Exchange(ref _refreshRequested, 1);
        Wake();
    }

    public async Task RunAsync(CancellationToken stoppingToken)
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
            await StopAsync().ConfigureAwait(false);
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
        StartupIndexingPass.CanStartScan(root) && !deferredStartupRoots.Contains(root.Id) && !overlapsStorage(root);

    private void ApplyRegistration(Slot slot, IndexRoot? root)
    {
        slot.Present = root is not null;
        slot.Eligible = IsEligible(root) && SameEnrollment(slot.Root, root);
        if (!slot.Eligible)
        {
            Suspend(slot);
            return;
        }

        if (root is not null)
        {
            slot.Loss |= slot.Root.PolicyRevision != root.PolicyRevision;
            slot.Root = root;
        }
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
        bool schedule = mayAdmit && slot.Loss && now >= slot.ScheduleDue;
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

        if (!mayAdmit)
        {
            return;
        }

        if (slot.Watch is null)
        {
            if (!await ReadAdmissionAsync(slot, token, passToken).ConfigureAwait(false))
            {
                return;
            }

            Inbox inbox = new(Wake);
            RootWatchArmResult result = await Task.Run(() => factory.Arm(slot.Root, inbox.Add, token), token)
                .ConfigureAwait(false);
            switch (result)
            {
                case RootWatchArmResult.Armed armed:
                    slot.Watch = armed.Subscription;
                    slot.Signals = inbox;
                    token.ThrowIfCancellationRequested();
                    slot.Loss |= slot.Interrupted || !completedStartupPolicies.TryGetValue(slot.Id, out long revision)
                        || revision != slot.Root.PolicyRevision;
                    if (slot.Interrupted)
                    {
                        Report(slot, RootWatchEvent.Resumed);
                    }

                    slot.ProbeRetry = default;
                    slot.FreshProbeDue = Now + FreshProbeInterval;
                    schedule = slot.Loss && Now >= slot.ScheduleDue;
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

        if (schedule && !ReadSignal(slot))
        {
            await ScheduleAsync(slot, token, passToken).ConfigureAwait(false);
        }
        else if (!slot.Loss)
        {
            slot.StoreRetry = default;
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

    private async Task ScheduleAsync(Slot slot, CancellationToken token, CancellationToken passToken)
    {
        long revision = slot.Root.PolicyRevision;
        ReconcileEnqueueOutcome result;
        try
        {
            token.ThrowIfCancellationRequested();
            result = await AwaitStorageAsync(scheduler.TryEnqueueAsync(slot.Id, revision, clock.GetUtcNow(), token), token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (ClassifySlotStorageFailure(error, token, passToken) is var failure
            && failure.Reason != WatchStorageFailureReason.Unexpected)
        {
            FailStorage(slot, failure);
            return;
        }

        switch (result)
        {
            case ReconcileEnqueueOutcome.Queued:
                // New loss during the write remains in the subscription inbox.
                slot.Loss = false;
                slot.StoreRetry = default;
                slot.ScheduleDue = Now + RefreshInterval;
                break;
            case ReconcileEnqueueOutcome.AlreadyRunning:
                slot.StoreRetry = default;
                slot.ScheduleDue = Now + FreshProbeInterval;
                break;
            case ReconcileEnqueueOutcome.NotAdmitted:
                if (await ReadAdmissionAsync(slot, token, passToken).ConfigureAwait(false))
                {
                    if (slot.Root.PolicyRevision == revision)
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
        if (slot.Watch is { } watch)
        {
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

        (bool lost, RootWatchFailure? failure) = inbox.Take();
        if (lost)
        {
            slot.Loss = true;
            Report(slot, RootWatchEvent.Overflow);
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
                    if (slot.Loss)
                    {
                        due = EarlierFuture(due, Max(available, slot.ScheduleDue), now);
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

    private static TimeSpan EarlierFuture(TimeSpan current, TimeSpan candidate, TimeSpan now) =>
        candidate > now && candidate < current ? candidate : current;

    private void Report(Slot? slot, RootWatchEvent kind, RootWatchFailure? failure = null, WatchStorageFailure? storageFailure = null)
    {
        ref Notice notice = ref (slot is null ? ref _snapshotNotice : ref slot.Notices[(int)kind]);
        TimeSpan now = Now;
        RootWatchEvent? transition = kind is RootWatchEvent.Suspended or RootWatchEvent.Resumed ? kind : null;
        if (now >= notice.Due || (transition.HasValue && slot?.LastTransition != transition)
            || failure?.Reason == RootWatchFailureReason.CancellationFailed)
        {
            observer.Observe(new(kind, slot?.Id, failure, notice.Suppressed, storageFailure));
            if (slot is not null && transition.HasValue)
            {
                slot.LastTransition = transition;
            }

            notice = new() { Due = now + DiagnosticInterval };
        }
        else if (notice.Suppressed < int.MaxValue)
        {
            notice.Suppressed++;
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
        internal bool Loss;
        internal Inbox? Signals;
        internal IRootWatchSubscription? Watch;
        internal Task? Drain;
        internal Retry StoreRetry;
        internal Retry ProbeRetry;
        internal TimeSpan FreshProbeDue;
        internal TimeSpan ScheduleDue;
        internal RootWatchEvent? LastTransition;
        internal readonly Notice[] Notices = new Notice[(int)RootWatchEvent.SnapshotFailed];
    }

    private sealed class Inbox(Action wake)
    {
        private readonly object _gate = new();
        private bool _closed;
        private bool _loss;
        private RootWatchFailure? _failure;

        internal void Add(RootWatchSignal signal, RootWatchFailure? failure)
        {
            bool notify;
            lock (_gate)
            {
                if (_closed)
                {
                    return;
                }

                bool lost = (signal & RootWatchSignal.Loss) != 0;
                notify = (lost && !_loss) || (failure is not null && _failure is null);
                _loss |= lost;
                _failure ??= failure;
            }

            if (notify)
            {
                wake();
            }
        }

        internal (bool Loss, RootWatchFailure? Failure) Take()
        {
            lock (_gate)
            {
                var result = (_loss, _failure);
                _loss = false;
                _failure = null;
                return result;
            }
        }

        internal void Close()
        {
            lock (_gate)
            {
                _closed = true;
            }
        }
    }
}
