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

    public WindowsEnrolledTreeReader() : this(WindowsDirectoryCursor.QueryPage) { }

    internal WindowsEnrolledTreeReader(
        DirectoryPageQuery query, Func<SafeFileHandle, string, SafeFileHandle>? openChild = null)
    {
        _query = query;
        _openChild = openChild ?? OpenChild;
    }

    public IEnrolledTreeCursor Open(IndexRoot root, int maximumDepth)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumDepth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumDepth, RootEnumerationLimits.MaximumDepth);
        return new TreeCursor(root, maximumDepth, _query, _openChild);
    }

    private static SafeFileHandle OpenChild(SafeFileHandle parent, string name) =>
        RootDirectoryHandles.OpenDirectory(name, parent, list: true, forScan: true);

    private sealed class TreeCursor(
        IndexRoot root, int maximumDepth, DirectoryPageQuery query, Func<SafeFileHandle, string, SafeFileHandle> openChild)
        : IEnrolledTreeCursor
    {
        private readonly List<WindowsDirectoryCursor> _stack = [];
        private readonly StringBuilder _path = new();
        private ulong _volumeSerial;
        private bool _exhausted;
        private bool _faulted;
        private bool _disposed;

        public bool TryReadNext([NotNullWhen(true)] out RootEnumerationRecord? record, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_faulted)
            {
                throw new InvalidOperationException("The tree cursor ended with a fatal error.");
            }

            if (_stack.Count == 0)
            {
                try
                {
                    SafeFileHandle handle = WindowsRootDirectoryVerifier.OpenForScan(root, out _volumeSerial, cancellationToken);
                    _stack.Add(new WindowsDirectoryCursor(handle, 0, query));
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
            bool isDirectory = (child.Attributes & FileAttributes.Directory) != 0;
            FileAttributes attributes = child.Attributes;
            if (isDirectory)
            {
                SafeFileHandle? handle = null;
                try
                {
                    token.ThrowIfCancellationRequested();
                    handle = openChild(parent.Handle, child.Name);
                    token.ThrowIfCancellationRequested();
                    attributes = RootDirectoryHandles.GetAttributes(handle);
                    if ((attributes & FileAttributes.Directory) == 0)
                    {
                        return new RootEnumerationRecord.Gap(RootEnumerationGap.ChildReplaced);
                    }

                    if (AttributeGap(attributes, reparseTag: 0) is { } openedGap)
                    {
                        return new RootEnumerationRecord.Gap(openedGap);
                    }

                    token.ThrowIfCancellationRequested();
                    RootDirectoryHandles.FileIdentity identity = RootDirectoryHandles.GetIdentity(handle);
                    if (identity.VolumeSerial != _volumeSerial || identity.Id != child.Id)
                    {
                        return new RootEnumerationRecord.Gap(RootEnumerationGap.ChildReplaced);
                    }

                    token.ThrowIfCancellationRequested();
                    if (RootDirectoryHandles.IsCaseSensitive(handle))
                    {
                        return new RootEnumerationRecord.Gap(RootEnumerationGap.UnsupportedCaseSensitivity);
                    }

                    _stack.Add(new WindowsDirectoryCursor(handle, _path.Length, query));
                    handle = null;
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

            return new RootEnumerationRecord.Entry(new RootEnumerationEntry(root.Id, root.PolicyRevision,
                _path.ToString(), isDirectory ? IndexEntryType.Directory : IndexEntryType.File,
                RootDirectoryHandles.FormatFileId(child.Id), attributes));
        }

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
