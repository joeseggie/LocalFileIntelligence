namespace LocalFileIntelligence.WindowsService.Ipc;

internal sealed class RootSettlementGate(TimeProvider clock) : IDisposable
{
    private readonly object _sync = new();
    private readonly LinkedList<RootSettlementTicket> _tickets = [];
    private bool _active;
    private bool _disposed;

    internal RootSettlementTicket Register()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RootSettlementTicket ticket = new(this);
            ticket.Node = _tickets.AddLast(ticket);
            SignalHead();
            return ticket;
        }
    }

    internal async Task<bool> EnterAsync(RootSettlementTicket ticket, Func<TimeSpan> admissionBudget,
        CancellationToken token)
    {
        using CancellationTokenSource budget = new(admissionBudget(), clock);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, token);
        try
        {
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    if (_disposed || ticket.Node is null)
                    {
                        return false;
                    }

                    if (!_active && ReferenceEquals(_tickets.First?.Value, ticket))
                    {
                        _active = true;
                        ticket.IsActive = true;
                        return true;
                    }
                }

                await ticket.Ready.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _active = false;
            foreach (RootSettlementTicket ticket in _tickets)
            {
                ticket.Node = null;
                ticket.IsActive = false;
                ticket.Ready.TrySetResult();
            }

            _tickets.Clear();
        }
    }

    internal void Release(RootSettlementTicket ticket)
    {
        lock (_sync)
        {
            if (ticket.Node is not { } node)
            {
                return;
            }

            _tickets.Remove(node);
            ticket.Node = null;
            if (ticket.IsActive)
            {
                _active = false;
                ticket.IsActive = false;
            }

            SignalHead();
        }
    }

    private void SignalHead()
    {
        if (!_active && _tickets.First is { } head)
        {
            head.Value.Ready.TrySetResult();
        }
    }
}

internal sealed class RootSettlementTicket(RootSettlementGate gate) : IDisposable
{
    private RootSettlementGate? _gate = gate;
    private int _enterStarted;

    internal LinkedListNode<RootSettlementTicket>? Node { get; set; }
    internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool IsActive { get; set; }

    internal Task<bool> EnterAsync(Func<TimeSpan> admissionBudget, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _enterStarted, 1) != 0)
        {
            throw new InvalidOperationException("The root settlement ticket has already been entered.");
        }

        RootSettlementGate? owner = Volatile.Read(ref _gate);
        return owner is null ? Task.FromResult(false) : owner.EnterAsync(this, admissionBudget, token);
    }

    public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release(this);
}
