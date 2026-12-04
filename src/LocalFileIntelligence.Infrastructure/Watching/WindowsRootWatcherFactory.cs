using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Infrastructure.Enumeration;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Watching;

[SupportedOSPlatform("windows")]
public sealed class WindowsRootWatcherFactory : IRootWatcherFactory
{
    private const int NotificationBufferSize = 64 * 1024;
    private readonly WatchIoHooks? _hooks;

    public WindowsRootWatcherFactory() { }

    internal WindowsRootWatcherFactory(WatchIoHooks hooks) => _hooks = hooks;

    public RootWatchFailure? Probe(IndexRoot root, CancellationToken cancellationToken)
    {
        try
        {
            using SafeFileHandle handle = WindowsRootDirectoryVerifier.OpenForWatch(root, out _, cancellationToken);
            return null;
        }
        catch (Exception error) when (IsVerificationFailure(error))
        {
            return DescribeVerificationFailure(error);
        }
    }

    public RootWatchArmResult Arm(
        IndexRoot root, Action<RootWatchNotification> report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        SafeFileHandle handle;
        ulong volumeSerial;
        try
        {
            handle = WindowsRootDirectoryVerifier.OpenForWatch(root, out volumeSerial, cancellationToken);
        }
        catch (Exception error) when (IsVerificationFailure(error))
        {
            return new RootWatchArmResult.Rejected(DescribeVerificationFailure(error));
        }

        ThreadPoolBoundHandle? bound = null;
        bool transferred = false;
        try
        {
            try
            {
                bound = ThreadPoolBoundHandle.BindHandle(handle);
            }
            catch (ArgumentException)
            {
                return new RootWatchArmResult.Rejected(new(RootWatchFailureReason.NativeFailure));
            }

            WatchSubscription subscription = new(handle, bound, volumeSerial, report, _hooks);
            cancellationToken.ThrowIfCancellationRequested();
            if (subscription.Start() is { } failure)
            {
                return new RootWatchArmResult.Rejected(failure);
            }

            transferred = true;
            return new RootWatchArmResult.Armed(subscription);
        }
        finally
        {
            if (!transferred)
            {
                bound?.Dispose();
                handle.Dispose();
            }
        }
    }

    private static bool IsVerificationFailure(Exception error) =>
        WindowsDirectoryErrors.IsVerificationFailure(error) || error is SecurityException;

    private static RootWatchFailure DescribeVerificationFailure(Exception error)
    {
        int? code = error is DirectoryNativeException native
            ? native.IsNtStatus ? RootDirectoryHandles.ToWin32Error(native.Code) : native.Code
            : null;
        if (code == 32)
        {
            return new(RootWatchFailureReason.SharingViolation, code);
        }

        RootWatchFailureReason reason = error is SecurityException ? RootWatchFailureReason.AccessDenied
            : WindowsDirectoryErrors.ForRoot(error) switch
            {
                RootEnumerationFailure.RootMissing => RootWatchFailureReason.Missing,
                RootEnumerationFailure.RootReplaced => RootWatchFailureReason.Replaced,
                RootEnumerationFailure.RootUnsafe or RootEnumerationFailure.UnsupportedFileSystem => RootWatchFailureReason.Unsafe,
                RootEnumerationFailure.RootAccessDenied => RootWatchFailureReason.AccessDenied,
                RootEnumerationFailure.VolumeUnavailable => RootWatchFailureReason.Unavailable,
                _ => RootWatchFailureReason.NativeFailure,
            };
        return new(reason, code);
    }

