using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Infrastructure.Enrollment;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Enumeration;

[SupportedOSPlatform("windows")]
public sealed class WindowsEnrolledTreeReader : IEnrolledTreeReader
{
    private readonly DirectoryPageQuery _query;
    private readonly Func<SafeFileHandle, string, SafeFileHandle> _openChild;
    private readonly Func<SafeFileHandle, string, SafeFileHandle> _openFile;
    private readonly Func<SafeFileHandle, RootDirectoryHandles.BasicInfo> _readBasicInfo;
    private readonly Func<SafeFileHandle, RootDirectoryHandles.StandardInfo> _readStandardInfo;

    public WindowsEnrolledTreeReader() : this(WindowsDirectoryCursor.QueryPage) { }

    internal WindowsEnrolledTreeReader(
        DirectoryPageQuery query,
        Func<SafeFileHandle, string, SafeFileHandle>? openChild = null,
        Func<SafeFileHandle, string, SafeFileHandle>? openFile = null,
        Func<SafeFileHandle, RootDirectoryHandles.BasicInfo>? readBasicInfo = null,
        Func<SafeFileHandle, RootDirectoryHandles.StandardInfo>? readStandardInfo = null)
    {
        _query = query;
        _openChild = openChild ?? OpenChild;
        _openFile = openFile ?? RootDirectoryHandles.OpenFileForMetadata;
        _readBasicInfo = readBasicInfo ?? RootDirectoryHandles.GetBasicInfo;
        _readStandardInfo = readStandardInfo ?? RootDirectoryHandles.GetStandardInfo;
    }

