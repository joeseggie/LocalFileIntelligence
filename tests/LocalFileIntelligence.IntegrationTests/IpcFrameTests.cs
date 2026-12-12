using System.Buffers.Binary;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class IpcFrameTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(int.MinValue)]
    [InlineData(IpcLimits.MaxBodyBytes + 1)]
    public async Task InvalidLengthDoesNotTouchTheBody(int length)
    {
        using FragmentedStream stream = new(new byte[IpcLimits.FramePrefixBytes + 1], 1);
        BinaryPrimitives.WriteInt32LittleEndian(stream.GetBuffer(), length);

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(stream));
        Assert.Equal(IpcLimits.FramePrefixBytes, stream.Position);
        Assert.Equal(IpcLimits.FramePrefixBytes - 1, stream.LargestRead);
    }

    [Fact]
    public async Task MaximumLengthRoundTripsAcrossShortReads()
    {
        byte[] body = new byte[IpcLimits.MaxBodyBytes];
        body.AsSpan().Fill(73);
        using MemoryStream encoded = new();
        await IpcFrames.WriteAsync(encoded, body, CancellationToken.None);
        Assert.Equal(IpcLimits.MaxFrameBytes, encoded.Length);
        using FragmentedStream input = new(encoded.ToArray(), 1023);
        Assert.Equal(body, await ReadAsync(input));
        Assert.Null(await ReadAsync(input));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task CutOffFrameIsNotCleanEndOfStream(int available)
    {
        using FragmentedStream stream = new(new byte[6], 1);
        BinaryPrimitives.WriteInt32LittleEndian(stream.GetBuffer(), 2);
        stream.GetBuffer()[4] = 73;
        stream.SetLength(available);
        await Assert.ThrowsAsync<EndOfStreamException>(() => ReadAsync(stream));
        if (available == 5)
        {
            Assert.Equal(0, stream.BodyBuffer.Span[0]);
        }
    }

    private static Task<byte[]?> ReadAsync(Stream stream) =>
        IpcFrames.ReadAsync(stream, CancellationToken.None, static () => CancellationToken.None).AsTask();

    private sealed class FragmentedStream(byte[] bytes, int fragment)
        : MemoryStream(bytes, 0, bytes.Length, writable: true, publiclyVisible: true)
    {
        internal int LargestRead { get; private set; }
        internal Memory<byte> BodyBuffer { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            LargestRead = Math.Max(LargestRead, buffer.Length);
            if (Position == IpcLimits.FramePrefixBytes)
            {
                BodyBuffer = buffer;
            }
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, fragment)], cancellationToken);
        }
    }
}
