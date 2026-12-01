using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

public sealed class SqliteConnectionLease : IDisposable, IAsyncDisposable
{
    private readonly SemaphoreSlim _connectionLifecycleGate;
    private SemaphoreSlim? _gate;

    internal SqliteConnectionLease(
        SqliteConnection connection, SemaphoreSlim gate, SemaphoreSlim connectionLifecycleGate)
    {
        Connection = connection;
        _gate = gate;
        _connectionLifecycleGate = connectionLifecycleGate;
    }

    public SqliteConnection Connection { get; }

    public void Dispose()
    {
        SemaphoreSlim? gate = Interlocked.Exchange(ref _gate, null);
        if (gate is null)
        {
            return;
        }

        _connectionLifecycleGate.Wait();
        try
        {
            Connection.Dispose();
        }
        finally
        {
            _connectionLifecycleGate.Release();
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        SemaphoreSlim? gate = Interlocked.Exchange(ref _gate, null);
        if (gate is null)
        {
            return;
        }

        await _connectionLifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _connectionLifecycleGate.Release();
            gate.Release();
        }
    }
}
