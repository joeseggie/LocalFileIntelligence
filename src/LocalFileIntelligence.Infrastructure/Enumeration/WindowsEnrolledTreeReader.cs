using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Infrastructure.Enrollment;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Enumeration;

internal delegate ValueTask<int> HashFileRead(
    SafeFileHandle file, Memory<byte> buffer, long offset, CancellationToken token);

[SupportedOSPlatform("windows")]
public sealed class WindowsEnrolledTreeReader : IEnrolledTreeReader
{
    private readonly DirectoryPageQuery _query;
    private readonly Func<SafeFileHandle, string, SafeFileHandle> _openChild;
    private readonly Func<SafeFileHandle, string, SafeFileHandle> _openFile;
    private readonly Func<SafeFileHandle, RootDirectoryHandles.BasicInfo> _readBasicInfo;
    private readonly Func<SafeFileHandle, RootDirectoryHandles.StandardInfo> _readStandardInfo;
    private readonly Func<SafeFileHandle, string, SafeFileHandle> _openHashFile;
    private readonly HashFileRead _readHashFile;
    private readonly Func<SafeFileHandle, bool> _isCaseSensitive;

    public WindowsEnrolledTreeReader() : this(WindowsDirectoryCursor.QueryPage) { }

    internal WindowsEnrolledTreeReader(
        DirectoryPageQuery query,
        Func<SafeFileHandle, string, SafeFileHandle>? openChild = null,
        Func<SafeFileHandle, string, SafeFileHandle>? openFile = null,
        Func<SafeFileHandle, RootDirectoryHandles.BasicInfo>? readBasicInfo = null,
        Func<SafeFileHandle, RootDirectoryHandles.StandardInfo>? readStandardInfo = null,
        Func<SafeFileHandle, string, SafeFileHandle>? openHashFile = null,
        HashFileRead? readHashFile = null,
        Func<SafeFileHandle, bool>? isCaseSensitive = null)
    {
        _query = query;
        _openChild = openChild ?? OpenChild;
        _openFile = openFile ?? RootDirectoryHandles.OpenFileForMetadata;
        _readBasicInfo = readBasicInfo ?? RootDirectoryHandles.GetBasicInfo;
        _readStandardInfo = readStandardInfo ?? RootDirectoryHandles.GetStandardInfo;
        _openHashFile = openHashFile ?? RootDirectoryHandles.OpenFileForHash;
        _readHashFile = readHashFile ?? RandomAccess.ReadAsync;
        _isCaseSensitive = isCaseSensitive ?? RootDirectoryHandles.IsCaseSensitive;
    }

