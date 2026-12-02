using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Storage;

internal sealed class SqliteStorageGuard : IDisposable
{
    private const uint FileReadData = 0x0001;
    private const uint FileAddFile = 0x0002;
    private const uint FileTraverse = 0x0020;
    private const uint FileDeleteChild = 0x0040;
    private const uint FileReadAttributes = 0x0080;
    private const uint ReadControl = 0x00020000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint GenericReadWrite = 0xC0000000;
    private const uint CreateNew = 1;
    private const uint OpenExisting = 3;
    private const uint OpenAlways = 4;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagOpenNoRecall = 0x00100000;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagWriteThrough = 0x80000000;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileAttributesOfflineOrRecall = 0x00001000 | 0x00040000 | 0x00400000;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorWriteProtect = 19;
    private const int ErrorSharingViolation = 32;
    private const int ErrorPrivilegeNotHeld = 1314;

    private readonly string _directoryPath;
    private readonly string _databasePath;
    private readonly string? _installedSid;
    private readonly List<SafeFileHandle> _directoryHandles = [];
    private readonly List<FileIdentity> _directoryIdentities = [];
    private SafeFileHandle? _databaseHandle;
    private FileIdentity? _databaseIdentity;

    private SqliteStorageGuard(string directoryPath, string databasePath, string? installedSid)
    {
        _directoryPath = directoryPath;
        _databasePath = databasePath;
        _installedSid = installedSid;
    }

    public static SqliteStorageGuard Create(
        string directoryPath, string databasePath, string? installedSid = null, CancellationToken cancellationToken = default)
    {
        SqliteStorageGuard guard = new(directoryPath, databasePath, installedSid);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                guard.OpenAndPinDirectoryChain(cancellationToken);
                guard.VerifyDataDirectoryAccess();
            }

            return guard;
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    public void ValidateBeforeOpen(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows())
        {
            ValidateDirectoryChain(cancellationToken);
            VerifyDataDirectoryAccess();
            if (_installedSid is { } owner)
            {
                ValidateInstalledDatabaseObjects(owner, cancellationToken);
                return;
            }
        }

