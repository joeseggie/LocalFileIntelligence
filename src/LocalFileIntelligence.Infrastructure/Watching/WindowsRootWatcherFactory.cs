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
        IndexRoot root, Action<RootWatchSignal, RootWatchFailure?> report, CancellationToken cancellationToken)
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
        Action<RootWatchSignal, RootWatchFailure?> report, WatchIoHooks? hooks) : IRootWatchSubscription
    {
        private readonly object _gate = new();
        private readonly byte[] _buffer = GC.AllocateArray<byte>(64 * 1024, pinned: true);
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
                    report(RootWatchSignal.None, new(RootWatchFailureReason.NativeFailure, (int)error));
                    return;
                }

                RootWatchSignal signal = error == notifyEnumDirectory
                    ? RootWatchSignal.Loss : ParseNotifications(_buffer, bytes);
                report(signal, null);
                if (Submit() is { } failure)
                {
                    report(RootWatchSignal.None, failure);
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

    internal static RootWatchSignal ParseNotifications(ReadOnlySpan<byte> buffer, uint bytesTransferred)
    {
        if (bytesTransferred == 0 || bytesTransferred > buffer.Length)
        {
            return RootWatchSignal.Loss;
        }

        const int headerSize = 12;
        ReadOnlySpan<byte> records = buffer[..(int)bytesTransferred];
        RootWatchSignal signals = RootWatchSignal.None;
        while (records.Length >= headerSize)
        {
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(records);
            uint action = BinaryPrimitives.ReadUInt32LittleEndian(records[4..]);
            uint nameLength = BinaryPrimitives.ReadUInt32LittleEndian(records[8..]);
            if (nameLength == 0 || (nameLength & 1) != 0 || nameLength > records.Length - headerSize)
            {
                return RootWatchSignal.Loss;
            }

            RootWatchSignal signal = action switch
            {
                1 => RootWatchSignal.Created,
                2 => RootWatchSignal.Deleted,
                3 => RootWatchSignal.Changed,
                4 or 5 => RootWatchSignal.Renamed,
                _ => RootWatchSignal.Loss,
            };
            if (signal == RootWatchSignal.Loss)
            {
                return signal;
            }

            signals |= signal;
            int recordSize = headerSize + (int)nameLength;
            if (next == 0)
            {
                return records.Length - recordSize <= 3 ? signals : RootWatchSignal.Loss;
            }

            if ((next & 3) != 0 || next < recordSize || next > records.Length - headerSize)
            {
                return RootWatchSignal.Loss;
            }

            records = records[(int)next..];
        }

        return RootWatchSignal.Loss;
    }
}

internal sealed record WatchIoHooks(
    Func<int?>? RejectSubmission = null, Action? BeforeCompletion = null, Action? OperationReleased = null);
