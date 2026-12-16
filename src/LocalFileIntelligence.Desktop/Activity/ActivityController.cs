using System.ComponentModel;
using System.Text.Json;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.Desktop.Activity;

internal sealed class ActivityController(
    Func<GetOwnerActivityRequest, CancellationToken, Task<OwnerActivityReadOutcome>> read,
    TimeProvider clock, Func<Action, bool> tryPost, OwnerControlAdmission? admission = null) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly OwnerControlAdmission _admission = admission ?? OwnerControlAdmission.Shared;
    private ActivityState _state = new();
    private GetOwnerActivityRequest? _pending;
    private CancellationTokenSource? _attempt;
    private Task? _cancelling;
    private Task? _pump;
    private bool _visible;
    private bool _closed;

    internal event Action<ActivityState>? StateChanged;

    internal ActivityState State
    {
        get { lock (_gate) { return _state; } }
    }

    internal void SetVisible(bool visible)
    {
        ActivityState? changed = null;
        lock (_gate)
        {
            if (_closed || visible == _visible)
            {
                return;
            }

            _visible = visible;
            if (visible)
            {
                QueuePage(_state.RequestedBeforeId);
            }
            else
            {
                _pending = null;
                CancelAttempt();
                changed = _state = _state with { IsLoading = false, IsStale = _state.Page is not null };
            }
        }

        if (changed is not null)
        {
            Publish(changed);
        }
    }

    internal void Select(OwnerActivityView view, OwnerActivityFilter filter)
    {
        if (!Enum.IsDefined(view))
        {
            throw new ArgumentOutOfRangeException(nameof(view));
        }

        if (!Enum.IsDefined(filter))
        {
            throw new ArgumentOutOfRangeException(nameof(filter));
        }

        ActivityState? changed = null;
        lock (_gate)
        {
            if (_closed || (_state.View == view && _state.Filter == filter))
            {
                return;
            }

            _state = new() { View = view, Filter = filter };
            if (_visible)
            {
                QueuePage(0);
            }
            else
            {
                changed = _state;
            }
        }

        if (changed is not null)
        {
            Publish(changed);
        }
    }

    internal void Refresh() => Navigate(static _ => 0L);
    internal void Newest() => Refresh();
    internal void RetryConnection() => Navigate(static state => state.RequestedBeforeId);
    internal void Older() => Navigate(static state => state.HasOlder ? state.Page?.NextBeforeId : null);

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_closed)
            {
                _closed = true;
                _pending = null;
                _state = new() { View = _state.View, Filter = _state.Filter };
                CancelAttempt();
            }

            return _pump is { } pump ? new(pump) : default;
        }
    }

    private void Navigate(Func<ActivityState, long?> cursor)
    {
        lock (_gate)
        {
            if (_visible && !_closed && cursor(_state) is { } beforeId)
            {
                QueuePage(beforeId);
            }
        }
    }

    private void QueuePage(long beforeId)
    {
        _pending = new() { View = _state.View, Filter = _state.Filter, BeforeId = beforeId };
        _state = _state with { IsLoading = true, RequestedBeforeId = beforeId };
        CancelAttempt();
        _pump ??= Task.Run(PumpAsync);
    }

    private void CancelAttempt()
    {
        if (_cancelling is null && _attempt is { } attempt)
        {
            _cancelling = attempt.CancelAsync();
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            await ReadPendingAsync().ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                // A request can arrive after the loop finds no work but before it retires.
                _pump = _visible && !_closed && _pending is not null ? Task.Run(PumpAsync) : null;
            }
        }
    }

    private async Task ReadPendingAsync()
    {
        while (true)
        {
            CancellationTokenSource attempt;
            GetOwnerActivityRequest request;
            ActivityState loading;
            lock (_gate)
            {
                if (_closed || !_visible || _pending is not { } next)
                {
                    return;
                }

                request = next;
                _pending = null;
                _attempt = attempt = new();
                loading = _state;
            }

            try
            {
                if (!Publish(loading))
                {
                    continue;
                }

                OwnerActivityReadOutcome outcome = await ReadOnceAsync(request, attempt.Token).ConfigureAwait(false);
                ActivityState? completed = null;
                lock (_gate)
                {
                    if (!attempt.IsCancellationRequested && _visible && !_closed)
                    {
                        OwnerActivityPage? page = outcome.IsTransient ? _state.Page : outcome.Page;
                        completed = _state = _state with
                        {
                            Page = page,
                            Outcome = outcome,
                            IsStale = outcome.IsTransient && page is not null,
                            IsLoading = false,
                        };
                    }
                }

                if (completed is not null)
                {
                    Publish(completed);
                }
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested)
            {
            }
            finally
            {
                Task? cancelling;
                lock (_gate)
                {
                    cancelling = _cancelling;
                    _cancelling = null;
                    _attempt = null;
                }

                using (attempt)
                {
                    if (cancelling is not null)
                    {
                        await cancelling.ConfigureAwait(false);
                    }
                }
            }
        }
    }

    private async Task<OwnerActivityReadOutcome> ReadOnceAsync(GetOwnerActivityRequest request, CancellationToken token)
    {
        using IDisposable? slot = await _admission.WaitForReadAsync(clock, token).ConfigureAwait(false);
        if (slot is null)
        {
            return new(OwnerActivityReadState.Busy);
        }

        try
        {
            token.ThrowIfCancellationRequested();
            return await read(request, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or JsonException or Win32Exception
            || error is OperationCanceledException && !token.IsCancellationRequested)
        {
            return new(OwnerActivityReadState.ClientStateError);
        }
    }

    private bool Publish(ActivityState state)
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
            // A dispatcher that throws on enqueue is no longer available.
        }

        lock (_gate)
        {
            if (!_closed && ReferenceEquals(state, _state))
            {
                _state = state with
                {
                    Page = null,
                    IsLoading = false,
                    IsStale = false,
                    Outcome = new(OwnerActivityReadState.ClientStateError),
                };
            }
        }

        return false;
    }

    private void NotifyCurrent(ActivityState state)
    {
        Action<ActivityState>? notify;
        lock (_gate)
        {
            notify = !_closed && ReferenceEquals(state, _state) ? StateChanged : null;
        }

        notify?.Invoke(state);
    }
}