    public IEnrolledTreeCursor Open(
        IndexRoot root, RootExclusionSnapshot exclusions, int maximumDepth,
        RootEnumerationMode mode = RootEnumerationMode.Discovery)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(exclusions);
        ArgumentNullException.ThrowIfNull(exclusions.Rules);
        if (exclusions.RootId != root.Id || exclusions.PolicyRevision != root.PolicyRevision)
        {
            throw new ArgumentException("The exclusion snapshot does not match the root policy.", nameof(exclusions));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maximumDepth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumDepth, RootEnumerationLimits.MaximumDepth);
        if (mode is not (RootEnumerationMode.Discovery or RootEnumerationMode.Metadata or RootEnumerationMode.MetadataAndHash))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        return new TreeCursor(root, exclusions.Rules, maximumDepth, mode, this);
    }

    private static SafeFileHandle OpenChild(SafeFileHandle parent, string name) =>
        RootDirectoryHandles.OpenDirectory(name, parent, list: true, forScan: true);

    private sealed class TreeCursor(
        IndexRoot root, RootExclusionRules exclusions, int maximumDepth, RootEnumerationMode mode,
        WindowsEnrolledTreeReader reader)
        : IEnrolledTreeCursor
    {
        private readonly List<WindowsDirectoryCursor> _stack = [];
        private readonly StringBuilder _path = new();
        private readonly StringBuilder _key = new();
        private HashSet<string>? _enteredExactDirectoryKeys;
        private FileHashCapability? _lastFileHash;
        private ulong _volumeSerial;
        private bool _exhausted;
        private bool _faulted;
        private bool _disposed;
        private bool _canSkipDirectory;

        public bool TryReadNext([NotNullWhen(true)] out RootEnumerationRecord? record, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            InvalidateFileHash();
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
                    _stack.Add(new WindowsDirectoryCursor(handle, 0, 0, reader._query));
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

            _path.Length = parent.PathLength;
            int separatorLength = _path.Length == 0 ? 0 : 1;
            bool supported = _path.Length + separatorLength + child.Name.Length <= 32767 && IsSupportedComponent(child.Name);
            bool isDirectory = (child.Attributes & FileAttributes.Directory) != 0;
            string? traversalOnlyKey = null;
            if (supported && exclusions.Rules.Count != 0)
            {
                _key.Length = parent.KeyLength;
                if (separatorLength != 0)
                {
                    _key.Append('\\');
                }

                _key.Append(child.Name.ToUpperInvariant());
                string key = _key.ToString();
                ExclusionMatch match = exclusions.MatchOwnKey(key);
                if (match == ExclusionMatch.Recursive || (match == ExclusionMatch.Exact && !isDirectory))
                {
                    return new RootEnumerationRecord.PolicySkip();
                }

                if (match == ExclusionMatch.Exact)
                {
                    traversalOnlyKey = key;
                }
            }

            if (AttributeGap(child.Attributes, child.ReparseTag) is { } attributeGap)
            {
                return new RootEnumerationRecord.Gap(attributeGap);
            }

            if (!supported)
            {
                return new RootEnumerationRecord.Gap(RootEnumerationGap.UnsupportedName);
            }

            if (separatorLength != 0)
            {
                _path.Append('\\');
            }

            _path.Append(child.Name);
            if (isDirectory)
            {
                return InspectDirectory(parent, child, traversalOnlyKey, token);
            }

            return mode == RootEnumerationMode.Discovery
                ? Discovery(child.Id, IndexEntryType.File, child.Attributes)
                : InspectFile(parent, child, token);
        }

        private RootEnumerationRecord InspectDirectory(
            WindowsDirectoryCursor parent, WindowsDirectoryRecord child, string? traversalOnlyKey, CancellationToken token)
        {
            SafeFileHandle? handle = null;
            try
            {
                token.ThrowIfCancellationRequested();
                handle = reader._openChild(parent.Handle, child.Name);
                token.ThrowIfCancellationRequested();
                RootDirectoryHandles.BasicInfo basic = reader._readBasicInfo(handle);
                if (OpenedAttributeGap(basic.Attributes, isDirectory: true) is { } openedGap)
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
                if (reader._isCaseSensitive(handle))
                {
                    return new RootEnumerationRecord.Gap(RootEnumerationGap.UnsupportedCaseSensitivity);
                }

                if (traversalOnlyKey is not null
                    && !(_enteredExactDirectoryKeys ??= new(StringComparer.Ordinal)).Add(traversalOnlyKey))
                {
                    return new RootEnumerationRecord.Gap(RootEnumerationGap.NormalizedPathConflict);
                }

                bool collect = mode != RootEnumerationMode.Discovery && traversalOnlyKey is null;
                RootEnumerationRecord entry = traversalOnlyKey is not null ? new RootEnumerationRecord.PolicySkip()
                    : collect ? Verified(IndexEntryType.Directory, identity, basic, size: 0)
                    : Discovery(child.Id, IndexEntryType.Directory, basic.Attributes);
                if (entry is RootEnumerationRecord.Gap)
                {
                    return entry;
                }

                _stack.Add(new WindowsDirectoryCursor(handle, _path.Length, _key.Length, reader._query));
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

                if (standard.Directory != 0)
                {
                    return new RootEnumerationRecord.Gap(RootEnumerationGap.ChildReplaced);
                }

                RootEnumerationRecord entry = Verified(IndexEntryType.File, identity, basic, standard.EndOfFile);
                if (mode == RootEnumerationMode.MetadataAndHash && entry is RootEnumerationRecord.VerifiedEntry file)
                {
                    _lastFileHash = new FileHashCapability(reader, parent.Handle, child.Name, new(identity, basic, standard));
                    return file with { Hash = _lastFileHash };
                }

                return entry;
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
            InvalidateFileHash();
            while (_stack.Count != 0)
            {
                Pop();
            }

            _disposed = true;
        }

        private void InvalidateFileHash()
        {
            _lastFileHash?.Invalidate();
            _lastFileHash = null;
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

        private readonly record struct FileSnapshot(
            RootDirectoryHandles.FileIdentity Identity, FileAttributes Attributes, long Length,
            long Created, long LastWrite, long Changed, bool DeletePending, bool IsDirectory)
        {
            internal FileSnapshot(RootDirectoryHandles.FileIdentity identity, RootDirectoryHandles.BasicInfo basic,
                RootDirectoryHandles.StandardInfo standard)
                : this(identity, basic.Attributes, standard.EndOfFile, basic.CreationTime, basic.LastWriteTime,
                    basic.ChangeTime, standard.DeletePending != 0, standard.Directory != 0)
            { }
        }

        private sealed class FileHashCapability(
            WindowsEnrolledTreeReader reader, SafeFileHandle parent, string leaf, FileSnapshot expected) : IVerifiedFileHash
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
                    using SafeFileHandle file = reader._openHashFile(parent, leaf);
                    if (!Matches(file, token))
                    {
                        return new(FileHashOutcome.Changed);
                    }

                    string? digest = await StreamingSha256.ComputeAsync(expected.Length,
                        (buffer, offset, cancellationToken) => reader._readHashFile(file, buffer, offset, cancellationToken),
                        token).ConfigureAwait(false);
                    if (digest is null || !Matches(file, token))
                    {
                        return new(FileHashOutcome.Changed);
                    }

                    return new(FileHashOutcome.Verified, digest);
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

            private bool Matches(SafeFileHandle file, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                RootDirectoryHandles.BasicInfo basic = reader._readBasicInfo(file);
                token.ThrowIfCancellationRequested();
                RootDirectoryHandles.FileIdentity identity = RootDirectoryHandles.GetIdentity(file);
                token.ThrowIfCancellationRequested();
                RootDirectoryHandles.StandardInfo standard = reader._readStandardInfo(file);
                token.ThrowIfCancellationRequested();
                return new FileSnapshot(identity, basic, standard) == expected;
            }
        }
    }
}
