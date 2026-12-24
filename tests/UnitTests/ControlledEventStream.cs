using System.Text;
using System.Threading.Channels;

namespace UnitTests;

internal sealed class ControlledEventStream : Stream
{
    private readonly Channel<byte[]> chunks = Channel.CreateUnbounded<byte[]>();
    private byte[] current = [];
    private int position;
    public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task? CancellationCleanup { get; set; }
    public bool Disposed { get; private set; }
    public int MaximumReadSize { get; set; } = int.MaxValue;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public void PublishRaw(string value) => Assert.IsTrue(this.chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(value)));

    public void Publish(string json) => this.PublishRaw(
        $"data: {json.Replace("\r\n", "\n").Replace("\n", "\ndata: ")}\n\n");

    public void Lifecycle(string model, string status) => this.Publish(
        $$$"""{"model":"{{{model}}}","event":"model_status","data":{"status":"{{{status}}}","exit_code":0}}""");

    public void Complete(Exception? error = null) => this.chunks.Writer.TryComplete(error);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        this.ReadStarted.TrySetResult();
        if (this.position == this.current.Length)
        {
            try
            {
                this.current = await this.chunks.Reader.ReadAsync(cancellationToken);
                this.position = 0;
            }
            catch (ChannelClosedException error)
            {
                this.Stopped.TrySetResult();
                if (error.InnerException is { } cause)
                {
                    throw cause;
                }

                return 0;
            }
            catch (OperationCanceledException)
            {
                this.CancellationObserved.TrySetResult();
                if (this.CancellationCleanup is { } cleanup)
                {
                    await cleanup;
                }

                throw;
            }
        }

        int count = Math.Min(this.MaximumReadSize, Math.Min(buffer.Length, this.current.Length - this.position));
        this.current.AsMemory(this.position, count).CopyTo(buffer);
        this.position += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => this.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        this.Disposed = true;
        this.Complete();
        base.Dispose(disposing);
    }
}