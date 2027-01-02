namespace LocalFileIntelligence.McpServer;

internal sealed class BoundedInputStream(Stream input, CancellationTokenSource disconnect) : Stream
{
    internal const int MaxLineBytes = 1024 * 1024;
    private int _lineBytes;

    internal bool Rejected { get; private set; }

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
        Task<int>? read = null;
        try
        {
            read = input.ReadAsync(pending.AsMemory(), cancellationToken).AsTask();
            int count = await read.WaitAsync(cancellationToken);
            if (count == 0)
            {
                await disconnect.CancelAsync();
            }

            foreach (byte value in pending.AsSpan(0, count))
            {
                // 0xFE and 0xFF never occur in UTF-8. The SDK's reader would switch to UTF-16/32 on their
                // byte-order marks, where a raw '\n' byte need not end a line.
                if (value >= 0xFE || (value != (byte)'\n' && ++_lineBytes > MaxLineBytes))
                {
                    throw new IOException("MCP input rejected.");
                }

                if (value == (byte)'\n')
                {
                    _lineBytes = 0;
                }
            }

            pending.AsMemory(0, count).CopyTo(buffer);
            return count;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or NotSupportedException
            || failure is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            Rejected = true;
            await disconnect.CancelAsync();
            throw;
        }
        finally
        {
            if (read is null || read.IsCompleted)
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
