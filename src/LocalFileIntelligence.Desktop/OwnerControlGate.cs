namespace LocalFileIntelligence.Desktop;

internal sealed class OwnerControlGate
{
    internal static OwnerControlGate Shared { get; } = new();

    private readonly object _gate = new();
    private readonly SemaphoreSlim _slot = new(1, 1);
    private int _waitingMutations;

    internal IDisposable? TryEnterPoll()
    {
        lock (_gate)
        {
            return _waitingMutations == 0 && _slot.Wait(0) ? new Lease(_slot) : null;
        }
    }

    internal async Task<IDisposable> EnterMutationAsync(CancellationToken token)
    {
        lock (_gate)
        {
            _waitingMutations++;
        }
        try
        {
            await _slot.WaitAsync(token).ConfigureAwait(false);
            return new Lease(_slot);
        }
        finally
        {
            lock (_gate)
            {
                _waitingMutations--;
            }
        }
    }

    private sealed class Lease(SemaphoreSlim slot) : IDisposable
    {
        private SemaphoreSlim? _slot = slot;

        public void Dispose() => Interlocked.Exchange(ref _slot, null)?.Release();
    }
}
