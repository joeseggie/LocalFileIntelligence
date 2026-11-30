using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Infrastructure.Enrollment;

namespace LocalFileIntelligence.Infrastructure.Enumeration;

internal static class WindowsDirectoryErrors
{
    internal static bool IsVerificationFailure(Exception error) =>
        error is DirectoryNativeException or DirectoryVerificationException or UnauthorizedAccessException or FormatException;

    internal static RootEnumerationFailure ForRoot(Exception error) => error switch
    {
        DirectoryNativeException native => Classify(native) switch
        {
            ErrorKind.AccessDenied => RootEnumerationFailure.RootAccessDenied,
            ErrorKind.Missing => RootEnumerationFailure.RootNotFound,
            ErrorKind.NotDirectory => RootEnumerationFailure.RootReplaced,
            ErrorKind.Offline or ErrorKind.Device => RootEnumerationFailure.VolumeUnavailable,
            ErrorKind.Unsupported => RootEnumerationFailure.UnsupportedFileSystem,
            _ => RootEnumerationFailure.NativeIoFailed,
        },
        DirectoryVerificationException verification => verification.Issue switch
        {
            DirectoryVerificationIssue.Unavailable => RootEnumerationFailure.VolumeUnavailable,
            DirectoryVerificationIssue.UnsupportedVolume => RootEnumerationFailure.UnsupportedFileSystem,
            DirectoryVerificationIssue.Replaced => RootEnumerationFailure.RootReplaced,
            DirectoryVerificationIssue.Malformed => RootEnumerationFailure.NativeProtocolError,
            _ => RootEnumerationFailure.RootUnsafe,
        },
        UnauthorizedAccessException => RootEnumerationFailure.RootAccessDenied,
        FormatException => RootEnumerationFailure.RootUnsafe,
        _ => throw new ArgumentException("The exception is not a directory verification failure.", nameof(error)),
    };

    internal static RootEnumerationGap? ForChild(DirectoryNativeException error) => Classify(error) switch
    {
        ErrorKind.AccessDenied => RootEnumerationGap.ChildDenied,
        ErrorKind.Missing => RootEnumerationGap.DirectoryVanished,
        ErrorKind.NotDirectory => RootEnumerationGap.ChildReplaced,
        ErrorKind.SharingViolation => RootEnumerationGap.ChildBusy,
        ErrorKind.Offline => RootEnumerationGap.PlaceholderSkipped,
        _ => null,
    };

    private static ErrorKind Classify(DirectoryNativeException error) => error.IsNtStatus
        ? unchecked((NtStatus)error.Code) switch
        {
            NtStatus.AccessDenied => ErrorKind.AccessDenied,
            NtStatus.NoSuchFile or NtStatus.ObjectNameNotFound or NtStatus.ObjectPathNotFound or NtStatus.DeletePending
                => ErrorKind.Missing,
            NtStatus.NotADirectory => ErrorKind.NotDirectory,
            NtStatus.SharingViolation => ErrorKind.SharingViolation,
            NtStatus.FileIsOffline => ErrorKind.Offline,
            NtStatus.NoSuchDevice or NtStatus.NoMediaInDevice or NtStatus.DeviceNotConnected or NtStatus.DeviceNotReady
                or NtStatus.IoDeviceError or NtStatus.VolumeDismounted => ErrorKind.Device,
            NtStatus.InvalidInfoClass or NtStatus.NotSupported => ErrorKind.Unsupported,
            _ => ErrorKind.Other,
        }
        : (Win32Error)error.Code switch
        {
            Win32Error.AccessDenied => ErrorKind.AccessDenied,
            Win32Error.FileNotFound or Win32Error.PathNotFound or Win32Error.DeletePending => ErrorKind.Missing,
            Win32Error.Directory => ErrorKind.NotDirectory,
            Win32Error.SharingViolation => ErrorKind.SharingViolation,
            Win32Error.FileOffline => ErrorKind.Offline,
            Win32Error.InvalidDrive or Win32Error.NotReady or Win32Error.NoMediaInDrive or Win32Error.IoDevice
                or Win32Error.DeviceNotConnected => ErrorKind.Device,
            Win32Error.NotSupported => ErrorKind.Unsupported,
            _ => ErrorKind.Other,
        };

    private enum ErrorKind { Other, AccessDenied, Missing, NotDirectory, SharingViolation, Offline, Device, Unsupported }

    private enum NtStatus : uint
    {
        InvalidInfoClass = 0xC0000003,
        NoSuchDevice = 0xC000000E,
        NoSuchFile = 0xC000000F,
        NoMediaInDevice = 0xC0000013,
        AccessDenied = 0xC0000022,
        ObjectNameNotFound = 0xC0000034,
        ObjectPathNotFound = 0xC000003A,
        SharingViolation = 0xC0000043,
        DeletePending = 0xC0000056,
        DeviceNotConnected = 0xC000009D,
        DeviceNotReady = 0xC00000A3,
        NotSupported = 0xC00000BB,
        NotADirectory = 0xC0000103,
        IoDeviceError = 0xC0000185,
        FileIsOffline = 0xC0000267,
        VolumeDismounted = 0xC000026E,
    }

    private enum Win32Error
    {
        FileNotFound = 2,
        PathNotFound = 3,
        AccessDenied = 5,
        InvalidDrive = 15,
        NotReady = 21,
        SharingViolation = 32,
        NotSupported = 50,
        Directory = 267,
        DeletePending = 303,
        NoMediaInDrive = 1112,
        IoDevice = 1117,
        DeviceNotConnected = 1167,
        FileOffline = 4350,
    }
}
