using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LocalFileIntelligence.Core.Configuration;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Enrollment;

[SupportedOSPlatform("windows")]
internal static class RootDirectoryHandles
{
    private const uint DriveFixed = 3;
    private const uint FileNonDirectoryFile = 0x40, FileOpenReparsePoint = 0x200000, FileOpenNoRecall = 0x400000;
    private const uint CompleteIfOplocked = 0x100;
    private const uint ReadAttributes = 0x80, Traverse = 0x20, ListDirectory = 0x1, ReadData = 0x1;
    private const uint Synchronize = 0x100000, SynchronousIoNonAlert = 0x20;
    private const uint ObjectCaseInsensitive = 0x40;
    private const int FileBasicInfo = 0, FileStandardInfo = 1, FileAttributeTagInfo = 9, FileIdInfo = 18, FileCaseSensitiveInfo = 23;
    private const FileAttributes OfflineOrRecall = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    internal static string GetFixedVolume(string driveRoot)
    {
        char[] buffer = new char[50];
        uint driveType = GetDriveTypeW(driveRoot);
        if (driveType != DriveFixed)
        {
            throw new DirectoryVerificationException(
                driveType <= 1 ? DirectoryVerificationIssue.Unavailable : DirectoryVerificationIssue.UnsupportedVolume,
                "Select a directory on a local fixed volume.");
        }

        if (!GetVolumeNameForVolumeMountPointW(driveRoot, buffer, buffer.Length))
        {
            throw new DirectoryNativeException(Marshal.GetLastPInvokeError());
        }

        const string prefix = @"\\?\Volume";
        int length = Array.IndexOf(buffer, '\0');
        if (length != prefix.Length + 38 + 1
            || !buffer.AsSpan(0, prefix.Length).Equals(prefix, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(buffer.AsSpan(prefix.Length, 38), "B", out _)
            || buffer[length - 1] != '\\')
        {
            throw new DirectoryVerificationException(DirectoryVerificationIssue.Malformed,
                "The drive does not identify a local fixed volume.");
        }

        string volume = new(buffer, 0, length);
        if (GetDriveTypeW(volume) != DriveFixed)
        {
            throw new DirectoryVerificationException(DirectoryVerificationIssue.Unavailable,
                "The drive does not identify a local fixed volume.");
        }

        return volume;
    }

    internal static SafeFileHandle OpenDirectory(string name, SafeFileHandle? parent, bool list, bool forScan)
    {
        FileShare share = forScan ? FileShare.Read | FileShare.Write : FileShare.Read;
        // FILE_DIRECTORY_FILE cannot be combined with FILE_OPEN_NO_RECALL. Verify the opened type before listing.
        const uint options = SynchronousIoNonAlert | FileOpenReparsePoint | FileOpenNoRecall;
        return OpenHandle(name, parent, Synchronize | ReadAttributes | Traverse | (list ? ListDirectory : 0),
            share, options, requireSuccess: forScan);
    }

    internal static SafeFileHandle OpenDirectoryForWatch(string name, SafeFileHandle parent) =>
        OpenHandle(name, parent, ReadAttributes | ListDirectory, FileShare.Read | FileShare.Write | FileShare.Delete,
            FileOpenReparsePoint | FileOpenNoRecall, requireSuccess: true);

    internal static SafeFileHandle OpenFileForMetadata(SafeFileHandle parent, string leaf) =>
        OpenHandle(leaf, parent, Synchronize | ReadAttributes, FileShare.Read | FileShare.Write | FileShare.Delete,
            FileNonDirectoryFile | SynchronousIoNonAlert | FileOpenReparsePoint | FileOpenNoRecall, requireSuccess: true);

    internal static SafeFileHandle OpenFileForContentProbe(SafeFileHandle parent, string leaf) =>
        OpenHandle(leaf, parent, Synchronize | ReadAttributes | ReadData, FileShare.Read | FileShare.Write | FileShare.Delete,
            FileNonDirectoryFile | SynchronousIoNonAlert | FileOpenReparsePoint | FileOpenNoRecall | CompleteIfOplocked,
            requireSuccess: true);

    internal static SafeFileHandle OpenFileForHash(SafeFileHandle parent, string leaf)
    {
        bool pinned = false;
        try
        {
            parent.DangerousAddRef(ref pinned);
            return OpenHandle(leaf, parent, Synchronize | ReadAttributes | ReadData, FileShare.Read,
                FileNonDirectoryFile | FileOpenReparsePoint | FileOpenNoRecall | CompleteIfOplocked, requireSuccess: true);
        }
        finally
        {
            if (pinned)
            {
                parent.DangerousRelease();
            }
        }
    }

    private static unsafe SafeFileHandle OpenHandle(
        string name, SafeFileHandle? parent, uint access, FileShare share, uint options, bool requireSuccess)
    {
        fixed (char* buffer = name)
        {
            ushort bytes = checked((ushort)(name.Length * sizeof(char)));
            UnicodeString nativeName = new() { Length = bytes, MaximumLength = bytes, Buffer = buffer };
            ObjectAttributes attributes = new()
            {
                Length = sizeof(ObjectAttributes),
                RootDirectory = parent?.DangerousGetHandle() ?? 0,
                ObjectName = &nativeName,
                Attributes = ObjectCaseInsensitive,
            };
            int status = NtOpenFile(out SafeFileHandle handle, access, ref attributes, out _, share, options);
            GC.KeepAlive(parent);
            if (status < 0 || (requireSuccess && status != 0))
            {
                handle.Dispose();
                throw new DirectoryNativeException(status, isNtStatus: true);
            }

            if (handle.IsInvalid)
            {
                handle.Dispose();
                throw new DirectoryVerificationException(DirectoryVerificationIssue.Malformed,
                    "The opened filesystem object has no valid handle.");
            }

            return handle;
        }
    }

    internal static void RequireNtfs(SafeFileHandle root)
    {
        char[] name = new char[32];
        if (!GetVolumeInformationByHandleW(root, 0, 0, out _, out _, out _, name, name.Length))
        {
            throw new DirectoryNativeException(Marshal.GetLastPInvokeError());
        }

        int length = Array.IndexOf(name, '\0');
        if (length < 0 || !name.AsSpan(0, length).Equals("NTFS", StringComparison.OrdinalIgnoreCase))
        {
            throw new DirectoryVerificationException(DirectoryVerificationIssue.UnsupportedVolume,
                "Root enrollment supports NTFS directories only.");
        }
    }

    internal static void CheckDirectory(SafeFileHandle handle)
    {
        const string message = "Root enrollment requires online, case-insensitive directories without reparse points.";
        FileAttributes attributes = GetAttributes(handle);
        if (IsOffline(attributes))
        {
            throw new DirectoryVerificationException(DirectoryVerificationIssue.OfflinePlaceholder, message);
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            throw new DirectoryVerificationException(DirectoryVerificationIssue.NotDirectory, message);
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0 || IsCaseSensitive(handle))
        {
            throw new DirectoryVerificationException(DirectoryVerificationIssue.Unsafe, message);
        }
    }

    internal static bool IsOffline(FileAttributes attributes) => (attributes & OfflineOrRecall) != 0;

    internal static FileAttributes GetAttributes(SafeFileHandle handle) =>
        ReadInfo<AttributeTag>(handle, FileAttributeTagInfo).Attributes;

    internal static BasicInfo GetBasicInfo(SafeFileHandle handle) => ReadInfo<BasicInfo>(handle, FileBasicInfo);

    internal static StandardInfo GetStandardInfo(SafeFileHandle handle) => ReadInfo<StandardInfo>(handle, FileStandardInfo);

    internal static bool IsCaseSensitive(SafeFileHandle handle) => ReadInfo<uint>(handle, FileCaseSensitiveInfo) != 0;

    internal static string GetDrivePath(SafeFileHandle handle)
    {
        char[] buffer = new char[32768];
        uint length = GetFinalPathNameByHandleW(handle, buffer, buffer.Length, 0);
        if (length == 0)
        {
            throw new DirectoryNativeException(Marshal.GetLastPInvokeError());
        }

        if (length >= buffer.Length || !buffer.AsSpan(0, (int)length).StartsWith(@"\\?\"))
        {
            throw new DirectoryVerificationException(DirectoryVerificationIssue.Unsafe,
                "The opened directory has no supported canonical path.");
        }

        return SelectedFolderPath.Normalize(new string(buffer, 4, (int)length - 4));
    }

    internal static FileIdentity GetIdentity(SafeFileHandle handle) => ReadInfo<FileIdentity>(handle, FileIdInfo);

    internal static string FormatFileId(Guid id) => id.ToString("N");

    private static unsafe T ReadInfo<T>(SafeFileHandle handle, int infoClass) where T : unmanaged
    {
        T info;
        if (!GetFileInformationByHandleEx(handle, infoClass, &info, sizeof(T)))
        {
            throw new DirectoryNativeException(Marshal.GetLastPInvokeError());
        }

        return info;
    }

    internal static int ToWin32Error(int status) => RtlNtStatusToDosError(status);

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct UnicodeString
    {
        public ushort Length, MaximumLength;
        public char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ObjectAttributes
    {
        public int Length;
        public nint RootDirectory;
        public UnicodeString* ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IoStatusBlock { public nint Status; public nuint Information; }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { public FileAttributes Attributes; public uint ReparseTag; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public FileAttributes Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileIdentity { public ulong VolumeSerial; public Guid Id; }

    [DllImport("ntdll.dll")]
    private static extern int NtOpenFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock result, FileShare share, uint options);

    [DllImport("ntdll.dll")]
    private static extern int RtlNtStatusToDosError(int status);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string path, [Out] char[] volume, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, nint volumeName, int nameLength,
        out uint serial, out uint componentLength, out uint flags, [Out] char[] fileSystem, int fsLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, int length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, void* data, int length);
}

internal sealed class DirectoryNativeException(int code, bool isNtStatus = false)
    : IOException("A native directory operation failed.")
{
    internal int Code { get; } = code;
    internal bool IsNtStatus { get; } = isNtStatus;
}

internal enum DirectoryVerificationIssue
{
    Unavailable,
    OfflinePlaceholder,
    UnsupportedVolume,
    Unsafe,
    NotDirectory,
    Replaced,
    Malformed,
}

internal sealed class DirectoryVerificationException(DirectoryVerificationIssue issue, string message) : IOException(message)
{
    internal DirectoryVerificationIssue Issue { get; } = issue;
}
