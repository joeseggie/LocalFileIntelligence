namespace LocalFileIntelligence.McpServer;

internal sealed class BoundedInputStream(Stream input, CancellationTokenSource disconnect) : Stream
{
    internal const int MaxLineBytes = 1024 * 1024;
    private int _lineBytes;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        byte[] pending = new byte[Math.Min(buffer.Length, 4096)];
        Task<int> read = input.ReadAsync(pending.AsMemory(), cancellationToken).AsTask();
        try
        {
            int count = await read.WaitAsync(cancellationToken);
            if (count == 0)
            {
                await disconnect.CancelAsync();
            }

            foreach (byte value in pending.AsSpan(0, count))
            {
                if (value == (byte)'\n')
                {
                    _lineBytes = 0;
                }
                else if (++_lineBytes > MaxLineBytes)
                {
                    throw new IOException("MCP input limit exceeded.");
                }
            }

            pending.AsMemory(0, count).CopyTo(buffer);
            return count;
        }
        finally
        {
            if (read.IsCompleted)
            {
                Array.Clear(pending);
            }
            else
            {
                _ = read.ContinueWith(static (task, state) =>
                {
                    Array.Clear((byte[])state!);
                    _ = task.Exception;
                }, pending, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
