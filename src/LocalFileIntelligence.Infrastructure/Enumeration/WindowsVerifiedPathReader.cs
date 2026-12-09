using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Infrastructure.Enrollment;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Enumeration;

[SupportedOSPlatform("windows")]
public sealed class WindowsVerifiedPathReader : IVerifiedPathReader
{
    private readonly NamedDirectoryPageQuery _query;
    private readonly Func<SafeFileHandle, string, SafeFileHandle> _openFile;
    private readonly Func<SafeFileHandle, string, SafeFileHandle> _openHash;
    private readonly HashFileRead _readHash;
    private readonly Func<SafeFileHandle, RootDirectoryHandles.BasicInfo> _readBasic;
    private readonly Func<SafeFileHandle, RootDirectoryHandles.StandardInfo> _readStandard;

    public WindowsVerifiedPathReader() : this(WindowsDirectoryCursor.QueryNamedPage) { }

    internal WindowsVerifiedPathReader(NamedDirectoryPageQuery query,
        Func<SafeFileHandle, string, SafeFileHandle>? openFile = null,
        Func<SafeFileHandle, string, SafeFileHandle>? openHash = null, HashFileRead? readHash = null,
        Func<SafeFileHandle, RootDirectoryHandles.BasicInfo>? readBasic = null,
        Func<SafeFileHandle, RootDirectoryHandles.StandardInfo>? readStandard = null)
    {
        _query = query;
        _openFile = openFile ?? RootDirectoryHandles.OpenFileForMetadata;
        _openHash = openHash ?? RootDirectoryHandles.OpenFileForHash;
        _readHash = readHash ?? RandomAccess.ReadAsync;
        _readBasic = readBasic ?? RootDirectoryHandles.GetBasicInfo;
        _readStandard = readStandard ?? RootDirectoryHandles.GetStandardInfo;
    }

    public PathJobOutcome? ProbeRoot(IndexRoot root, CancellationToken token)
    {
        try
        {
            using SafeFileHandle handle = WindowsRootDirectoryVerifier.OpenForScan(root, out _, token);
            return null;
        }
        catch (Exception error) when (WindowsDirectoryErrors.IsVerificationFailure(error))
        {
            token.ThrowIfCancellationRequested();
            return WindowsDirectoryErrors.ForPathRoot(error);
        }
    }