    private sealed class WatchSubscription(
        SafeFileHandle handle, ThreadPoolBoundHandle bound, ulong volumeSerial,
        Action<RootWatchNotification> report, WatchIoHooks? hooks) : IRootWatchSubscription
    {
        private readonly object _gate = new();
        private readonly byte[] _buffer = GC.AllocateArray<byte>(NotificationBufferSize, pinned: true);
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private unsafe NativeOverlapped* _operation;
        private bool _stopping;
        private Task? _dispose;

        public RootWatchFailure? CancellationFailure { get; private set; }

        internal RootWatchFailure? Start()
        {
            lock (_gate)
            {
                return Submit();
            }
        }

        public RootWatchFailure? Recheck(IndexRoot root, CancellationToken cancellationToken)
        {
            try
            {
                WindowsRootDirectoryVerifier.RecheckForWatch(root, handle, volumeSerial, cancellationToken);
                return null;
            }
            catch (Exception error) when (IsVerificationFailure(error))
            {
                return DescribeVerificationFailure(error);
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                if (_dispose is null)
                {
                    _stopping = true;
                    CancelPending();
                    _dispose = ReleaseAsync();
                }

                return new(_dispose);
            }
        }

        private async Task ReleaseAsync()
        {
            await _drained.Task.ConfigureAwait(false);
            lock (_gate)
            {
                bound.Dispose();
                handle.Dispose();
            }
        }

        private unsafe RootWatchFailure? Submit()
        {
            const int ioPending = 997;
            const uint filters = 0x1 | 0x2 | 0x4 | 0x8 | 0x10; // Names, attributes, size, last write.
            int? error = hooks?.RejectSubmission?.Invoke();
            _operation = bound.UnsafeAllocateNativeOverlapped(Completed, this, null);
            if (error is null)
            {
                fixed (byte* bytes = _buffer)
                {
                    if (ReadDirectoryChangesW(handle, bytes, (uint)_buffer.Length, true, filters, 0, _operation, 0))
                    {
                        return null;
                    }

                    error = Marshal.GetLastPInvokeError();
                }

                if (error == ioPending)
                {
                    return null;
                }
            }

            ReleaseOperation();
            return new(RootWatchFailureReason.NativeFailure, error);
        }

        private unsafe void CancelPending()
        {
            const int notFound = 1168;
            if (_operation is null)
            {
                _drained.TrySetResult();
            }
            else if (!CancelIoEx(handle, _operation))
            {
                int error = Marshal.GetLastPInvokeError();
                if (error != notFound)
                {
                    CancellationFailure = new(RootWatchFailureReason.CancellationFailed, error);
                }
            }
        }

        private static unsafe void Completed(uint error, uint bytes, NativeOverlapped* operation)
        {
            WatchSubscription subscription = (WatchSubscription?)ThreadPoolBoundHandle.GetNativeOverlappedState(operation)
                ?? throw new InvalidOperationException("The directory notification is missing its owner.");
            subscription.OnCompletion(error, bytes);
        }

        private void OnCompletion(uint error, uint bytes)
        {
            const uint notifyEnumDirectory = 1022;
            hooks?.BeforeCompletion?.Invoke();
            lock (_gate)
            {
                ReleaseOperation();
                if (_stopping)
                {
                    _drained.TrySetResult();
                    return;
                }

                if (error is not (0 or notifyEnumDirectory))
                {
                    report(RootWatchNotification.Failed(new(RootWatchFailureReason.NativeFailure, (int)error)));
                    return;
                }

                RootWatchNotification notification = error == notifyEnumDirectory
                    ? RootWatchNotification.Loss : ParseNotifications(_buffer, bytes);
                RootWatchFailure? rearmFailure = Submit();
                // Rearm before admission, but keep delivery ordered against the next completion.
                report(notification);
                if (rearmFailure is not null)
                {
                    report(RootWatchNotification.Failed(rearmFailure));
                }
            }
        }

        private unsafe void ReleaseOperation()
        {
            bound.FreeNativeOverlapped(_operation);
            _operation = null;
            hooks?.OperationReleased?.Invoke();
        }

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern unsafe bool ReadDirectoryChangesW(SafeFileHandle directory, byte* buffer, uint bufferSize,
            bool watchSubtree, uint filters, nint synchronousBytes, NativeOverlapped* operation, nint completionRoutine);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern unsafe bool CancelIoEx(SafeFileHandle handle, NativeOverlapped* operation);
    }

    internal static RootWatchNotification ParseNotifications(ReadOnlySpan<byte> buffer, uint bytesTransferred)
    {
        if (bytesTransferred == 0 || bytesTransferred > buffer.Length || bytesTransferred > NotificationBufferSize)
        {
            return RootWatchNotification.Loss;
        }

        const int headerSize = 12;
        ReadOnlySpan<byte> records = buffer[..(int)bytesTransferred];
        List<RootWatchRecord> changes = [];
        while (records.Length >= headerSize)
        {
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(records);
            uint action = BinaryPrimitives.ReadUInt32LittleEndian(records[4..]);
            uint nameLength = BinaryPrimitives.ReadUInt32LittleEndian(records[8..]);
            if (nameLength == 0 || (nameLength & 1) != 0 || nameLength > records.Length - headerSize)
            {
                return RootWatchNotification.Loss;
            }

            RootWatchAction? kind = action switch
            {
                1 => RootWatchAction.Created,
                2 => RootWatchAction.Deleted,
                3 => RootWatchAction.Changed,
                4 => RootWatchAction.RenameOld,
                5 => RootWatchAction.RenameNew,
                _ => null,
            };
            if (kind is null)
            {
                return RootWatchNotification.Loss;
            }

            int recordSize = headerSize + (int)nameLength;
            // Windows supplies UTF-16LE. Keep even unpaired code units for lexical validation.
            changes.Add(new(kind.Value, new string(MemoryMarshal.Cast<byte, char>(records[headerSize..recordSize]))));
            if (next == 0)
            {
                return records.Length - recordSize <= 3
                    ? RootWatchNotification.ForRecords(changes.ToArray())
                    : RootWatchNotification.Loss;
            }

            if ((next & 3) != 0 || next < recordSize || next > records.Length - headerSize)
            {
                return RootWatchNotification.Loss;
            }

            records = records[(int)next..];
        }

        return RootWatchNotification.Loss;
    }
}

internal sealed record WatchIoHooks(
    Func<int?>? RejectSubmission = null, Action? BeforeCompletion = null, Action? OperationReleased = null);
