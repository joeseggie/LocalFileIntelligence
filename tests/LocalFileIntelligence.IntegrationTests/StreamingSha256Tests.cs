using System.Security.Cryptography;
using LocalFileIntelligence.Infrastructure.Enumeration;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class StreamingSha256Tests
{
    [Theory]
    [InlineData(0, "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData(3, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData(1_000_000, "cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0")]
    public async Task KnownVectorsMatchWithoutBufferingTheInput(int length, string expected)
    {
        long nextOffset = 0;
        string? actual = await StreamingSha256.ComputeAsync(length, (buffer, offset, _) =>
        {
            Assert.InRange(buffer.Length, 1, 64 * 1024);
            Assert.Equal(nextOffset, offset);
            int count = (int)Math.Min(Math.Min(length == 3 ? 1 : 4093, buffer.Length), length - offset);
            if (length == 3 && count > 0)
            {
                buffer.Span[0] = "abc"u8[(int)offset];
            }
            else
            {
                buffer.Span[..count].Fill((byte)'a');
            }

            nextOffset += count;
            return ValueTask.FromResult(count);
        }, CancellationToken.None);

        Assert.Equal(expected, actual);
        Assert.Equal(length, nextOffset);
    }

    [Theory]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(131072)]
    public async Task ProbesForEofAtTheExactExpectedOffset(int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i % 251);
        }

        List<(long Offset, int Size)> reads = [];
        string? digest = await StreamingSha256.ComputeAsync(length, (buffer, offset, _) =>
        {
            reads.Add((offset, buffer.Length));
            int count = (int)Math.Min(buffer.Length, length - offset);
            bytes.AsMemory((int)offset, count).CopyTo(buffer);
            return ValueTask.FromResult(count);
        }, CancellationToken.None);

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), digest);
        Assert.Equal((length, 1), reads[^1]);
        Assert.All(reads, read => Assert.InRange(read.Size, 1, 65536));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task SizeMismatchProducesNoDigest(long expectedLength)
    {
        byte[] bytes = [1, 2];
        string? digest = await StreamingSha256.ComputeAsync(expectedLength, (buffer, offset, _) =>
        {
            int count = (int)Math.Min(bytes.Length - offset, buffer.Length);
            bytes.AsMemory((int)offset, count).CopyTo(buffer);
            return ValueTask.FromResult(count);
        }, CancellationToken.None);

        Assert.Null(digest);
    }

    [Theory]
    [InlineData(1, -1)]
    [InlineData(1, 2)]
    [InlineData(0, -1)]
    [InlineData(0, 2)]
    public async Task RejectsInvalidReadCountsForDataAndForTheEofProbe(int expectedLength, int reportedCount)
    {
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StreamingSha256.ComputeAsync(expectedLength, (_, _, _) => ValueTask.FromResult(reportedCount),
                CancellationToken.None).AsTask());
        Assert.Equal("The reader returned an invalid byte count.", error.Message);
    }

    [Fact]
    public async Task CancellationBetweenReadsDiscardsTheDigest()
    {
        using CancellationTokenSource cancellation = new();
        int reads = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StreamingSha256.ComputeAsync(2, (buffer, _, _) =>
        {
            reads++;
            buffer.Span[0] = 1;
            cancellation.Cancel();
            return ValueTask.FromResult(1);
        }, cancellation.Token).AsTask());
        Assert.Equal(1, reads);
    }
}
