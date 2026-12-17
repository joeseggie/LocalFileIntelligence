using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Infrastructure.Enrollment;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Enumeration;

internal enum NamedMatch { Missing, Ambiguous, Unique }

[SupportedOSPlatform("windows")]
internal static class WindowsNamedPath
{
    internal static NamedMatch FindUnique(NamedDirectoryPageQuery query, SafeFileHandle parent, string name, string key,
        CancellationToken token, out WindowsDirectoryRecord found)
    {
        string? filter = name;
        using WindowsDirectoryCursor cursor = new(parent, 0, 0, Query, leaveOpen: true);
        try
        {
            if (!cursor.TryReadNext(out found, token))
            {
                return NamedMatch.Missing;
            }
        }
        catch (DirectoryNativeException error) when (error.IsNtStatus && error.Code == unchecked((int)0xC000000F))
        {
            // STATUS_NO_SUCH_FILE on the initial exact-name query, not an open or a continuation.
            found = default;
            return NamedMatch.Missing;
        }

        return IsLongNameMatch(found, key) && !cursor.TryReadNext(out _, token)
            ? NamedMatch.Unique : NamedMatch.Ambiguous;

        int Query(SafeFileHandle handle, Span<byte> buffer, out nuint bytes)
        {
            int result = query(handle, buffer, filter, out bytes);
            filter = null;
            return result;
        }
    }

    internal static bool IsLongNameMatch(WindowsDirectoryRecord found, string key) =>
        !found.Name.AsSpan().ContainsAny('\\', '/') && IndexEntryPath.IsValid(found.Name)
        && found.Name.ToUpperInvariant() == key;

    internal static bool IsUnsafe(FileAttributes attributes, uint reparseTag = 0) =>
        RootDirectoryHandles.IsOffline(attributes) || reparseTag != 0
        || (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0;

    internal static SafeFileHandle OpenChild(SafeFileHandle parent, string leaf) =>
        RootDirectoryHandles.OpenDirectory(leaf, parent, list: true, forScan: true);

    internal static PathJobOutcome? CheckDirectory(
        SafeFileHandle handle, WindowsDirectoryRecord expected, ulong volume, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FileAttributes attributes = RootDirectoryHandles.GetAttributes(handle);
        if (IsUnsafe(attributes))
        {
            return PathJobOutcome.PathUnsafe;
        }

        token.ThrowIfCancellationRequested();
        RootDirectoryHandles.FileIdentity identity = RootDirectoryHandles.GetIdentity(handle);
        token.ThrowIfCancellationRequested();
        RootDirectoryHandles.StandardInfo standard = RootDirectoryHandles.GetStandardInfo(handle);
        if (identity.VolumeSerial != volume || identity.Id != expected.Id || standard.DeletePending != 0
            || standard.Directory == 0 || (attributes & FileAttributes.Directory) == 0)
        {
            return PathJobOutcome.RootRecheckRequired;
        }

        token.ThrowIfCancellationRequested();
        return RootDirectoryHandles.IsCaseSensitive(handle) ? PathJobOutcome.PathUnsafe : null;
    }
}
