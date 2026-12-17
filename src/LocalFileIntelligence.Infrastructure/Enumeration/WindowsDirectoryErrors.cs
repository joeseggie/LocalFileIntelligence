using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Infrastructure.Enrollment;

namespace LocalFileIntelligence.Infrastructure.Enumeration;

internal static class WindowsDirectoryErrors
{
    internal static bool IsVerificationFailure(Exception error) =>
        error is DirectoryNativeException or DirectoryVerificationException or UnauthorizedAccessException or FormatException;

    internal static bool IsExactOpenMiss(DirectoryNativeException error) => error.IsNtStatus
        && unchecked((NtStatus)error.Code) is NtStatus.NoSuchFile or NtStatus.ObjectNameNotFound;

    internal static bool IsUnsupportedSelection(DirectoryNativeException error, bool enrolling) => Classify(error) switch
    {
        ErrorKind.Offline or ErrorKind.Unsupported => true,
        ErrorKind.NotDirectory => enrolling,
        _ => false,
    };

    internal static RootEnumerationFailure ForRoot(Exception error) => error switch
    {
        DirectoryNativeException native => Classify(native) switch
        {
            ErrorKind.AccessDenied => RootEnumerationFailure.RootAccessDenied,
            ErrorKind.Missing => RootEnumerationFailure.RootMissing,
            ErrorKind.NotDirectory => RootEnumerationFailure.RootReplaced,
            ErrorKind.Offline or ErrorKind.Device => RootEnumerationFailure.VolumeUnavailable,
            ErrorKind.Unsupported => RootEnumerationFailure.UnsupportedFileSystem,
            _ => RootEnumerationFailure.NativeIoFailed,
        },
        DirectoryVerificationException verification => verification.Issue switch
        {
            DirectoryVerificationIssue.Unavailable or DirectoryVerificationIssue.OfflinePlaceholder => RootEnumerationFailure.VolumeUnavailable,
            DirectoryVerificationIssue.UnsupportedVolume => RootEnumerationFailure.UnsupportedFileSystem,
            DirectoryVerificationIssue.Replaced or DirectoryVerificationIssue.NotDirectory => RootEnumerationFailure.RootReplaced,
            DirectoryVerificationIssue.Malformed => RootEnumerationFailure.NativeProtocolError,
            _ => RootEnumerationFailure.RootUnsafe,
        },
        UnauthorizedAccessException => RootEnumerationFailure.RootAccessDenied,
        FormatException => RootEnumerationFailure.RootUnsafe,
        _ => throw new ArgumentException("The exception is not a directory verification failure.", nameof(error)),
    };

    internal static RootEnumerationGap? ForChild(DirectoryNativeException error) => ForChild(Classify(error));

    internal static PathJobOutcome ForPathRoot(Exception error) => ForRoot(error) switch
    {
        RootEnumerationFailure.RootMissing or RootEnumerationFailure.VolumeUnavailable => PathJobOutcome.RootUnavailable,
        RootEnumerationFailure.RootAccessDenied => PathJobOutcome.RootAccessDenied,
        _ => PathJobOutcome.RootUnverified,
    };

    internal static PathJobOutcome ForPath(Exception error) => error switch
    {
        DirectoryNativeException native => Classify(native) switch
        {
            ErrorKind.Missing or ErrorKind.NotDirectory or ErrorKind.IsDirectory => PathJobOutcome.RootRecheckRequired,
            ErrorKind.AccessDenied => PathJobOutcome.PathAccessDenied,
            ErrorKind.Offline => PathJobOutcome.PathUnsafe,
            ErrorKind.FileCorrupt => PathJobOutcome.PathInvalidMetadata,
            ErrorKind.SharingViolation => PathJobOutcome.PathBusy,
            ErrorKind.Device => PathJobOutcome.RootUnavailable,
            _ => PathJobOutcome.NativeIoFailed,
        },
        DirectoryVerificationException verification => verification.Issue switch
        {
            DirectoryVerificationIssue.Malformed => PathJobOutcome.NativeProtocolError,
            DirectoryVerificationIssue.Unavailable or DirectoryVerificationIssue.OfflinePlaceholder => PathJobOutcome.RootUnavailable,
            DirectoryVerificationIssue.Replaced or DirectoryVerificationIssue.NotDirectory => PathJobOutcome.RootRecheckRequired,
            _ => PathJobOutcome.PathUnsafe,
        },
        UnauthorizedAccessException => PathJobOutcome.PathAccessDenied,
        _ => throw new ArgumentException("The exception is not a path verification failure.", nameof(error)),
    };

    internal static RootEnumerationGap? ForFile(DirectoryNativeException error)
    {
        ErrorKind kind = Classify(error);
        return kind switch
        {
            ErrorKind.Missing => RootEnumerationGap.FileVanished,
            ErrorKind.IsDirectory => RootEnumerationGap.ChildReplaced,
            ErrorKind.FileCorrupt => RootEnumerationGap.InvalidMetadata,
            _ => ForChild(kind),
        };
    }