    public VerifiedPathLookup Open(IndexRoot root, RootExclusionSnapshot exclusions, string pathKey, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (root.Id != exclusions.RootId || root.PolicyRevision != exclusions.PolicyRevision)
        {
            throw new ArgumentException("The exclusion snapshot does not match the root policy.", nameof(exclusions));
        }

        if (!IndexEntryPath.TryNormalizeKey(pathKey, out string? normalized) || pathKey != normalized
            || IndexEntryPath.HasShortAliasComponent(pathKey)
            || exclusions.Rules.MatchKey(pathKey) != ExclusionMatch.None)
        {
            return new VerifiedPathLookup.Rejected(PathJobOutcome.PathUnsafe);
        }

        string[] components = pathKey.Split('\\', RootEnumerationLimits.MaximumDepth + 1);
        if (components.Length > RootEnumerationLimits.MaximumDepth)
        {
            return new VerifiedPathLookup.Rejected(PathJobOutcome.PathUnsafe);
        }

        SafeFileHandle rootHandle;
        ulong volume;
        try
        {
            rootHandle = WindowsRootDirectoryVerifier.OpenForScan(root, out volume, token);
        }
        catch (Exception error) when (WindowsDirectoryErrors.IsVerificationFailure(error))
        {
            token.ThrowIfCancellationRequested();
            return new VerifiedPathLookup.Rejected(WindowsDirectoryErrors.ForPathRoot(error));
        }

        List<SafeFileHandle> handles = [rootHandle];
        List<WindowsDirectoryRecord> directories = new(components.Length - 1);
        List<VerifiedPathAncestor> ancestors = new(components.Length - 1);
        string[] actual = new string[components.Length];
        int prefixLength = 0;
        bool transferred = false;
        try
        {
            for (int index = 0; index < components.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                SafeFileHandle parent = handles[^1];
                string component = components[index];
                if (FindUnique(parent, component, token) is not { } found)
                {
                    return new VerifiedPathLookup.Rejected(PathJobOutcome.RootRecheckRequired);
                }

                if (IsUnsafe(found.Attributes, found.ReparseTag))
                {
                    return new VerifiedPathLookup.Rejected(PathJobOutcome.PathUnsafe);
                }

                actual[index] = found.Name;
                prefixLength += component.Length + (index == 0 ? 0 : 1);
                bool directory = (found.Attributes & FileAttributes.Directory) != 0;
                bool leaf = index == components.Length - 1;
                if (directory == leaf)
                {
                    return new VerifiedPathLookup.Rejected(PathJobOutcome.RootRecheckRequired);
                }

                if (!leaf)
                {
                    SafeFileHandle child = OpenChild(parent, found.Name);
                    handles.Add(child);
                    if (CheckDirectory(child, found, volume, token) is { } failure)
                    {
                        return new VerifiedPathLookup.Rejected(failure);
                    }

                    directories.Add(found);
                    ancestors.Add(new(pathKey[..prefixLength], $"{volume:x16}:{RootDirectoryHandles.FormatFileId(found.Id)}"));
                    continue;
                }

                using SafeFileHandle file = _openFile(parent, found.Name);
                FileSnapshot snapshot = FileSnapshot.Read(file, _readBasic, _readStandard, token,
                    out RootDirectoryHandles.BasicInfo basic);
                if (IsUnsafe(snapshot.Attributes))
                {
                    return new VerifiedPathLookup.Rejected(PathJobOutcome.PathUnsafe);
                }

                if (snapshot.Identity.VolumeSerial != volume || snapshot.Identity.Id != found.Id
                    || snapshot.DeletePending || snapshot.IsDirectory || (snapshot.Attributes & FileAttributes.Directory) != 0)
                {
                    return new VerifiedPathLookup.Rejected(PathJobOutcome.FileChanged);
                }

                if (WindowsEntryMetadata.Create(root, string.Join('\\', actual), IndexEntryType.File,
                        snapshot.Identity, basic, snapshot.Length) is not { } metadata)
                {
                    return new VerifiedPathLookup.Rejected(PathJobOutcome.PathInvalidMetadata);
                }

                OpenedFile opened = new(this, root, volume, handles, directories, found.Name, snapshot, new(metadata, ancestors));
                transferred = true;
                return new VerifiedPathLookup.Opened(opened);
            }

            throw new InvalidOperationException("Path lookup ended without inspecting the leaf.");
        }
        catch (Exception error) when (IsPathVerificationFailure(error))
        {
            token.ThrowIfCancellationRequested();
            return new VerifiedPathLookup.Rejected(WindowsDirectoryErrors.ForPath(error));
        }
        finally
        {
            if (!transferred)
            {
                Close(handles);
            }
        }
    }

    private WindowsDirectoryRecord? FindUnique(SafeFileHandle parent, string component, CancellationToken token)
    {
        string? filter = component;
        using WindowsDirectoryCursor cursor = new(parent, 0, 0, Query, leaveOpen: true);
        // One lookup page, plus at most one exhaustion check. Never enumerate the parent.
        return cursor.TryReadNext(out WindowsDirectoryRecord found, token)
            && !found.Name.AsSpan().ContainsAny('\\', '/')
            && IndexEntryPath.IsValid(found.Name)
            && found.Name.ToUpperInvariant() == component
            && !cursor.TryReadNext(out _, token) ? found : null;

        int Query(SafeFileHandle handle, Span<byte> buffer, out nuint bytes)
        {
            int result = _query(handle, buffer, filter, out bytes);
            filter = null;
            return result;
        }
    }

    private static bool IsPathVerificationFailure(Exception error) =>
        error is DirectoryNativeException or DirectoryVerificationException or UnauthorizedAccessException;

