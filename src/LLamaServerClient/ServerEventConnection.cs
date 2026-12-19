using System.Net.ServerSentEvents;

namespace LLamaServerClient;

/// <summary>
/// Owns an established SSE request until its reader stops.
/// </summary>
internal sealed class ServerEventConnection(HttpRequestMessage request, HttpResponseMessage response, Stream stream) : IDisposable
{
    private int disposed;

    public IAsyncEnumerable<SseItem<string>> ReadAsync(CancellationToken cancellationToken)
        => SseParser.Create(stream).EnumerateAsync(cancellationToken);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 0)
        {
            response.Dispose();
            request.Dispose();
        }
    }
}