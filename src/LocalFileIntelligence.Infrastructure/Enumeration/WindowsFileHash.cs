using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Infrastructure.Enrollment;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Enumeration;

internal delegate ValueTask<int> HashFileRead(SafeFileHandle file, Memory<byte> buffer, long offset, CancellationToken token);

[SupportedOSPlatform("windows")]
internal readonly record struct FileSnapshot(
    RootDirectoryHandles.FileIdentity Identity, FileAttributes Attributes, long Length,
    long Created, long LastWrite, long Changed, bool DeletePending, bool IsDirectory)
{
    internal FileSnapshot(RootDirectoryHandles.FileIdentity identity, RootDirectoryHandles.BasicInfo basic,
        RootDirectoryHandles.StandardInfo standard)
        : this(identity, basic.Attributes, standard.EndOfFile, basic.CreationTime, basic.LastWriteTime,
            basic.ChangeTime, standard.DeletePending != 0, standard.Directory != 0)
    { }

    internal static FileSnapshot Read(SafeFileHandle file, Func<SafeFileHandle, RootDirectoryHandles.BasicInfo> readBasic,
        Func<SafeFileHandle, RootDirectoryHandles.StandardInfo> readStandard, CancellationToken token) =>
        Read(file, readBasic, readStandard, token, out _);

    internal static FileSnapshot Read(SafeFileHandle file, Func<SafeFileHandle, RootDirectoryHandles.BasicInfo> readBasic,
        Func<SafeFileHandle, RootDirectoryHandles.StandardInfo> readStandard, CancellationToken token,
        out RootDirectoryHandles.BasicInfo basic)
    {
        token.ThrowIfCancellationRequested();
        basic = readBasic(file);
        token.ThrowIfCancellationRequested();
        RootDirectoryHandles.FileIdentity identity = RootDirectoryHandles.GetIdentity(file);
        token.ThrowIfCancellationRequested();
        RootDirectoryHandles.StandardInfo standard = readStandard(file);
        token.ThrowIfCancellationRequested();
        return new(identity, basic, standard);
    }
}

[SupportedOSPlatform("windows")]
internal sealed class FileHashCapability(
    SafeFileHandle parent, string leaf, FileSnapshot expected,
    Func<SafeFileHandle, string, SafeFileHandle> open, HashFileRead read,
    Func<SafeFileHandle, RootDirectoryHandles.BasicInfo> readBasic,
    Func<SafeFileHandle, RootDirectoryHandles.StandardInfo> readStandard) : IVerifiedFileHash
{
    private int _unavailable;

    public ValueTask<FileHashResult> HashAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _unavailable, 1) != 0)
        {
            throw new InvalidOperationException("The hash capability is no longer available.");
        }

        return ReadAsync(cancellationToken);
    }

    public void Invalidate() => Interlocked.Exchange(ref _unavailable, 1);

    private async ValueTask<FileHashResult> ReadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using SafeFileHandle file = open(parent, leaf);
            if (FileSnapshot.Read(file, readBasic, readStandard, token) != expected)
            {
                return new(FileHashOutcome.Changed);
            }

            string? digest = await StreamingSha256.ComputeAsync(expected.Length,
                (buffer, offset, cancellationToken) => read(file, buffer, offset, cancellationToken),
                token).ConfigureAwait(false);
            return digest is null || FileSnapshot.Read(file, readBasic, readStandard, token) != expected
                ? new(FileHashOutcome.Changed) : new(FileHashOutcome.Verified, digest);
        }
        catch (Exception error) when (WindowsDirectoryErrors.ForHash(error) is { } outcome)
        {
            if (outcome != FileHashOutcome.VolumeUnavailable)
            {
                token.ThrowIfCancellationRequested();
            }

            return new(outcome);
        }
    }
}
