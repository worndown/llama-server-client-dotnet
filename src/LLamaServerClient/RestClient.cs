using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace LLamaServerClient;

/// <summary>
/// Sends authenticated REST requests and deserializes JSON responses.
/// </summary>
public sealed class RestClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string? apiKey;

    private readonly Uri baseUri;
    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private bool disposed;

    /// <summary>
    /// Initializes an authenticated REST client, using the supplied HTTP client or creating an owned client.
    /// </summary>
    public RestClient(Uri baseUri, string? apiKey, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        if (!baseUri.IsAbsoluteUri ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps) ||
            baseUri.UserInfo.Length != 0)
        {
            throw new ArgumentException("The base URI must be an absolute HTTP or HTTPS URI without user information.", nameof(baseUri));
        }

        this.baseUri = baseUri;
        this.apiKey = apiKey;
        this.httpClient = httpClient ?? new HttpClient();
        this.ownsHttpClient = httpClient is null;
    }

    /// <summary>
    /// Disposes the HTTP client if this REST client created it.
    /// </summary>
    public void Dispose()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;
        if (this.ownsHttpClient)
        {
            this.httpClient.Dispose();
        }
    }

    /// <summary>
    /// Sends an authenticated request with an optional JSON body and returns the response as a JSON document.
    /// </summary>
    /// <remarks>The caller is responsible for disposing the returned document.</remarks>
    public Task<JsonDocument> SendAsync(
        HttpMethod method,
        string endpoint,
        object? body = null,
        bool ensureSuccess = true,
        CancellationToken cancellationToken = default)
    {
        return this.SendAsync<JsonDocument>(method, endpoint, body, ensureSuccess, cancellationToken);
    }

    /// <summary>
    /// Sends an authenticated request with an optional JSON body and deserializes a successful JSON response.
    /// </summary>
    public async Task<TResponse> SendAsync<TResponse>(
        HttpMethod method,
        string endpoint,
        object? body = null,
        bool ensureSuccess = true,
        CancellationToken cancellationToken = default)
    {
        return (await this.SendWithJsonAsync<TResponse>(method, endpoint, body, ensureSuccess, cancellationToken).ConfigureAwait(false)).Value;
    }

    /// <summary>
    /// Sends an authenticated request and returns both the deserialized response and its original JSON text.
    /// </summary>
    public async Task<JsonResponse<TResponse>> SendWithJsonAsync<TResponse>(
        HttpMethod method,
        string endpoint,
        object? body = null,
        bool ensureSuccess = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(this.disposed, this);
        ArgumentNullException.ThrowIfNull(method);
        cancellationToken.ThrowIfCancellationRequested();

        using HttpRequestMessage request = new(method, this.ResolveEndpoint(endpoint));
        if (!string.IsNullOrEmpty(this.apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", this.apiKey);
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        }

        using HttpResponseMessage response = await this.httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        if (ensureSuccess)
        {
            response.EnsureSuccessStatusCode();
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream buffer = new();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        buffer.Position = 0;

        TResponse? result = await JsonSerializer.DeserializeAsync<TResponse>(buffer, JsonOptions, cancellationToken).ConfigureAwait(false);
        if (result is null ||
            result is JsonElement { ValueKind: JsonValueKind.Null } ||
            result is JsonDocument { RootElement.ValueKind: JsonValueKind.Null })
        {
            if (result is IDisposable disposable)
            {
                disposable.Dispose();
            }

            throw new JsonException("The server returned a JSON-null response.");
        }

        return new JsonResponse<TResponse>(
            result,
            Encoding.UTF8.GetString(
                buffer.GetBuffer(),
                0,
                checked((int)buffer.Length)),
            response.StatusCode);
    }

    public async IAsyncEnumerable<SseItem<string>> StreamServerEventsAsync(
        HttpMethod method,
        string endpoint,
        object? body = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(this.disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        using HttpRequestMessage request = new(method, this.ResolveEndpoint(endpoint));
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

        if (!string.IsNullOrEmpty(this.apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", this.apiKey);
        }
        
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        }

        using HttpResponseMessage response = await this.httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await foreach (SseItem<string> item in SseParser.Create(stream).EnumerateAsync(cancellationToken))
        {
            yield return item;
        }
    }

    /// <summary>
    /// Resolves an endpoint against the base URI and rejects a different origin or embedded user information.
    /// </summary>
    internal Uri ResolveEndpoint(string endpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        if (!Uri.TryCreate(this.baseUri, endpoint, out Uri? uri) ||
            uri.Scheme != this.baseUri.Scheme ||
            uri.Host != this.baseUri.Host ||
            uri.Port != this.baseUri.Port ||
            uri.UserInfo.Length != 0)
        {
            throw new ArgumentException("The endpoint must resolve to the base URI origin without user information.", nameof(endpoint));
        }

        return uri;
    }
}

/// <summary>
/// Contains a deserialized response value and the original response JSON.
/// </summary>
/// <param name="Value">The deserialized response value.</param>
/// <param name="Json">The original response JSON text.</param>
/// <param name="Status">The HTTP status code.</param>/>
public sealed record JsonResponse<TResponse>(TResponse Value, string Json, HttpStatusCode Status);