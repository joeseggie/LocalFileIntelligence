using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LocalFileIntelligence.Infrastructure.Enrollment;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Enumeration;

internal delegate int DirectoryPageQuery(SafeFileHandle directory, Span<byte> buffer, out nuint bytesWritten);

internal delegate int NamedDirectoryPageQuery(
    SafeFileHandle directory, Span<byte> buffer, string? exactName, out nuint bytesWritten);

internal readonly record struct WindowsDirectoryRecord(string Name, FileAttributes Attributes, uint ReparseTag, Guid Id);

[SupportedOSPlatform("windows")]
internal sealed class WindowsDirectoryCursor(
    SafeFileHandle handle, int pathLength, int keyLength, DirectoryPageQuery query, bool leaveOpen = false) : IDisposable
{
    private const int PageSize = 16 * 1024;
    private const int FileIdExtdDirectoryInformation = 60;
    private const int HeaderSize = 88; // Offset of FileName in FILE_ID_EXTD_DIR_INFORMATION.
    private const int NoMoreFiles = unchecked((int)0x80000006);
    private const int BufferOverflow = unchecked((int)0x80000005);
    private byte[]? _page;
    private int _length;
    private int _offset;

    internal SafeFileHandle Handle { get; } = handle;
    internal int PathLength { get; } = pathLength;
    internal int KeyLength { get; } = keyLength;

    internal bool TryReadNext(out WindowsDirectoryRecord record, CancellationToken token)
    {
        _page ??= ArrayPool<byte>.Shared.Rent(PageSize);
        if (_offset == _length)
        {
            token.ThrowIfCancellationRequested();
            int status = query(Handle, _page.AsSpan(0, PageSize), out nuint bytesWritten);
            token.ThrowIfCancellationRequested();
            if (status == NoMoreFiles)
            {
                record = default;
                return false;
            }

            if (status == BufferOverflow || (status == 0 && (bytesWritten < HeaderSize || bytesWritten > PageSize)))
            {
                throw MalformedPage();
            }

            if (status != 0)
            {
                throw new DirectoryNativeException(status, isNtStatus: true);
            }

            _offset = 0;
            _length = (int)bytesWritten;
        }

        ReadOnlySpan<byte> data = _page.AsSpan(_offset, _length - _offset);
        if (data.Length < HeaderSize)
        {
            throw MalformedPage();
        }

        uint next = BinaryPrimitives.ReadUInt32LittleEndian(data);
        uint nameBytes = BinaryPrimitives.ReadUInt32LittleEndian(data[60..]);
        if (nameBytes == 0 || (nameBytes & 1) != 0 || nameBytes > data.Length - HeaderSize)
        {
            throw MalformedPage();
        }

        int recordLength = HeaderSize + (int)nameBytes;
        if (next == 0 ? data.Length - recordLength >= 8
            : (next & 7) != 0 || next < recordLength || next > data.Length - HeaderSize)
        {
            throw MalformedPage();
        }

        FileAttributes attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(data[56..]);
        uint reparseTag = BinaryPrimitives.ReadUInt32LittleEndian(data[68..]);
        Guid id = new(data.Slice(72, 16));
        string name = new(MemoryMarshal.Cast<byte, char>(data[HeaderSize..recordLength]));
        record = new WindowsDirectoryRecord(name, attributes, reparseTag, id);
        _offset = next == 0 ? _length : _offset + (int)next;
        return true;
    }

    public void Dispose()
    {
        if (!leaveOpen)
        {
            Handle.Dispose();
        }
        if (_page is not null)
        {
            ArrayPool<byte>.Shared.Return(_page, clearArray: true);
            _page = null;
        }
    }

    internal static int QueryPage(SafeFileHandle directory, Span<byte> buffer, out nuint bytesWritten) =>
        QueryNamedPage(directory, buffer, null, out bytesWritten);

    internal static unsafe int QueryNamedPage(
        SafeFileHandle directory, Span<byte> buffer, string? exactName, out nuint bytesWritten)
    {
        fixed (byte* data = buffer)
        fixed (char* chars = exactName)
        {
            ushort length = checked((ushort)((exactName?.Length ?? 0) * sizeof(char)));
            RootDirectoryHandles.UnicodeString name = new() { Length = length, MaximumLength = length, Buffer = chars };
            int status = NtQueryDirectoryFile(directory, 0, 0, 0, out var result, data, (uint)buffer.Length,
                FileIdExtdDirectoryInformation, 0, exactName is null ? 0 : (nint)(&name), 0);
            bytesWritten = status == 0 ? result.Information : 0;
            return status;
        }
    }

    private static DirectoryVerificationException MalformedPage() =>
        new(DirectoryVerificationIssue.Malformed, "The native directory page is malformed.");

    [DllImport("ntdll.dll")]
    private static extern unsafe int NtQueryDirectoryFile(
        SafeFileHandle directory, nint @event, nint apcRoutine, nint apcContext,
        out RootDirectoryHandles.IoStatusBlock result, byte* information, uint length, int informationClass,
        byte returnSingleEntry, nint fileName, byte restartScan);
}