        ValidateDatabaseObjects();
    }

    internal void ValidateAfterOpen(CancellationToken cancellationToken)
    {
        if (_installedSid is not null)
        {
            ValidateBeforeOpen(cancellationToken);
        }
    }

    [SupportedOSPlatform("windows")]
    internal string GetCanonicalVolumePath() => GetCanonicalVolumePath(_directoryHandles[^1]);

    internal bool HasPinnedDatabase => _databaseIdentity is not null;

    [SupportedOSPlatform("windows")]
    internal static FileStream OpenWorkerLock(string volumePath, string? installedSid)
    {
        string path = volumePath + @"\index.db.worker.lock";
        SafeFileHandle handle = CreateFile(path, GenericReadWrite, (uint)FileShare.None,
            IntPtr.Zero, OpenAlways, FileFlagOpenReparsePoint | NoRecall(installedSid), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (installedSid is not null && IsAccessDenied(error))
            {
                throw new InstalledStorageGuardException(WorkerStorageFailure.AccessDenied, new Win32Exception(error));
            }

            throw new Win32Exception(error, "Could not open the database ownership file.");
        }

        return VerifyWorkerFile(handle, path, bufferSize: 4096, installedSid: installedSid);
    }

    [SupportedOSPlatform("windows")]
    internal static FileStream? OpenDiagnosticSlot(string volumePath, int slot, bool create, string? installedSid)
    {
        string path = DiagnosticSlotPath(volumePath, slot);
        SafeFileHandle handle = CreateFile(path, GenericReadWrite, FileShareRead, IntPtr.Zero,
            create ? CreateNew : OpenExisting, FileFlagOpenReparsePoint | FileFlagWriteThrough | NoRecall(installedSid), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (!create && error == ErrorFileNotFound)
            {
                return null;
            }

            throw new WorkerDiagnosticSlotException(error switch
            {
                ErrorSharingViolation => WorkerDiagnosticSlotFailure.Busy,
                ErrorAccessDenied => WorkerDiagnosticSlotFailure.Unsafe,
                _ => WorkerDiagnosticSlotFailure.Unavailable,
            }, new Win32Exception(error));
        }

        try
        {
            return VerifyWorkerFile(handle, path, bufferSize: 1, requireDacl: true, installedSid);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            // A handle whose type, identity or ACL cannot be verified must never be written.
            throw new WorkerDiagnosticSlotException(WorkerDiagnosticSlotFailure.Unsafe, error);
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileStream VerifyWorkerFile(
        SafeFileHandle handle, string path, int bufferSize, bool requireDacl = false, string? installedSid = null)
    {
        try
        {
            if (installedSid is not null)
            {
                VerifyInstalledFile(handle, path, installedSid);
                return new(handle, FileAccess.ReadWrite, bufferSize);
            }

            _ = GetIdentity(handle, isDirectory: false);
            RequireCanonicalPath(handle, path);
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier owner = identity.User
                ?? throw new UnauthorizedAccessException("The current Windows owner SID could not be determined.");
            FileStream stream = new(handle, FileAccess.ReadWrite, bufferSize);
            try
            {
                FileSecurity security = stream.GetAccessControl();
                if (requireDacl && new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is null)
                {
                    throw new UnauthorizedAccessException("The diagnostic slot must have a restricted DACL.");
                }

                VerifyRestrictedAccess(security, owner, identity.Owner);
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static string GetCanonicalVolumePath(SafeFileHandle handle)
    {
        const uint volumeNameGuid = 1;
        const string prefix = @"\\?\Volume";
        char[] buffer = new char[32768];
        uint length = GetFinalPathNameByHandle(handle, buffer, buffer.Length, volumeNameGuid);
        if (length == 0)
        {
            throw new IOException("The storage path could not be resolved on a local volume.",
                new Win32Exception(Marshal.GetLastWin32Error()));
        }

        int volumeEnd = prefix.Length + 38;
        if (length <= volumeEnd + 1 || length >= buffer.Length
            || !buffer.AsSpan(0, prefix.Length).Equals(prefix, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(buffer.AsSpan(prefix.Length, 38), "B", out _) || buffer[volumeEnd] != '\\')
        {
            throw new IOException("The storage path does not identify a directory or file on a local volume.");
        }

        return new string(buffer, 0, (int)length).TrimEnd('\\');
    }

    public void PinDatabaseFile()
    {
        if (!OperatingSystem.IsWindows())
        {
            ValidateDatabaseObject(_databasePath);
            return;
        }

        if (_installedSid is { } installedSid)
        {
            if (!PinInstalledDatabaseIfPresent(installedSid))
            {
                throw new IOException("The opened database could not be verified.");
            }

            return;
        }

        ValidateDatabaseObject(_databasePath);
        SafeFileHandle handle = OpenHandle(_databasePath, isDirectory: false);
        try
        {
            FileIdentity identity = GetIdentity(handle, isDirectory: false);
            if (_databaseIdentity is FileIdentity expected && identity != expected)
            {
                throw new IOException("The SQLite database file changed while the factory was being created.");
            }

            _databaseIdentity = identity;
            _databaseHandle?.Dispose();
            _databaseHandle = handle;
            handle = null!;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private void OpenAndPinDirectoryChain(CancellationToken cancellationToken)
    {
        string? pathRoot = Path.GetPathRoot(_directoryPath);
        if (pathRoot is null)
        {
            throw new ArgumentException("The data directory must be fully qualified.", nameof(_directoryPath));
        }

        string currentPath = pathRoot;
        AddDirectoryHandle(currentPath);
        foreach (string component in _directoryPath[pathRoot.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            currentPath = Path.Combine(currentPath, component);
            AddDirectoryHandle(currentPath);
        }
    }

    private void AddDirectoryHandle(string path)
    {
        SafeFileHandle handle = OpenDirectory(path);
        try
        {
            FileIdentity identity = GetIdentity(handle, isDirectory: true, installed: _installedSid is not null);
            _directoryHandles.Add(handle);
            _directoryIdentities.Add(identity);
            handle = null!;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private void ValidateDirectoryChain(CancellationToken cancellationToken)
    {
        string? pathRoot = Path.GetPathRoot(_directoryPath);
        if (pathRoot is null)
        {
            throw new IOException("The SQLite data directory is no longer available.");
        }

        int index = 0;
        string currentPath = pathRoot;
        ValidateDirectoryHandle(currentPath, index++);
        foreach (string component in _directoryPath[pathRoot.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            currentPath = Path.Combine(currentPath, component);
            ValidateDirectoryHandle(currentPath, index++);
        }
    }

    private void ValidateDirectoryHandle(string path, int index)
    {
        using SafeFileHandle handle = OpenDirectory(path);
        if (index >= _directoryIdentities.Count
            || GetIdentity(handle, isDirectory: true, installed: _installedSid is not null) != _directoryIdentities[index])
        {
            throw new IOException("The SQLite data directory identity changed after factory creation.");
        }
    }

    private SafeFileHandle OpenDirectory(string path)
    {
        return _installedSid is null
            ? OpenHandle(path, isDirectory: true)
            : OpenHandle(path, isDirectory: true, FileReadAttributes | FileTraverse
                | (path == _directoryPath ? ReadControl | FileAddFile | FileDeleteChild : 0), installed: true);
    }

    [SupportedOSPlatform("windows")]
    private void VerifyDataDirectoryAccess()
    {
        if (_installedSid is { } owner)
        {
            VerifyInstalledAccess(ReadSecurityDescriptor(_directoryHandles[^1]), owner, isDirectory: true);
        }
        else
        {
            VerifyRestrictedAccess(_directoryPath, isDirectory: true);
        }
    }

    [SupportedOSPlatform("windows")]
    internal void ValidateInstalledDiagnosticSlots(CancellationToken cancellationToken)
    {
        if (_installedSid is { } owner)
        {
            string volume = GetCanonicalVolumePath();
            for (int slot = 0; slot < WorkerStorageOwner.DiagnosticSlotCount; slot++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = DiagnosticSlotPath(volume, slot);
                using SafeFileHandle? handle = OpenInstalledFileIfPresent(path);
                if (handle is not null)
                {
                    VerifyInstalledFile(handle, path, owner);
                }
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private void ValidateInstalledDatabaseObjects(string owner, CancellationToken cancellationToken)
    {
        bool haveDatabase = PinInstalledDatabaseIfPresent(owner);
        string volume = GetCanonicalVolumePath();
        foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = volume + @"\index.db" + suffix;
            using SafeFileHandle? handle = OpenInstalledFileIfPresent(path);
            if (handle is null)
            {
                continue;
            }

            VerifyInstalledFile(handle, path, owner);
            if (!haveDatabase)
            {
                throw new InstalledStorageGuardException(WorkerStorageFailure.SchemaIncompatible);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private bool PinInstalledDatabaseIfPresent(string owner)
    {
        string path = GetCanonicalVolumePath() + @"\index.db";
        SafeFileHandle? handle = OpenInstalledFileIfPresent(path);
        try
        {
            if (handle is null)
            {
                if (_databaseIdentity is not null)
                {
                    throw new IOException("The SQLite database file disappeared while in use.");
                }

                return false;
            }

            FileIdentity identity = VerifyInstalledFile(handle, path, owner);
            if (_databaseIdentity is not { } expected)
            {
                _databaseIdentity = identity;
                _databaseHandle = handle;
                handle = null;
            }
            else if (expected != identity)
            {
                throw new IOException("The SQLite database file identity changed while in use.");
            }

            return true;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private static string DiagnosticSlotPath(string volume, int slot) =>
        FormattableString.Invariant($@"{volume}\worker-diagnostics-{slot}.jsonl");

    private static uint NoRecall(string? installedSid) => installedSid is null ? 0 : FileFlagOpenNoRecall;

    private static SafeFileHandle? OpenInstalledFileIfPresent(string path)
    {
        try
        {
            return OpenHandle(path, isDirectory: false, GenericReadWrite, installed: true);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileIdentity VerifyInstalledFile(SafeFileHandle handle, string path, string owner)
    {
        FileIdentity identity = GetIdentity(handle, isDirectory: false, installed: true);
        RequireCanonicalPath(handle, path);
        VerifyInstalledAccess(ReadSecurityDescriptor(handle), owner, isDirectory: false);
        return identity;
    }

    private static void RequireCanonicalPath(SafeFileHandle handle, string path)
    {
        if (!string.Equals(path, GetCanonicalVolumePath(handle), StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("The storage file does not match the verified directory.");
        }
    }

    private void ValidateDatabaseObjects()
    {
        ValidateDatabaseObject(_databasePath);
        if (OperatingSystem.IsWindows() && _databaseIdentity is FileIdentity expected)
        {
            using SafeFileHandle handle = OpenHandle(_databasePath, isDirectory: false);
            if (GetIdentity(handle, isDirectory: false) != expected)
            {
                throw new IOException("The SQLite database file identity changed after factory creation.");
            }
        }

        ValidateDatabaseObject($"{_databasePath}-wal");
        ValidateDatabaseObject($"{_databasePath}-shm");
        ValidateDatabaseObject($"{_databasePath}-journal");
    }

    private static void ValidateDatabaseObject(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("SQLite database files must not be reparse points.");
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                throw new IOException("SQLite database and sidecar paths must be files, not directories.");
            }

            if (OperatingSystem.IsWindows())
            {
                VerifyRestrictedAccess(path, isDirectory: false);
                using SafeFileHandle handle = OpenHandle(path, isDirectory: false);
                _ = GetIdentity(handle, isDirectory: false);
            }
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private static void VerifyRestrictedAccess(string path, bool isDirectory)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier owner = identity.User
            ?? throw new UnauthorizedAccessException("The current Windows owner SID could not be determined.");
        FileSystemSecurity security = isDirectory
            ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
            : new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        VerifyRestrictedAccess(security, owner, identity.Owner);
    }

    [SupportedOSPlatform("windows")]
    internal static void VerifyRestrictedAccess(
        FileSystemSecurity security,
        SecurityIdentifier owner,
        SecurityIdentifier? tokenOwner)
    {
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier actualOwner
            || (!actualOwner.Equals(owner) && (tokenOwner is null || !actualOwner.Equals(tokenOwner))))
        {
            throw new UnauthorizedAccessException("SQLite storage must be owned by the current Windows account.");
        }

        SecurityIdentifier system = new(WellKnownSidType.LocalSystemSid, null);
        SecurityIdentifier administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
        AuthorizationRuleCollection rules = security.GetAccessRules(
            includeExplicit: true,
            includeInherited: true,
            targetType: typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType == AccessControlType.Allow
                && rule.IdentityReference is SecurityIdentifier sid
                && !sid.Equals(owner)
                && !sid.Equals(system)
                && !sid.Equals(administrators))
            {
                throw new UnauthorizedAccessException(
                    "SQLite storage must not grant access to accounts other than its owner, SYSTEM, or Administrators.");
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static RawSecurityDescriptor ReadSecurityDescriptor(SafeFileHandle handle)
    {
        const uint fileObject = 1, ownerAndDacl = 5;
        uint error = GetSecurityInfo(handle, fileObject, ownerAndDacl, out _, 0, out _, 0, out nint descriptor);
        try
        {
            if (error != 0 || descriptor == 0)
            {
                throw new InstalledStorageGuardException(WorkerStorageFailure.UnsafeAcl,
                    error == 0 ? null : new Win32Exception((int)error));
            }

            uint size = GetSecurityDescriptorLength(descriptor);
            if (size is < 20 or > 1024 * 1024)
            {
                throw new InstalledStorageGuardException(WorkerStorageFailure.UnsafeAcl);
            }

            byte[] binary = new byte[size];
            Marshal.Copy(descriptor, binary, 0, binary.Length);
            return new RawSecurityDescriptor(binary, 0);
        }
        catch (ArgumentException errorReadingDescriptor)
        {
            throw new InstalledStorageGuardException(WorkerStorageFailure.UnsafeAcl, errorReadingDescriptor);
        }
        finally
        {
            if (descriptor != 0)
            {
                _ = LocalFree(descriptor);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    internal static void VerifyInstalledAccess(RawSecurityDescriptor security, string owner, bool isDirectory)
    {
        if (security.Owner?.Value != owner || security.DiscretionaryAcl is not { } rules)
        {
            throw new InstalledStorageGuardException(WorkerStorageFailure.UnsafeAcl);
        }

        const int requiredRights = (int)(FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Synchronize);
        int inheritedOwnerRights = 0;
        foreach (GenericAce entry in rules)
        {
            if (entry is not CommonAce { IsCallback: false } rule
                || rule.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
            {
                throw new InstalledStorageGuardException(WorkerStorageFailure.UnsafeAcl);
            }

            if (rule.AceQualifier == AceQualifier.AccessAllowed)
            {
                string sid = rule.SecurityIdentifier.Value;
                if (sid != owner && sid is not ("S-1-5-18" or "S-1-5-32-544"))
                {
                    throw new InstalledStorageGuardException(WorkerStorageFailure.UnsafeAcl);
                }

                if (isDirectory && sid == owner && (rule.AceFlags & AceFlags.ObjectInherit) != 0)
                {
                    inheritedOwnerRights |= ExpandGenericFileRights(rule.AccessMask);
                }
            }
            else if (isDirectory && (rule.AceFlags & AceFlags.ObjectInherit) != 0
                && (ExpandGenericFileRights(rule.AccessMask) & requiredRights) != 0)
            {
                // An inherited deny could prevent use of SQLite's next reserved file.
                throw new InstalledStorageGuardException(WorkerStorageFailure.UnsafeAcl);
            }
        }

        if (isDirectory && (inheritedOwnerRights & requiredRights) != requiredRights)
        {
            throw new InstalledStorageGuardException(WorkerStorageFailure.UnsafeAcl);
        }
    }

    [SupportedOSPlatform("windows")]
    private static int ExpandGenericFileRights(int mask)
    {
        const int genericAll = 0x10000000, genericWrite = 0x40000000, genericRead = unchecked((int)0x80000000);
        if ((mask & genericAll) != 0)
        {
            return (int)FileSystemRights.FullControl;
        }

        if ((mask & genericRead) != 0)
        {
            mask |= (int)(FileSystemRights.Read | FileSystemRights.Synchronize);
        }

        if ((mask & genericWrite) != 0)
        {
            mask |= (int)(FileSystemRights.Write | FileSystemRights.ReadPermissions | FileSystemRights.Synchronize);
        }

        return mask;
    }

    internal static SafeFileHandle OpenHandle(string path, bool isDirectory) =>
        OpenHandle(path, isDirectory, FileReadAttributes | (isDirectory ? 0 : FileReadData), installed: false);

    private static SafeFileHandle OpenHandle(string path, bool isDirectory, uint access, bool installed)
    {
        uint flags = FileFlagOpenReparsePoint | (isDirectory ? FileFlagBackupSemantics : 0)
            | (installed ? FileFlagOpenNoRecall : 0);
        SafeFileHandle handle = CreateFile(
            path,
            access,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            flags,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            Win32Exception nativeError = new(error);
            if (error == ErrorFileNotFound)
            {
                throw new FileNotFoundException("The SQLite storage file could not be opened safely.", path, nativeError);
            }

            if (error == ErrorPathNotFound)
            {
                throw new DirectoryNotFoundException("The SQLite storage path could not be opened safely.", nativeError);
            }

            if (installed && IsAccessDenied(error))
            {
                throw new InstalledStorageGuardException(WorkerStorageFailure.AccessDenied, nativeError);
            }

            throw new IOException(
                "The SQLite storage path could not be opened safely.",
                nativeError);
        }

        return handle;
    }

    private static bool IsAccessDenied(int error) => error is ErrorAccessDenied or ErrorWriteProtect or ErrorPrivilegeNotHeld;

    private static FileIdentity GetIdentity(SafeFileHandle handle, bool isDirectory, bool installed = false)
    {
        if (!GetFileInformationByHandle(handle, out ByHandleFileInformation information))
        {
            throw new IOException(
                "The SQLite storage path identity could not be verified.",
                new Win32Exception(Marshal.GetLastWin32Error()));
        }

        bool isReparsePoint = (information.FileAttributes & FileAttributeReparsePoint) != 0;
        bool isDirectoryAttribute = (information.FileAttributes & FileAttributeDirectory) != 0;
        if (isReparsePoint
            || (installed && (information.FileAttributes & FileAttributesOfflineOrRecall) != 0)
            || isDirectoryAttribute != isDirectory
            || (!isDirectory && information.NumberOfLinks != 1))
        {
            throw new IOException(
                "The SQLite storage path contains an unexpected file type, reparse point, or hard link.");
        }

        return new FileIdentity(
            information.VolumeSerialNumber,
            information.FileIndexHigh,
            information.FileIndexLow);
    }

    public void Dispose()
    {
        _databaseHandle?.Dispose();
        _databaseHandle = null;
        foreach (SafeFileHandle handle in _directoryHandles)
        {
            handle.Dispose();
        }

        _directoryHandles.Clear();
        _directoryIdentities.Clear();
    }

    private readonly record struct FileIdentity(uint VolumeSerialNumber, uint FileIndexHigh, uint FileIndexLow);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out ByHandleFileInformation information);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true,
        EntryPoint = "GetFinalPathNameByHandleW")]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, [Out] char[] path, int length, uint flags);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(
        SafeFileHandle handle, uint objectType, uint securityInfo, out nint owner, nint group, out nint dacl, nint sacl,
        out nint descriptor);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityDescriptorLength(nint descriptor);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
