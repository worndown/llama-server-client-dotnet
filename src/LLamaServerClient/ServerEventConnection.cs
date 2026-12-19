using System.Net.ServerSentEvents;

namespace LLamaServerClient;

/// <summary>
/// Owns an established SSE request until its reader stops.
/// </summary>
/// <param name="request">The established event request.</param>
/// <param name="response">The response that owns the event stream.</param>
/// <param name="stream">The stream containing server-sent events.</param>
internal sealed class ServerEventConnection(HttpRequestMessage request, HttpResponseMessage response, Stream stream) : IDisposable
{
    private int disposed;

    /// <summary>
    /// Parses events from the response stream until completion or cancellation.
    /// </summary>
    public IAsyncEnumerable<SseItem<string>> ReadAsync(CancellationToken cancellationToken)
        => SseParser.Create(stream).EnumerateAsync(cancellationToken);

    /// <summary>
    /// Disposes the response, its stream, and the request once.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 0)
        {
            response.Dispose();
            request.Dispose();
        }
    }
}
