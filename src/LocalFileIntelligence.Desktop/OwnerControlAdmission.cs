namespace LocalFileIntelligence.Desktop;

internal sealed class OwnerControlAdmission
{
    private static readonly TimeSpan ReadWait = TimeSpan.FromSeconds(2);
    internal static OwnerControlAdmission Shared { get; } = new();

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _read = new(1, 1);
    private int _manualWaiters;
    private int _mutations;

    internal IDisposable BeginMutation()
    {
        lock (_gate)
        {
            _mutations++;
        }

        return new Reservation(() =>
        {
            lock (_gate)
            {
                _mutations--;
            }
        });
    }

    internal IDisposable? TryReserveDashboardPoll()
    {
        lock (_gate)
        {
            return _manualWaiters == 0 && _mutations == 0 && _read.Wait(0) ? ReadReservation() : null;
        }
    }

    internal async Task<IDisposable?> WaitForReadAsync(TimeProvider clock, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_manualWaiters == 0 && _read.Wait(0))
            {
                return ReadReservation();
            }

            _manualWaiters++;
        }

        bool acquired = false;
        try
        {
            using CancellationTokenSource deadline = new(ReadWait, clock);
            using CancellationTokenSource waiting = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            try
            {
                await _read.WaitAsync(waiting.Token).ConfigureAwait(false);
                acquired = true;
                token.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested)
                {
                    return null;
                }

                acquired = false;
                return ReadReservation();
            }
            catch (OperationCanceledException) when (waiting.IsCancellationRequested)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }
        finally
        {
            lock (_gate)
            {
                _manualWaiters--;
            }

            if (acquired)
            {
                _read.Release();
            }
        }
    }

    private Reservation ReadReservation() => new(() => _read.Release());

    private sealed class Reservation(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
