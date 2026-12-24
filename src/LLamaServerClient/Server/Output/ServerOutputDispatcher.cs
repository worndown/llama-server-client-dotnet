using System.Diagnostics;
using System.Threading.Channels;
using LLamaServerClient.Server.Process;

namespace LLamaServerClient.Server.Output;

/// <summary>
/// Serializes optional notifications without allowing application code to block pipe readers.
/// </summary>
internal sealed class ServerOutputDispatcher
{
    private readonly Channel<ServerOutputLine>? channel;
    private readonly Task dispatchTask;
    private Action<ServerOutputLine>? callback;
    private long callbackFailureCount;
    private int completed;
    private long droppedCount;
    private int interrupted;
    private long nextWarning;

    internal ServerOutputDispatcher(Action<ServerOutputLine>? callback, int? capacity)
    {
        this.callback = callback;
        if (callback is null)
        {
            this.dispatchTask = Task.CompletedTask;
            return;
        }

        this.channel = capacity is { } limit
            ? Channel.CreateBounded<ServerOutputLine>(new BoundedChannelOptions(limit)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                AllowSynchronousContinuations = false
            })
            : Channel.CreateUnbounded<ServerOutputLine>(new UnboundedChannelOptions
            {
                SingleReader = false,
                AllowSynchronousContinuations = false
            });
        this.dispatchTask = Task.Run(this.DispatchAsync);
    }

    internal bool HasObserver => this.channel is not null;
    internal long DroppedCount => Interlocked.Read(ref this.droppedCount);
    internal long CallbackFailureCount => Interlocked.Read(ref this.callbackFailureCount);
    internal int PendingCount => this.channel?.Reader.Count ?? 0;
    internal Task Completion => this.dispatchTask;

    internal void Post(ServerOutputLine line)
    {
        if (Volatile.Read(ref this.completed) != 0 || this.channel is null || this.channel.Writer.TryWrite(line))
        {
            return;
        }

        long count = Interlocked.Increment(ref this.droppedCount);
        long now = Environment.TickCount64;
        long next = Interlocked.Read(ref this.nextWarning);
        if (now >= next && Interlocked.CompareExchange(ref this.nextWarning, now + 1000, next) == next)
        {
            Trace.TraceWarning("Server output queue overflow; dropped notifications: {0}.", count);
        }
    }

    /// <summary>
    /// Drains notifications within the dispatch budget and releases queued references on interruption.
    /// </summary>
    internal async Task CompleteAsync(TimeSpan timeout)
    {
        Volatile.Write(ref this.completed, 1);
        this.channel?.Writer.TryComplete();
        try
        {
            await this.dispatchTask.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Volatile.Write(ref this.interrupted, 1);
            Volatile.Write(ref this.callback, null);
            if (this.channel is { } queue)
            {
                while (queue.Reader.TryRead(out _))
                {
                }
            }

            Trace.TraceWarning("Server output dispatch interrupted at the shutdown deadline.");
            _ = OwnedServerProcess.ObserveCompletionAsync(this.dispatchTask, "output dispatch");
        }
        finally
        {
            Volatile.Write(ref this.callback, null);
            if (this.DroppedCount != 0)
            {
                Trace.TraceWarning("Server output final dropped notification count: {0}.", this.DroppedCount);
            }

            if (this.CallbackFailureCount != 0)
            {
                Trace.TraceWarning("Server output callback failure count: {0}.", this.CallbackFailureCount);
            }
        }
    }

    private async Task DispatchAsync()
    {
        await foreach (ServerOutputLine line in this.channel!.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (Volatile.Read(ref this.interrupted) != 0)
            {
                break;
            }

            Action<ServerOutputLine>? handler = Volatile.Read(ref this.callback);
            try
            {
                handler?.Invoke(line);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref this.callbackFailureCount);
            }
        }
    }
}