using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace UnitTests;

/// <summary>
/// Represents another application's healthy listener and measures bytes received before any parsing.
/// </summary>
internal sealed class UnrelatedListener(int port, bool reuseAddress = false) : IAsyncDisposable
{
    private readonly ConcurrentBag<Task> connections = [];
    private readonly CancellationTokenSource lifetime = new();
    private readonly TcpListener listener = new(IPAddress.Loopback, port);
    private Task accepting = Task.CompletedTask;
    private int bytes;
    internal int BytesReceived => Volatile.Read(ref this.bytes);
    internal bool Stopped { get; private set; }

    public async ValueTask DisposeAsync()
    {
        await this.lifetime.CancelAsync();
        this.listener.Stop();
        await this.accepting;
        await Task.WhenAll(this.connections);
        this.lifetime.Dispose();
        this.Stopped = true;
    }

    internal void Start()
    {
        if (reuseAddress)
        {
            this.listener.Server.ExclusiveAddressUse = false;
            this.listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        }

        this.listener.Start();
        this.accepting = this.AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                TcpClient socket = await this.listener.AcceptTcpClientAsync(this.lifetime.Token);
                this.connections.Add(this.ServeAsync(socket));
            }
        }
        catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested)
        {
        }
    }

    private async Task ServeAsync(TcpClient socket)
    {
        using (socket)
        {
            try
            {
                Stream stream = socket.GetStream();
                byte[] buffer = new byte[16384];
                int count = await stream.ReadAsync(buffer, this.lifetime.Token);
                Interlocked.Add(ref this.bytes, count);
                if (count == 0)
                {
                    return;
                }

                string request = Encoding.ASCII.GetString(buffer, 0, count);
                string json = request.Contains("GET /props ", StringComparison.Ordinal) ? "{}"
                    : request.Contains("GET /models ", StringComparison.Ordinal) ? """{"data":[{"id":"neutral.gguf"}]}"""
                    : """{"status":"ok"}""";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}"), this.lifetime.Token);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
            {
            }
        }
    }
}