    private static bool IsUnsafe(FileAttributes attributes, uint reparseTag = 0) =>
        RootDirectoryHandles.IsOffline(attributes) || reparseTag != 0
        || (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0;

    private static SafeFileHandle OpenChild(SafeFileHandle parent, string leaf) =>
        RootDirectoryHandles.OpenDirectory(leaf, parent, list: true, forScan: true);

    private static PathJobOutcome? CheckDirectory(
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

    private static void Close(List<SafeFileHandle> handles)
    {
        for (int index = handles.Count - 1; index >= 0; index--)
        {
            handles[index].Dispose();
        }
    }

    private sealed class OpenedFile(
        WindowsVerifiedPathReader reader, IndexRoot root, ulong volume, List<SafeFileHandle> handles,
        List<WindowsDirectoryRecord> directories, string leaf, FileSnapshot snapshot, VerifiedPathObservation observation)
        : IVerifiedPathFile
    {
        private readonly FileHashCapability _hash = new(handles[^1], leaf, snapshot,
            reader._openHash, reader._readHash, reader._readBasic, reader._readStandard);
        private bool _disposed;

        public VerifiedPathObservation Observation { get; } = observation;

        public async ValueTask<VerifiedPathHash> HashAsync(CancellationToken token)
        {
            if (Recheck(token) is { } failure)
            {
                return new(failure);
            }

            try
            {
                FileHashResult result = await _hash.HashAsync(token).ConfigureAwait(false);
                return result.Outcome switch
                {
                    FileHashOutcome.Verified => new(PathJobOutcome.HashVerified, result.Digest),
                    FileHashOutcome.Changed => new(PathJobOutcome.FileChanged),
                    FileHashOutcome.Busy => new(PathJobOutcome.HashBusy),
                    FileHashOutcome.ReadFailed => new(PathJobOutcome.HashReadFailed),
                    FileHashOutcome.VolumeUnavailable => new(PathJobOutcome.RootUnavailable),
                    _ => throw new InvalidOperationException("The file hash returned an invalid outcome."),
                };
            }
            catch (Exception error) when (IsPathVerificationFailure(error))
            {
                token.ThrowIfCancellationRequested();
                return new(WindowsDirectoryErrors.ForPath(error));
            }
            catch (IOException)
            {
                token.ThrowIfCancellationRequested();
                return new(PathJobOutcome.NativeIoFailed);
            }
        }

        public PathJobOutcome? Recheck(CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                WindowsRootDirectoryVerifier.RecheckForScan(root, handles[0], volume, token);
                using SafeFileHandle current = WindowsRootDirectoryVerifier.OpenForScan(root, out ulong currentVolume, token);
                if (currentVolume != volume)
                {
                    return PathJobOutcome.RootUnverified;
                }
            }
            catch (Exception error) when (WindowsDirectoryErrors.IsVerificationFailure(error))
            {
                token.ThrowIfCancellationRequested();
                return WindowsDirectoryErrors.ForPathRoot(error);
            }

            try
            {
                for (int index = 0; index < directories.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    WindowsDirectoryRecord directory = directories[index];
                    using SafeFileHandle current = OpenChild(handles[index], directory.Name);
                    if (CheckDirectory(current, directory, volume, token) is { } failure)
                    {
                        return failure;
                    }
                }
            }
            catch (Exception error) when (IsPathVerificationFailure(error))
            {
                token.ThrowIfCancellationRequested();
                return WindowsDirectoryErrors.ForPath(error);
            }

            try
            {
                token.ThrowIfCancellationRequested();
                using SafeFileHandle file = reader._openFile(handles[^1], leaf);
                FileSnapshot current = FileSnapshot.Read(file, reader._readBasic, reader._readStandard, token);
                return IsUnsafe(current.Attributes) ? PathJobOutcome.PathUnsafe
                    : current == snapshot ? null : PathJobOutcome.FileChanged;
            }
            catch (Exception error) when (IsPathVerificationFailure(error))
            {
                token.ThrowIfCancellationRequested();
                PathJobOutcome outcome = WindowsDirectoryErrors.ForPath(error);
                return outcome == PathJobOutcome.RootRecheckRequired ? PathJobOutcome.FileChanged : outcome;
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                _hash.Invalidate();
                Close(handles);
            }
        }
    }
}
