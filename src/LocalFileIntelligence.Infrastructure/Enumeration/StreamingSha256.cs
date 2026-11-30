using System.Buffers;
using System.Security.Cryptography;

namespace LocalFileIntelligence.Infrastructure.Enumeration;

internal static class StreamingSha256
{
    internal const int BufferSize = 64 * 1024;

    internal static async ValueTask<string?> ComputeAsync(
        long expectedLength, Func<Memory<byte>, long, CancellationToken, ValueTask<int>> read, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedLength);
        token.ThrowIfCancellationRequested();
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long offset = 0;
            while (offset < expectedLength)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(BufferSize, expectedLength - offset);
                int readCount = await read(buffer.AsMemory(0, count), offset, token).ConfigureAwait(false);
                ValidateReadCount(readCount, count);
                if (readCount == 0)
                {
                    return null;
                }

                hash.AppendData(buffer.AsSpan(0, readCount));
                offset += readCount;
            }

            token.ThrowIfCancellationRequested();
            int extra = await read(buffer.AsMemory(0, 1), expectedLength, token).ConfigureAwait(false);
            ValidateReadCount(extra, 1);
            token.ThrowIfCancellationRequested();
            return extra == 0 ? Convert.ToHexStringLower(hash.GetHashAndReset()) : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static void ValidateReadCount(int actual, int requested)
    {
        if ((uint)actual > (uint)requested)
        {
            throw new InvalidOperationException("The reader returned an invalid byte count.");
        }
    }
}
