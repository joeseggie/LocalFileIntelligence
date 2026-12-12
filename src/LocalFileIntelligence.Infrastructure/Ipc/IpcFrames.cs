using System.Buffers.Binary;
using System.Security.Cryptography;
using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.Infrastructure.Ipc;

internal static class IpcFrames
{
    internal static async ValueTask<byte[]?> ReadAsync(
        Stream stream, CancellationToken idleToken, Func<CancellationToken> beginFrame)
    {
        byte[] prefix = new byte[IpcLimits.FramePrefixBytes];
        if (await stream.ReadAsync(prefix.AsMemory(0, 1), idleToken).ConfigureAwait(false) == 0)
        {
            return null;
        }

        CancellationToken token = beginFrame();
        await stream.ReadExactlyAsync(prefix.AsMemory(1), token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length is <= 0 or > IpcLimits.MaxBodyBytes)
        {
            throw new InvalidDataException("The IPC frame length is invalid.");
        }

        byte[] body = new byte[length];
        bool complete = false;
        try
        {
            await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
            complete = true;
            return body;
        }
        finally
        {
            if (!complete)
            {
                CryptographicOperations.ZeroMemory(body);
            }
        }
    }

    internal static async ValueTask WriteAsync(
        Stream stream, ReadOnlyMemory<byte> body, CancellationToken token, Action? issuingBody = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(body.Length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(body.Length, IpcLimits.MaxBodyBytes);
        byte[] prefix = new byte[IpcLimits.FramePrefixBytes];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, body.Length);
        await stream.WriteAsync(prefix, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        issuingBody?.Invoke();
        await stream.WriteAsync(body, token).ConfigureAwait(false);
    }
}
