using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Storage;

public enum WorkerStorageFailure
{
    InvalidDirectory,
    WorkingDirectory,
    DirectoryUnavailable,
    LeaseBusy,
    LeaseUnavailable,
}

public sealed class WorkerStorageOpenException : Exception
{
    internal WorkerStorageOpenException(WorkerStorageFailure failure, Exception? cause = null)
        : base("The worker could not open its database.", cause)
    {
        Failure = failure;
    }

    public WorkerStorageFailure Failure { get; }
}

public sealed class WorkerStorageOwner : IDisposable
{
    private readonly string _volumePath;
    private readonly FileStream _workerLock;

    internal WorkerStorageOwner(SqliteConnectionFactory factory, string volumePath, FileStream workerLock)
    {
        Factory = factory;
        _volumePath = volumePath;
        _workerLock = workerLock;
    }

    public SqliteConnectionFactory Factory { get; }

    public bool Overlaps(IndexRoot root)
    {
        string path = SelectedFolderPath.Normalize(root.Path);
        return SelectedFolderPath.Overlaps(_volumePath, root.VolumeIdentity + path[3..]);
    }

    public void Dispose()
    {
        try
        {
            Factory.Dispose();
        }
        catch (InvalidOperationException)
        {
            // A live SQLite lease must keep the process-exclusive handle open until process exit.
            _workerLock.SafeFileHandle.SetHandleAsInvalid();
            throw;
        }

        _workerLock.Dispose();
    }
}