    [SupportedOSPlatform("windows")]
    internal static FileHashOutcome? ForHash(Exception error)
    {
        ErrorKind kind = error switch
        {
            DirectoryNativeException native => ClassifyHash(native),
            IOException or UnauthorizedAccessException when (error.HResult & 0xFFFF0000u) == 0x80070000u =>
                ClassifyHash((Win32Error)(error.HResult & 0xFFFF)),
            _ => ErrorKind.Other,
        };
        return kind switch
        {
            ErrorKind.SharingViolation => FileHashOutcome.Busy,
            ErrorKind.Missing or ErrorKind.IsDirectory or ErrorKind.NotDirectory => FileHashOutcome.Changed,
            ErrorKind.AccessDenied or ErrorKind.Offline or ErrorKind.FileCorrupt or ErrorKind.FileReadFailed =>
                FileHashOutcome.ReadFailed,
            ErrorKind.Device => FileHashOutcome.VolumeUnavailable,
            _ => null,
        };
    }

    private static RootEnumerationGap? ForChild(ErrorKind kind) => kind switch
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
            NtStatus.FileIsADirectory => ErrorKind.IsDirectory,
            NtStatus.FileCorrupt => ErrorKind.FileCorrupt,
            NtStatus.SharingViolation => ErrorKind.SharingViolation,
            NtStatus.FileIsOffline => ErrorKind.Offline,
            NtStatus.NoSuchDevice or NtStatus.NoMediaInDevice or NtStatus.DeviceNotConnected or NtStatus.DeviceNotReady
                or NtStatus.IoDeviceError or NtStatus.VolumeDismounted => ErrorKind.Device,
            NtStatus.InvalidInfoClass or NtStatus.NotSupported => ErrorKind.Unsupported,
            _ => ErrorKind.Other,
        }
        : Classify((Win32Error)error.Code);

    private static ErrorKind Classify(Win32Error error) => error switch
    {
        Win32Error.AccessDenied => ErrorKind.AccessDenied,
        Win32Error.FileNotFound or Win32Error.PathNotFound or Win32Error.DeletePending => ErrorKind.Missing,
        Win32Error.Directory => ErrorKind.NotDirectory,
        Win32Error.FileCorrupt => ErrorKind.FileCorrupt,
        Win32Error.SharingViolation => ErrorKind.SharingViolation,
        Win32Error.FileOffline => ErrorKind.Offline,
        Win32Error.InvalidDrive or Win32Error.NotReady or Win32Error.NoMediaInDrive or Win32Error.IoDevice
            or Win32Error.DeviceNotConnected => ErrorKind.Device,
        Win32Error.NotSupported => ErrorKind.Unsupported,
        _ => ErrorKind.Other,
    };

    [SupportedOSPlatform("windows")]
    private static ErrorKind ClassifyHash(DirectoryNativeException error)
    {
        if (!error.IsNtStatus)
        {
            return ClassifyHash((Win32Error)error.Code);
        }

        ErrorKind kind = Classify(error);
        return unchecked((NtStatus)error.Code) switch
        {
            NtStatus.OplockBreakInProgress or NtStatus.FileLockConflict or NtStatus.LockNotGranted => ErrorKind.SharingViolation,
            NtStatus.CrcError or NtStatus.DeviceDataError or NtStatus.IoDeviceError => ErrorKind.FileReadFailed,
            NtStatus.FileInvalid or NtStatus.UnrecognizedVolume => ErrorKind.Device,
            _ when kind == ErrorKind.Other && IsHashFilterRejection((Win32Error)RootDirectoryHandles.ToWin32Error(error.Code)) =>
                ErrorKind.FileReadFailed,
            _ => kind,
        };
    }

    private static ErrorKind ClassifyHash(Win32Error error) => error switch
    {
        Win32Error.LockViolation or Win32Error.OplockBreakInProgress => ErrorKind.SharingViolation,
        Win32Error.FileInvalid or Win32Error.UnrecognizedVolume => ErrorKind.Device,
        Win32Error.Crc or Win32Error.IoDevice => ErrorKind.FileReadFailed,
        _ when IsHashFilterRejection(error) => ErrorKind.FileReadFailed,
        _ => Classify(error),
    };

    private static bool IsHashFilterRejection(Win32Error error) =>
        error is Win32Error.VirusInfected or Win32Error.VirusDeleted
            or Win32Error.CloudFileSyncRootMetadataCorrupt or Win32Error.CloudFileProviderNotRunning
            or Win32Error.CloudFileMetadataCorrupt or Win32Error.CloudFileMetadataTooLarge
            or Win32Error.CloudFilePropertyBlobTooLarge or Win32Error.CloudFilePropertyBlobChecksumMismatch
            or Win32Error.CloudFileTooManyPropertyBlobs or Win32Error.CloudFilePropertyVersionNotSupported
            or Win32Error.NotACloudFile or Win32Error.CloudFileNotInSync or Win32Error.CloudFileAlreadyConnected
            or Win32Error.CloudFileNotSupported or Win32Error.CloudFileInvalidRequest or Win32Error.CloudFileReadOnlyVolume
            or Win32Error.CloudFileConnectedProviderOnly or Win32Error.CloudFileValidationFailed
            or Win32Error.CloudFileAuthenticationFailed or Win32Error.CloudFileInsufficientResources
            or Win32Error.CloudFileNetworkUnavailable or Win32Error.CloudFileUnsuccessful or Win32Error.CloudFileNotUnderSyncRoot
            or Win32Error.CloudFileInUse or Win32Error.CloudFilePinned or Win32Error.CloudFileRequestAborted
            or Win32Error.CloudFilePropertyCorrupt or Win32Error.CloudFileAccessDenied
            or Win32Error.CloudFileIncompatibleHardlinks or Win32Error.CloudFilePropertyLockConflict
            or Win32Error.CloudFileRequestCanceled or Win32Error.CloudFileProviderTerminated or Win32Error.CloudFileRequestTimeout
            or Win32Error.CloudFileDehydrationDisallowed or Win32Error.CloudFileUsMessageTimeout
            or Win32Error.CloudFileHydrationNotAvailable;

    private enum ErrorKind
    {
        Other, AccessDenied, Missing, NotDirectory, IsDirectory, FileCorrupt, SharingViolation, Offline, Device, Unsupported,
        FileReadFailed,
    }

    private enum NtStatus : uint
    {
        OplockBreakInProgress = 0x00000108,
        InvalidInfoClass = 0xC0000003,
        NoSuchDevice = 0xC000000E,
        NoSuchFile = 0xC000000F,
        NoMediaInDevice = 0xC0000013,
        AccessDenied = 0xC0000022,
        ObjectNameNotFound = 0xC0000034,
        ObjectPathNotFound = 0xC000003A,
        CrcError = 0xC000003F,
        SharingViolation = 0xC0000043,
        FileLockConflict = 0xC0000054,
        LockNotGranted = 0xC0000055,
        DeletePending = 0xC0000056,
        FileInvalid = 0xC0000098,
        DeviceDataError = 0xC000009C,
        DeviceNotConnected = 0xC000009D,
        DeviceNotReady = 0xC00000A3,
        FileIsADirectory = 0xC00000BA,
        NotSupported = 0xC00000BB,
        FileCorrupt = 0xC0000102,
        NotADirectory = 0xC0000103,
        UnrecognizedVolume = 0xC000014F,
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
        Crc = 23,
        SharingViolation = 32,
        LockViolation = 33,
        NotSupported = 50,
        VirusInfected = 225,
        VirusDeleted = 226,
        Directory = 267,
        DeletePending = 303,
        CloudFileSyncRootMetadataCorrupt = 358,
        CloudFileProviderNotRunning = 362,
        CloudFileMetadataCorrupt = 363,
        CloudFileMetadataTooLarge = 364,
        CloudFilePropertyBlobTooLarge = 365,
        CloudFilePropertyBlobChecksumMismatch = 366,
        CloudFileTooManyPropertyBlobs = 374,
        CloudFilePropertyVersionNotSupported = 375,
        NotACloudFile = 376,
        CloudFileNotInSync = 377,
        CloudFileAlreadyConnected = 378,
        CloudFileNotSupported = 379,
        CloudFileInvalidRequest = 380,
        CloudFileReadOnlyVolume = 381,
        CloudFileConnectedProviderOnly = 382,
        CloudFileValidationFailed = 383,
        CloudFileAuthenticationFailed = 386,
        CloudFileInsufficientResources = 387,
        CloudFileNetworkUnavailable = 388,
        CloudFileUnsuccessful = 389,
        CloudFileNotUnderSyncRoot = 390,
        CloudFileInUse = 391,
        CloudFilePinned = 392,
        CloudFileRequestAborted = 393,
        CloudFilePropertyCorrupt = 394,
        CloudFileAccessDenied = 395,
        CloudFileIncompatibleHardlinks = 396,
        CloudFilePropertyLockConflict = 397,
        CloudFileRequestCanceled = 398,
        CloudFileProviderTerminated = 404,
        CloudFileRequestTimeout = 426,
        CloudFileDehydrationDisallowed = 434,
        CloudFileUsMessageTimeout = 475,
        CloudFileHydrationNotAvailable = 523,
        OplockBreakInProgress = 742,
        UnrecognizedVolume = 1005,
        FileInvalid = 1006,
        NoMediaInDrive = 1112,
        IoDevice = 1117,
        DeviceNotConnected = 1167,
        FileCorrupt = 1392,
        FileOffline = 4350,
    }
}
