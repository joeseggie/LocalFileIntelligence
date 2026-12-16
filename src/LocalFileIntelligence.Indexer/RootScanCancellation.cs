namespace LocalFileIntelligence.Indexer;

public sealed class RootScanCancellation
{
    private readonly object _gate = new();
    private readonly Dictionary<long, HashSet<Lease>> _active = [];
    private readonly Dictionary<long, long?> _currentPolicies = [];

    public Lease BeginScan(long rootId, long policyRevision, CancellationToken stoppingToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rootId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(policyRevision);
        Lease lease = new(this, rootId, policyRevision, stoppingToken);
        bool stale;
        lock (_gate)
        {
            if (!_active.TryGetValue(rootId, out HashSet<Lease>? scans))
            {
                scans = [];
                _active.Add(rootId, scans);
            }

            scans.Add(lease);
            stale = _currentPolicies.TryGetValue(rootId, out long? currentPolicyRevision)
                && (currentPolicyRevision is null || policyRevision < currentPolicyRevision);
        }

        if (stale)
        {
            lease.Cancel();
        }

        return lease;
    }

    public void CancelStale(long rootId, long? currentPolicyRevision)
    {
        Lease[] stale;
        lock (_gate)
        {
            bool hasScans = _active.TryGetValue(rootId, out HashSet<Lease>? scans) && scans.Count != 0;
            if (currentPolicyRevision is null && !hasScans)
            {
                _currentPolicies.Remove(rootId);
                stale = [];
            }
            else
            {
                _currentPolicies[rootId] = currentPolicyRevision;
                stale = hasScans
                    ? scans!.Where(scan => currentPolicyRevision is null || scan.PolicyRevision < currentPolicyRevision).ToArray()
                    : [];
            }
        }

        foreach (Lease scan in stale)
        {
            scan.Cancel();
        }
    }

    private void Remove(Lease lease)
    {
        lock (_gate)
        {
            if (_active.TryGetValue(lease.RootId, out HashSet<Lease>? scans))
            {
                scans.Remove(lease);
                if (scans.Count == 0)
                {
                    _active.Remove(lease.RootId);
                    if (_currentPolicies.TryGetValue(lease.RootId, out long? currentPolicyRevision)
                        && currentPolicyRevision is null)
                    {
                        _currentPolicies.Remove(lease.RootId);
                    }
                }
            }
        }
    }

    public sealed class Lease : IDisposable
    {
        private readonly object _gate = new();
        private readonly RootScanCancellation _owner;
        private readonly CancellationTokenSource _source;
        private bool _disposed;

        internal Lease(RootScanCancellation owner, long rootId, long policyRevision, CancellationToken stoppingToken)
        {
            _owner = owner;
            RootId = rootId;
            PolicyRevision = policyRevision;
            _source = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        }

        public long RootId { get; }
        public long PolicyRevision { get; }
        public CancellationToken Token => _source.Token;

        internal void Cancel()
        {
            lock (_gate)
            {
                if (_disposed || _source.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    _source.Cancel();
                }
                catch (AggregateException)
                {
                }
            }
        }

        public void Dispose()
        {
            _owner.Remove(this);
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _source.Dispose();
            }
        }
    }
}
