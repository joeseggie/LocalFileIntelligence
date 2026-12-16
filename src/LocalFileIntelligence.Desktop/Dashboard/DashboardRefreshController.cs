using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.Desktop.Dashboard;

internal sealed class DashboardRefreshController(
    Func<CancellationToken, Task<DashboardReadOutcome>> read, TimeProvider clock, Func<Action, bool> tryPost,
    OwnerControlAdmission? admission = null) : IAsyncDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private const int RetryLimit = 3;
    private readonly object _gate = new();
    private readonly OwnerControlAdmission _admission = admission ?? OwnerControlAdmission.Shared;
    private DashboardState _state = new();
    private TaskCompletionSource _wake = NewSignal();
    private Task? _poll;
    private CancellationTokenSource? _attempt;
    private Task? _attemptCancellation;
    private TimeSpan? _nextDelay;
    private int _failures;
    private bool _visible;
    private bool _closed;

    internal event Action<DashboardState>? StateChanged;

    internal DashboardState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    internal void SetVisible(bool visible)
    {
        DashboardState? changed = null;
        lock (_gate)
        {
            if (_closed || visible == _visible)
            {
                return;
            }

            _visible = visible;
            if (!visible)
            {
                CancelAttempt();
                _nextDelay = null;
                changed = _state = _state with { IsRefreshing = false };
            }
            else if (_state.PauseReason != DashboardPauseReason.TerminalFailure)
            {
                _failures = 0;
                _nextDelay = TimeSpan.Zero;
                _poll ??= Task.Run(PollAsync);
            }

            Wake();
        }

        if (changed is not null)
        {
            Publish(changed);
        }
    }

    internal void Refresh()
    {
        lock (_gate)
        {
            if (_closed || !_visible)
            {
                return;
            }

            _failures = 0;
            if (!_state.IsRefreshing)
            {
                _nextDelay = TimeSpan.Zero;
                Wake();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_closed)
            {
                _closed = true;
                _state = _state with { IsRefreshing = false };
                CancelAttempt();
                Wake();
            }

            return _poll is { } poll ? new(poll) : default;
        }
    }

    private async Task PollAsync()
    {
        while (true)
        {
            Task wake;
            TimeSpan? delay;
            IDisposable? slot = null;
            CancellationTokenSource? attempt = null;
            DashboardState? refreshing = null;
            lock (_gate)
            {
                if (_closed)
                {
                    return;
                }

                wake = _wake.Task;
                delay = _visible ? _nextDelay : null;
                if (delay == TimeSpan.Zero && (slot = _admission.TryAdmitDashboardPoll()) is null)
                {
                    delay = _nextDelay = Interval;
                }

                if (delay == TimeSpan.Zero)
                {
                    _attempt = attempt = new();
                    refreshing = _state = _state with
                    {
                        IsRefreshing = true,
                        LastAttemptAt = clock.GetUtcNow(),
                        PauseReason = null,
                    };
                }
            }

            if (slot is not null && attempt is not null && refreshing is not null)
            {
                await ReadOnceAsync(attempt, refreshing, slot).ConfigureAwait(false);
            }
            else if (delay is { } interval)
            {
                using CancellationTokenSource timerStop = new();
                Task tick = Task.Delay(interval, clock, timerStop.Token);
                if (await Task.WhenAny(tick, wake).ConfigureAwait(false) == tick)
                {
                    lock (_gate)
                    {
                        if (!wake.IsCompleted)
                        {
                            _nextDelay = TimeSpan.Zero;
                        }
                    }
                }
                else
                {
                    timerStop.Cancel();
                }
            }
            else
            {
                await wake.ConfigureAwait(false);
            }
        }
    }

    private async Task ReadOnceAsync(CancellationTokenSource attempt, DashboardState refreshing, IDisposable slot)
    {
        DashboardState? changed = null;
        try
        {
            if (!Publish(refreshing))
            {
                return;
            }

            attempt.Token.ThrowIfCancellationRequested();
            DashboardReadOutcome outcome = await ReadOutcomeAsync(attempt.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (!attempt.IsCancellationRequested)
                {
                    changed = Complete(outcome);
                }
            }
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        {
        }
        finally
        {
            Task cancellation;
            lock (_gate)
            {
                cancellation = _attemptCancellation ?? Task.CompletedTask;
                _attemptCancellation = null;
                _attempt = null;
            }

            try
            {
                await cancellation.ConfigureAwait(false);
            }
            finally
            {
                attempt.Dispose();
                slot.Dispose();
            }
        }

        if (changed is not null)
        {
            Publish(changed);
        }
    }

    private async Task<DashboardReadOutcome> ReadOutcomeAsync(CancellationToken token)
    {
        try
        {
            return await read(token).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is InvalidOperationException
            || (failure is OperationCanceledException && !token.IsCancellationRequested))
        {
            return new(DashboardReadState.ClientStateError);
        }
    }

    private DashboardState Complete(DashboardReadOutcome outcome)
    {
        DashboardPauseReason? pause = null;
        if (outcome.State is DashboardReadState.Ready or DashboardReadState.Starting)
        {
            _failures = 0;
            _nextDelay = Interval;
        }
        else if (outcome.IsTransient)
        {
            pause = ++_failures > RetryLimit ? DashboardPauseReason.RetryExhausted : null;
            _nextDelay = pause is null ? Interval * _failures : null;
        }
        else
        {
            pause = DashboardPauseReason.TerminalFailure;
            _nextDelay = null;
        }

        DashboardState previous = _state;
        return _state = previous with
        {
            Outcome = outcome,
            Snapshot = outcome.IsTransient ? previous.Snapshot : outcome.Snapshot,
            IsStale = outcome.IsTransient && previous.Snapshot is not null,
            IsRefreshing = false,
            PauseReason = pause,
        };
    }

    private bool Publish(DashboardState state)
    {
        try
        {
            if (tryPost(() => NotifyCurrent(state)))
            {
                return true;
            }
        }
        catch (InvalidOperationException)
        {
            // Treat a dispatcher that cannot accept work the same as a refused enqueue.
        }

        lock (_gate)
        {
            if (!_closed && ReferenceEquals(state, _state))
            {
                Complete(new(DashboardReadState.ClientStateError));
            }
        }

        return false;
    }

    private void NotifyCurrent(DashboardState state)
    {
        Action<DashboardState>? notify;
        lock (_gate)
        {
            notify = !_closed && ReferenceEquals(state, _state) ? StateChanged : null;
        }

        notify?.Invoke(state);
    }

    private void CancelAttempt()
    {
        if (_attemptCancellation is null && _attempt is { } attempt)
        {
            _attemptCancellation = attempt.CancelAsync();
        }
    }

    private void Wake()
    {
        _wake.SetResult();
        _wake = NewSignal();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
