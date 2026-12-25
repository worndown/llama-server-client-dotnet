using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ServerProcessFixture;

/// <summary>
/// Serves the SDK's startup protocol on real accepted sockets, with file-controlled failures and events.
/// </summary>
internal sealed class FixtureHttpServer(string[] arguments, string directory)
{
    private readonly Lock files = new();
    private int probes;
    private int streams;

    private string? Option(string name) => Program.GetOption(arguments, "--" + name);

    private string PathFor(string name) => Path.Combine(directory, name);

    internal static async Task<int> RunAsync(string[] arguments, string directory, int exitCode)
    {
        FixtureHttpServer server = new(arguments, directory);
        using CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(60));
        using CancellationTokenSource accepting = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        using TcpListener listener = new(IPAddress.Parse(server.Option("host")!), int.Parse(server.Option("port")!));
        
        if (listener.Server.AddressFamily == AddressFamily.InterNetworkV6)
        {
            listener.Server.DualMode = true;
        }

        if (server.Option("fixture-bind-delay") is { } delay)
        {
            await Task.Delay(int.Parse(delay), lifetime.Token);
        }

        if (File.Exists(server.PathFor("hold-bind")))
        {
            File.WriteAllText(server.PathFor("entered-bind"), "entered");
            while (File.Exists(server.PathFor("hold-bind")))
            {
                await Task.Delay(10, lifetime.Token);
            }
        }

        listener.Start();
        using X509Certificate2? pem = server.Option("ssl-cert-file") is { } cert
            ? X509Certificate2.CreateFromPemFile(cert, server.Option("ssl-key-file"))
            : null;

