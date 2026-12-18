using System.Runtime.Versioning;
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
    UnsafeAcl,
    AccessDenied,
    SchemaIncompatible,
    RecoveryRequired,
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

public enum WorkerDiagnosticSlotFailure
{
    Busy,
    Unsafe,
    Unavailable,
}

public sealed class WorkerDiagnosticSlotException : IOException
{
    internal WorkerDiagnosticSlotException(WorkerDiagnosticSlotFailure failure, Exception? cause = null)
        : base("The worker could not open a diagnostic slot safely.", cause)
    {
        Failure = failure;
    }

    public WorkerDiagnosticSlotFailure Failure { get; }
}

internal sealed record InstalledStorageOwner(string Sid, string LocalAppData);

internal sealed class InstalledStorageGuardException(WorkerStorageFailure failure, Exception? cause = null)
    : IOException("Installed storage could not be verified.", cause)
{
    internal WorkerStorageFailure Failure { get; } = failure;
}

public sealed class WorkerStorageOwner : IDisposable
{
    public const int DiagnosticSlotCount = 4;

    private readonly string _volumePath;
    private readonly FileStream _workerLock;
    private readonly string? _installedSid;
    private bool _disposed;

    internal WorkerStorageOwner(
        SqliteConnectionFactory factory, string volumePath, FileStream workerLock, string? installedSid = null)
    {
        Factory = factory;
        _volumePath = volumePath;
        _workerLock = workerLock;
        _installedSid = installedSid;
    }

    public SqliteConnectionFactory Factory { get; }

    public bool Overlaps(IndexRoot root) => Overlaps(root.Path, root.VolumeIdentity);

    internal bool Overlaps(string canonicalPath, string volumeIdentity)
    {
        string path = SelectedFolderPath.Normalize(canonicalPath);
        return SelectedFolderPath.Overlaps(_volumePath, volumeIdentity + path[3..]);
    }

    [SupportedOSPlatform("windows")]
    public FileStream? OpenDiagnosticSlot(int slot, bool create)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, DiagnosticSlotCount);
        return SqliteStorageGuard.OpenDiagnosticSlot(_volumePath, slot, create, _installedSid);
    }

    public void Dispose()
    {
        _disposed = true;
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
