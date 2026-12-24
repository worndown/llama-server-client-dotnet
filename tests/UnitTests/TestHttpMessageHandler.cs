namespace UnitTests;

internal sealed class TestHttpMessageHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendAsync) : HttpMessageHandler
{
    public int DisposeCount { get; private set; }

    protected override void Dispose(bool disposing)
    {
        this.DisposeCount++;
        base.Dispose(disposing);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return sendAsync(request, cancellationToken);
    }
}