        // Schannel needs a persisted key container; disposal removes the temporary imported key.
        using X509Certificate2? certificate = pem is null
            ? null
            : X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);

        File.WriteAllText(server.PathFor("ready"), "ready");
        List<Task> connections = [];
        Task finish = server.WatchFinishAsync(lifetime);
        Task stopListener = server.WatchListenerAsync(listener, accepting, lifetime.Token);
        
        try
        {
            while (true)
            {
                TcpClient socket = await listener.AcceptTcpClientAsync(accepting.Token);
                connections.Add(server.ServeAsync(socket, certificate, lifetime.Token));
            }
        }
        catch (OperationCanceledException) when (accepting.IsCancellationRequested)
        {
            // A replacement-listener test keeps the original process alive after releasing its port.
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            await Task.WhenAll(connections);
            await finish;
            await stopListener;
        }

        return exitCode;
    }

    private async Task WatchListenerAsync(TcpListener listener, CancellationTokenSource accepting, CancellationToken token)
    {
        try
        {
            while (!File.Exists(this.PathFor("stop-listening")))
            {
                await Task.Delay(10, token);
            }

            await accepting.CancelAsync();
            listener.Stop();
            File.WriteAllText(this.PathFor("listener-stopped"), "stopped");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task WatchFinishAsync(CancellationTokenSource lifetime)
    {
        try
        {
            while (!File.Exists(this.PathFor("finish")))
            {
                await Task.Delay(10, lifetime.Token);
            }

            // Exit directly so this scenario tests child exit, without first creating an unrelated HTTP shutdown error.
            Environment.Exit(int.Parse(this.Option("fixture-exit-code") ?? "0"));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
    }

    private async Task ServeAsync(TcpClient socket, X509Certificate2? certificate, CancellationToken token)
    {
        using (socket)
        {
            try
            {
                using Stream stream = certificate is null ? socket.GetStream() : new SslStream(socket.GetStream());
                if (stream is SslStream tls)
                {
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                    }, token);
                }

                using StreamReader reader = new(stream, Encoding.UTF8, leaveOpen: true);
                string? requestLine = await reader.ReadLineAsync(token);
                if (requestLine is null)
                {
                    return;
                }

                string target = requestLine.Split(' ')[1];
                bool bearer = false;
                int contentLength = 0;
                bool chunked = false;

                while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
                {
                    if (header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                    {
                        bearer = header[14..].Trim() == "Bearer " + this.Option("api-key");
                    }

                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        contentLength = int.Parse(header[15..]);
                    }

                    if (header.Equals("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase))
                    {
                        chunked = true;
                    }
                }

                if (chunked)
                {
                    while (true)
                    {
                        int length = Convert.ToInt32((await reader.ReadLineAsync(token))!.Split(';')[0], 16);
                        if (length == 0)
                        {
                            await reader.ReadLineAsync(token);
                            break;
                        }

                        await reader.ReadBlockAsync(new char[length], token);
                        await reader.ReadLineAsync(token);
                    }
                }

                if (contentLength > 0)
                {
                    char[] body = new char[contentLength];
                    await reader.ReadBlockAsync(body, token);
                }

                lock (this.files)
                {
                    // Record authentication presence only; never persist the request's bearer value.
                    File.AppendAllText(this.PathFor("requests"), $"{target} bearer={bearer}\n");
                }

                string prefix = this.Option("api-prefix") ?? "";
                string route = target.StartsWith(prefix + "/", StringComparison.Ordinal) ? target[prefix.Length..] : "missing";
                string stage = route switch
                {
                    "/health" => "health",
                    "/props" => "props",
                    "/models" => "models",
                    "/models/sse" => "sse",
                    _ when route.StartsWith("/props?", StringComparison.Ordinal) => "properties",
                    _ => "inference"
                };

                File.WriteAllText(this.PathFor("entered-" + stage), "entered");
                while (File.Exists(this.PathFor("hold-" + stage)))
                {
                    await Task.Delay(10, token);
                }

                if (this.Option("api-key") is not null && (route != "/health" || prefix.Length > 0) && !bearer)
                {
                    await RespondAsync(stream, 401, "{}", token);
                    return;
                }

                if (File.Exists(this.PathFor("status-" + stage)))
                {
                    int status = int.Parse(File.ReadAllText(this.PathFor("status-" + stage)));
                    await RespondAsync(
                        stream,
                        status,
                        "{}",
                        token,
                        status == 307 ? $"http://127.0.0.1:{this.Option("port")}/redirected" : null);
                    return;
                }

                if (File.Exists(this.PathFor("json-" + stage)))
                {
                    await RespondAsync(stream, 200, File.ReadAllText(this.PathFor("json-" + stage)), token);
                    return;
                }

                switch (stage)
                {
                    case "health":
                        bool loading = Interlocked.Increment(ref this.probes) <= int.Parse(this.Option("fixture-loading-probes") ?? "0");
                        await RespondAsync(stream, loading ? 503 : 200, loading
                            ? """{"error":{"code":503,"type":"unavailable_error","message":"Loading model"}}"""
                            : """{"status":"ok"}""", token);
                        break;
                    case "props":
                        await RespondAsync(stream, 200, this.Option("models-preset") is null
                            ? """{"build_info":"fixture"}"""
                            : """{"role":"router","build_info":"fixture"}""", token);
                        break;
                    case "models":
                        await RespondAsync(stream, 200, this.Option("models-preset") is null
                            ? """{"data":[{"id":"neutral.gguf","object":"model","owned_by":"llamacpp"}]}"""
                            : """{"data":[{"id":"local-chat","status":{"value":"unloaded"}}]}""", token);
                        break;
                    case "properties":
                        await RespondAsync(stream, 200, "{}", token);
                        break;
                    case "sse":
                        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n: open\n\n", token);
                        int number = Interlocked.Increment(ref this.streams);
                        File.WriteAllText(this.PathFor("sse-count"), number.ToString());
                        while (true)
                        {
                            if (File.Exists(this.PathFor("sse-disconnect")))
                            {
                                File.Delete(this.PathFor("sse-disconnect"));
                                return;
                            }

                            if (File.Exists(this.PathFor("sse-event")))
                            {
                                string json = File.ReadAllText(this.PathFor("sse-event"));
                                File.Delete(this.PathFor("sse-event"));
                                await WriteAsync(stream, "data: " + json + "\n\n", token);
                            }

                            await Task.Delay(10, token);
                        }
                    default:
                        await RespondAsync(
                            stream,
                            200,
                            """{"id":"fixture","object":"chat.completion","created":0,"model":"neutral","choices":[{"index":0,"message":{"role":"assistant","content":"ready"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""", token);
                        break;
                }
            }
            catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException)
            {
            }
        }
    }

    private static Task RespondAsync(Stream stream, int status, string json, CancellationToken token, string? location = null)
        => WriteAsync(stream, $"HTTP/1.1 {status} Fixture\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(json)}\r\nConnection: close\r\n" +
            (location is null ? "" : $"Location: {location}\r\n") + $"\r\n{json}", token);

    private static async Task WriteAsync(Stream stream, string text, CancellationToken token)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(text), token);
        await stream.FlushAsync(token);
    }
}
