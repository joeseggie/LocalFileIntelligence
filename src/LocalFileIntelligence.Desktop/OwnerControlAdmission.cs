namespace LocalFileIntelligence.Desktop;

internal sealed class OwnerControlAdmission
{
    private int _mutations;

    internal bool TryAdmitDashboardPoll() => Volatile.Read(ref _mutations) == 0;

    internal IDisposable BeginMutation()
    {
        Interlocked.Increment(ref _mutations);
        return new Mutation(this);
    }

    private sealed class Mutation(OwnerControlAdmission owner) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref owner._mutations);
    }
}