    public IEnrolledTreeCursor Open(IndexRoot root, int maximumDepth, RootEnumerationMode mode = RootEnumerationMode.Discovery)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumDepth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumDepth, RootEnumerationLimits.MaximumDepth);
        if (mode is not (RootEnumerationMode.Discovery or RootEnumerationMode.Metadata))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        return new TreeCursor(root, maximumDepth, mode, this);
    }

    private static SafeFileHandle OpenChild(SafeFileHandle parent, string name) =>
        RootDirectoryHandles.OpenDirectory(name, parent, list: true, forScan: true);

    private sealed class TreeCursor(IndexRoot root, int maximumDepth, RootEnumerationMode mode, WindowsEnrolledTreeReader reader)
        : IEnrolledTreeCursor
    {
        private readonly List<WindowsDirectoryCursor> _stack = [];
        private readonly StringBuilder _path = new();
        private ulong _volumeSerial;
        private bool _exhausted;
        private bool _faulted;
        private bool _disposed;
        private bool _canSkipDirectory;

        public bool TryReadNext([NotNullWhen(true)] out RootEnumerationRecord? record, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _canSkipDirectory = false;
            if (_faulted)
            {
                throw new InvalidOperationException("The tree cursor ended with a fatal error.");
            }

            if (_stack.Count == 0)
            {
                try
                {
                    SafeFileHandle handle = WindowsRootDirectoryVerifier.OpenForScan(root, out _volumeSerial, cancellationToken);
                    _stack.Add(new WindowsDirectoryCursor(handle, 0, reader._query));
                }
                catch (Exception error) when (WindowsDirectoryErrors.IsVerificationFailure(error))
                {
                    record = Fatal(WindowsDirectoryErrors.ForRoot(error));
                    return true;
                }
            }

            while (!_exhausted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WindowsDirectoryCursor parent = _stack[^1];
                WindowsDirectoryRecord child;
                try
                {
                    if (!parent.TryReadNext(out child, cancellationToken))
                    {
                        if (_stack.Count == 1)
                        {
                            _exhausted = true;
                        }
                        else
                        {
                            Pop();
                        }

                        continue;
                    }
                }
                catch (DirectoryNativeException error)
                {
                    record = NativeFailure(error, isRoot: _stack.Count == 1);
                    if (record is RootEnumerationRecord.Gap)
                    {
                        Pop();
                    }

                    return true;
                }
                catch (DirectoryVerificationException error)
                {
                    record = Fatal(WindowsDirectoryErrors.ForRoot(error));
                    return true;
                }

                if (child.Name is "." or "..")
                {
                    continue;
                }

                record = InspectChild(parent, child, cancellationToken);
                return true;
            }

            record = null;
            return false;
        }

        public void SkipLastDirectory()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_canSkipDirectory)
            {
                throw new InvalidOperationException("Only a just-delivered verified directory can be skipped.");
            }

            _canSkipDirectory = false;
            Pop();
        }

        public RootEnumerationFailure? RecheckRoot(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_exhausted)
            {
                throw new InvalidOperationException("The root cannot be rechecked before the cursor is exhausted.");
            }

            try
            {
                WindowsRootDirectoryVerifier.RecheckForScan(root, _stack[0].Handle, _volumeSerial, cancellationToken);
                return null;
            }
            catch (Exception error) when (WindowsDirectoryErrors.IsVerificationFailure(error))
            {
                return WindowsDirectoryErrors.ForRoot(error);
            }
        }

        private RootEnumerationRecord InspectChild(
            WindowsDirectoryCursor parent, WindowsDirectoryRecord child, CancellationToken token)
        {
            if (_stack.Count > maximumDepth)
            {
                return new RootEnumerationRecord.Gap(RootEnumerationGap.DepthLimit);
            }

            if (AttributeGap(child.Attributes, child.ReparseTag) is { } attributeGap)
            {
                return new RootEnumerationRecord.Gap(attributeGap);
            }

            _path.Length = parent.PathLength;
            int separatorLength = _path.Length == 0 ? 0 : 1;
            if (_path.Length + separatorLength + child.Name.Length > 32767 || !IsSupportedComponent(child.Name))
            {
                return new RootEnumerationRecord.Gap(RootEnumerationGap.UnsupportedName);
            }

            if (separatorLength != 0)
            {
                _path.Append('\\');
            }

            _path.Append(child.Name);
            if ((child.Attributes & FileAttributes.Directory) != 0)
            {
                return InspectDirectory(parent, child, token);
            }

            return mode == RootEnumerationMode.Metadata
                ? InspectFile(parent, child, token)
                : Discovery(child.Id, IndexEntryType.File, child.Attributes);
        }

        private RootEnumerationRecord InspectDirectory(
            WindowsDirectoryCursor parent, WindowsDirectoryRecord child, CancellationToken token)
        {
            SafeFileHandle? handle = null;
            try
            {
                token.ThrowIfCancellationRequested();
                handle = reader._openChild(parent.Handle, child.Name);
                token.ThrowIfCancellationRequested();
                bool collect = mode == RootEnumerationMode.Metadata;
                RootDirectoryHandles.BasicInfo basic = collect ? reader._readBasicInfo(handle) : default;
                FileAttributes attributes = collect ? basic.Attributes : RootDirectoryHandles.GetAttributes(handle);
                if (OpenedAttributeGap(attributes, isDirectory: true) is { } openedGap)
                {
                    return new RootEnumerationRecord.Gap(openedGap);
                }

                token.ThrowIfCancellationRequested();
                RootDirectoryHandles.FileIdentity identity = RootDirectoryHandles.GetIdentity(handle);
                if (!MatchesIdentity(identity, child.Id))
                {
                    return new RootEnumerationRecord.Gap(RootEnumerationGap.ChildReplaced);
                }

                token.ThrowIfCancellationRequested();
                if (RootDirectoryHandles.IsCaseSensitive(handle))
                {
                    return new RootEnumerationRecord.Gap(RootEnumerationGap.UnsupportedCaseSensitivity);
                }

                RootEnumerationRecord entry = collect
                    ? Verified(IndexEntryType.Directory, identity, basic, size: 0)
                    : Discovery(child.Id, IndexEntryType.Directory, attributes);
                if (entry is RootEnumerationRecord.Gap)
                {
                    return entry;
                }

                _stack.Add(new WindowsDirectoryCursor(handle, _path.Length, reader._query));
                _canSkipDirectory = collect;
                handle = null;
                return entry;
            }
            catch (DirectoryNativeException error)
            {
                return NativeFailure(error, isRoot: false);
            }
            catch (DirectoryVerificationException error)
            {
                return Fatal(WindowsDirectoryErrors.ForRoot(error));
            }
            finally
            {
                handle?.Dispose();
            }
        }

        private RootEnumerationRecord InspectFile(
            WindowsDirectoryCursor parent, WindowsDirectoryRecord child, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                using SafeFileHandle handle = reader._openFile(parent.Handle, child.Name);
                token.ThrowIfCancellationRequested();
                RootDirectoryHandles.BasicInfo basic = reader._readBasicInfo(handle);
                if (OpenedAttributeGap(basic.Attributes, isDirectory: false) is { } openedGap)
                {
                    return new RootEnumerationRecord.Gap(openedGap);
                }

                token.ThrowIfCancellationRequested();
                RootDirectoryHandles.FileIdentity identity = RootDirectoryHandles.GetIdentity(handle);
                if (!MatchesIdentity(identity, child.Id))
                {
                    return new RootEnumerationRecord.Gap(RootEnumerationGap.ChildReplaced);
                }

                token.ThrowIfCancellationRequested();
                RootDirectoryHandles.StandardInfo standard = reader._readStandardInfo(handle);
                if (standard.DeletePending != 0)
                {
                    return new RootEnumerationRecord.Gap(RootEnumerationGap.FileVanished);
                }

                return standard.Directory != 0
                    ? new RootEnumerationRecord.Gap(RootEnumerationGap.ChildReplaced)
                    : Verified(IndexEntryType.File, identity, basic, standard.EndOfFile);
            }
            catch (DirectoryNativeException error)
            {
                return WindowsDirectoryErrors.ForFile(error) is { } gap
                    ? new RootEnumerationRecord.Gap(gap)
                    : Fatal(WindowsDirectoryErrors.ForRoot(error));
            }
            catch (DirectoryVerificationException error)
            {
                return Fatal(WindowsDirectoryErrors.ForRoot(error));
            }
        }

        private RootEnumerationRecord Discovery(Guid id, IndexEntryType type, FileAttributes attributes) =>
            new RootEnumerationRecord.Entry(new(root.Id, root.PolicyRevision, _path.ToString(), type,
                RootDirectoryHandles.FormatFileId(id), attributes));

        private RootEnumerationRecord Verified(
            IndexEntryType type, RootDirectoryHandles.FileIdentity identity, RootDirectoryHandles.BasicInfo basic, long size) =>
            WindowsEntryMetadata.Create(root, _path.ToString(), type, identity, basic, size) is { } metadata
                ? new RootEnumerationRecord.VerifiedEntry(metadata)
                : new RootEnumerationRecord.Gap(RootEnumerationGap.InvalidMetadata);

        private bool MatchesIdentity(RootDirectoryHandles.FileIdentity identity, Guid listedId) =>
            identity.VolumeSerial == _volumeSerial && identity.Id == listedId;

        private static RootEnumerationGap? OpenedAttributeGap(FileAttributes attributes, bool isDirectory) =>
            ((attributes & FileAttributes.Directory) != 0) != isDirectory
                ? RootEnumerationGap.ChildReplaced
                : AttributeGap(attributes, reparseTag: 0);

        private RootEnumerationRecord NativeFailure(DirectoryNativeException error, bool isRoot) =>
            !isRoot && WindowsDirectoryErrors.ForChild(error) is { } gap
                ? new RootEnumerationRecord.Gap(gap)
                : Fatal(WindowsDirectoryErrors.ForRoot(error));

        private RootEnumerationRecord.Fatal Fatal(RootEnumerationFailure reason)
        {
            _faulted = true;
            return new RootEnumerationRecord.Fatal(reason);
        }

        private void Pop()
        {
            int top = _stack.Count - 1;
            _stack[top].Dispose();
            _stack.RemoveAt(top);
        }

        public void Dispose()
        {
            while (_stack.Count != 0)
            {
                Pop();
            }

            _disposed = true;
        }

        private static RootEnumerationGap? AttributeGap(FileAttributes attributes, uint reparseTag)
        {
            if (RootDirectoryHandles.IsOffline(attributes))
            {
                return RootEnumerationGap.PlaceholderSkipped;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0 || reparseTag != 0)
            {
                return RootEnumerationGap.ReparseNotFollowed;
            }

            return (attributes & FileAttributes.Device) != 0 ? RootEnumerationGap.UnsupportedEntryType : null;
        }

        private static bool IsSupportedComponent(string name)
        {
            if (name.AsSpan().ContainsAny('\\', '/'))
            {
                return false;
            }

            try
            {
                _ = IndexEntryPath.Normalize(name);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }
    }
}
