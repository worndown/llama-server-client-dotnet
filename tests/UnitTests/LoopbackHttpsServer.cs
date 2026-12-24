using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace UnitTests;

/// <summary>
/// Serves one HTTP request per real TLS connection without changing system certificate trust.
/// </summary>
internal sealed class LoopbackHttpsServer : IAsyncDisposable
{
    private readonly Task accepting;
    private readonly CancellationTokenSource cancellation = new();
    private readonly X509Certificate2 certificate;
    private readonly ConcurrentBag<Task> connections = [];
    private readonly TcpListener? ipv6Listener;
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private int eventRequests;
    private int handshakes;

    public LoopbackHttpsServer(X509Certificate2 certificate, string host = "localhost")
    {
        // Schannel requires a persisted key container. The imported certificate owns that
        // temporary container and removes it on disposal; no trust store is modified.
        this.certificate = X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null);
        this.listener.Start();
        int port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
        if (Socket.OSSupportsIPv6)
        {
            this.ipv6Listener = new TcpListener(IPAddress.IPv6Loopback, port);
            this.ipv6Listener.Server.DualMode = false;
            this.ipv6Listener.Start();
        }

        this.BaseUri = new Uri($"https://{host}:{port}/");
        this.accepting = this.ipv6Listener is null ? this.AcceptAsync(this.listener) : Task.WhenAll(this.AcceptAsync(this.listener), this.AcceptAsync(this.ipv6Listener));
    }

    public Uri BaseUri { get; }
    public ConcurrentQueue<Request> Requests { get; } = new();
    public ConcurrentQueue<Exception> ConnectionErrors { get; } = new();
    public TaskCompletionSource FirstRequest { get; } = NewSignal();
    public TaskCompletionSource SecondEventRequest { get; } = NewSignal();
    public TaskCompletionSource EventConnectionClosed { get; } = NewSignal();
    public TaskCompletionSource RequestConnectionClosed { get; } = NewSignal();
    public TaskCompletionSource CloseFirstEventConnection { get; } = NewSignal();
    public Func<Request, Response>? Respond { get; set; }
    public string? ApiKey { get; set; }
    public bool WithholdResponses { get; set; }
    public int Handshakes => Volatile.Read(ref this.handshakes);

    public async ValueTask DisposeAsync()
    {
        this.cancellation.Cancel();
        this.listener.Stop();
        this.ipv6Listener?.Stop();
        await this.accepting;
        await Task.WhenAll(this.connections);
        this.certificate.Dispose();
        this.cancellation.Dispose();
    }

    private static async Task WriteResponseAsync(SslStream stream, Response response, CancellationToken token)
    {
        byte[] body = Encoding.UTF8.GetBytes(response.Body);
        string headers = $"HTTP/1.1 {response.Status} Response\r\nContent-Type: {response.ContentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n";
        if (response.Location is not null)
        {
            headers += $"Location: {response.Location}\r\n";
        }

        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers + "\r\n"), token);
        await stream.WriteAsync(body, token);
        await stream.FlushAsync(token);
    }

    private static async Task<string> ReadBodyAsync(StreamReader reader, int length, CancellationToken token)
    {
        char[] body = new char[length];
        int read = 0;
        while (read < body.Length)
        {
            int count = await reader.ReadAsync(body.AsMemory(read), token);
            if (count == 0)
            {
                throw new IOException("The request body ended early.");
            }

            read += count;
        }

        return new string(body);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task AcceptAsync(TcpListener source)
    {
        try
        {
            while (true)
            {
                TcpClient connection = await source.AcceptTcpClientAsync(this.cancellation.Token);
                this.connections.Add(this.ServeAsync(connection));
            }
        }
        catch (OperationCanceledException) when (this.cancellation.IsCancellationRequested)
        {
        }
        catch (SocketException) when (this.cancellation.IsCancellationRequested)
        {
        }
        catch (InvalidOperationException) when (this.cancellation.IsCancellationRequested)
        {
        }
    }

    private async Task ServeAsync(TcpClient connection)
    {
        using (connection)
        await using (SslStream stream = new(connection.GetStream()))
        {
            CancellationToken token = this.cancellation.Token;
            try
            {
                Interlocked.Increment(ref this.handshakes);
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = this.certificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, token);

                using StreamReader reader = new(stream, Encoding.ASCII, leaveOpen: true);
                string? first = await reader.ReadLineAsync(token);
                if (first is null)
                {
                    return;
                }

                string[] parts = first.Split(' ');
                Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
                {
                    int separator = line.IndexOf(':');
                    headers.Add(line[..separator], line[(separator + 1)..].Trim());
                }

                string body;
                if (headers.GetValueOrDefault("Transfer-Encoding") == "chunked")
                {
                    StringBuilder chunks = new();
                    while (true)
                    {
                        string size = await reader.ReadLineAsync(token) ?? throw new IOException("Missing chunk size.");
                        int length = Convert.ToInt32(size.Split(';')[0], 16);
                        if (length == 0)
                        {
                            while (await reader.ReadLineAsync(token) is { Length: > 0 })
                            {
                            }

                            break;
                        }

                        chunks.Append(await ReadBodyAsync(reader, length, token));
                        if (await reader.ReadLineAsync(token) != string.Empty)
                        {
                            throw new IOException("Missing chunk separator.");
                        }
                    }

                    body = chunks.ToString();
                }
                else
                {
                    int length = headers.TryGetValue("Content-Length", out string? value) ? int.Parse(value) : 0;
                    body = await ReadBodyAsync(reader, length, token);
                }

                Request request = new(parts[0], parts[1], headers.GetValueOrDefault("Authorization"), body);
                this.Requests.Enqueue(request);
                this.FirstRequest.TrySetResult();
                if (this.WithholdResponses)
                {
                    int count = 0;
                    try
                    {
                        count = await stream.ReadAsync(new byte[1], token);
                    }
                    catch (IOException error) when (!token.IsCancellationRequested &&
                        error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted })
                    {
                        // Client cancellation may reset TCP instead of returning TLS EOF.
                        this.ConnectionErrors.Enqueue(error);
                    }

                    if (count != 0)
                    {
                        throw new IOException("Unexpected data while waiting for client cancellation.");
                    }

                    this.RequestConnectionClosed.TrySetResult();
                    return;
                }

                if (this.ApiKey is not null && request.Authorization != $"Bearer {this.ApiKey}")
                {
                    await WriteResponseAsync(stream, new Response("{\"error\":{\"message\":\"Invalid API key\"}}", 401), token);
                    return;
                }

                if (request.Target == "/models/sse")
                {
                    int number = Interlocked.Increment(ref this.eventRequests);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n: ready\n\n"), token);
                    await stream.FlushAsync(token);
                    if (number == 2)
                    {
                        this.SecondEventRequest.TrySetResult();
                    }

                    Task<int> closed = stream.ReadAsync(new byte[1], token).AsTask();
                    if (number == 1)
                    {
                        await Task.WhenAny(closed, this.CloseFirstEventConnection.Task.WaitAsync(token));
                        if (!closed.IsCompleted)
                        {
                            connection.Dispose();
                        }
                    }

                    await closed;
                    this.EventConnectionClosed.TrySetResult();
                    return;
                }

                Response response = this.Respond?.Invoke(request) ?? (request.Target switch
                {
                    "/props" => new Response("{\"role\":\"router\",\"build_info\":\"loopback\"}"),
                    "/models" => new Response("{\"data\":[{\"id\":\"chat\",\"status\":{\"value\":\"loaded\"}}]}"),
                    "/props?model=chat" => new Response("{\"total_slots\":1,\"default_generation_settings\":{\"params\":{\"temperature\":0.7}}}"),
                    "/health" => new Response("{\"status\":\"ok\"}"),
                    "/v1/chat/completions" => new Response(
                        "data: {\"id\":\"chat-1\",\"model\":\"chat\",\"created\":1735689600,\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hello\"},\"finish_reason\":null}]}\n\n" +
                        "data: {\"id\":\"chat-1\",\"model\":\"chat\",\"created\":1735689600,\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                        "data: [DONE]\n\n", ContentType: "text/event-stream"),
                    _ => throw new AssertFailedException($"Unexpected request: {request.Target}")
                });
                await WriteResponseAsync(stream, response, token);
            }
            catch (Exception error) when (error is AuthenticationException or IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                this.ConnectionErrors.Enqueue(error);

                // Invalid certificates and client cancellation can end a connection at any stage.
            }
        }
    }

    internal sealed record Request(string Method, string Target, string? Authorization, string Body);

    internal sealed record Response(string Body, int Status = 200, string ContentType = "application/json", string? Location = null);
}
