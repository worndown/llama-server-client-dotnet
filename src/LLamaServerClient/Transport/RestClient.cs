using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using LLamaServerClient.Server;

namespace LLamaServerClient.Transport;

/// <summary>
/// Contains a deserialized response value and HTTP status code.
/// </summary>
/// <typeparam name="TResponse">The deserialized response type.</typeparam>
/// <param name="Value">The response value, or its default for a tolerated HTTP error.</param>
/// <param name="Status">The HTTP status code.</param>
internal sealed record Response<TResponse>(TResponse Value, HttpStatusCode Status);

/// <summary>
/// Contains optional server error details from an unsuccessful HTTP response.
/// </summary>
/// <param name="Code">The server error code, when available.</param>
/// <param name="Message">The server error message, when available.</param>
internal sealed record ServerError(int? Code, string? Message);

/// <summary>
/// Sends authenticated REST requests and deserializes JSON responses.
/// </summary>
internal sealed class RestClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string? apiKey;
    private readonly Uri baseUri;
    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly X509Certificate2? trustCertificate;
    private bool disposed;

    /// <summary>
    /// Initializes an authenticated REST client, using the supplied HTTP client or creating an owned client.
    /// </summary>
    public RestClient(Uri baseUri, string? apiKey, HttpClient? httpClient = null, ServerCertificateTrust? serverTrust = null)
        : this(baseUri, apiKey, httpClient, serverTrust, handler: null)
    {
    }

    /// <summary>
    /// Injects a controlled transport with explicit ownership for lifetime tests.
    /// </summary>
    internal RestClient(Uri baseUri, string? apiKey, HttpClient httpClient, bool ownsHttpClient)
        : this(baseUri, apiKey, httpClient)
    {
        this.ownsHttpClient = ownsHttpClient;
    }

    private RestClient(Uri baseUri, string? apiKey, HttpClient? httpClient, ServerCertificateTrust? serverTrust, SocketsHttpHandler? handler)
    {
        ValidateBaseUri(baseUri);
        if (serverTrust is not null && baseUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("Server certificate trust requires an HTTPS endpoint.", nameof(serverTrust));
        }

        if (serverTrust is not null && httpClient is not null)
        {
            throw new ArgumentException("Server certificate trust cannot be combined with a supplied HTTP client.", nameof(serverTrust));
        }

        this.baseUri = baseUri;
        this.apiKey = apiKey;
        this.ownsHttpClient = httpClient is null;
        if (httpClient is not null)
        {
            this.httpClient = httpClient;
            return;
        }

        handler ??= new SocketsHttpHandler();
        try
        {
            if (baseUri.Scheme == Uri.UriSchemeHttps)
            {
                handler.AllowAutoRedirect = false;
            }

            X509RevocationMode revocationMode = handler.SslOptions.CertificateChainPolicy?.RevocationMode ??
                                                handler.SslOptions.CertificateRevocationCheckMode;
            handler.SslOptions.CertificateChainPolicy = null;
            handler.SslOptions.RemoteCertificateValidationCallback = null;
            handler.SslOptions.CertificateRevocationCheckMode = revocationMode;
            if (serverTrust is not null)
            {
                this.trustCertificate = serverTrust.CreateCertificate();
                X509ChainPolicy policy = new()
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    RevocationMode = revocationMode,
                    VerificationFlags = X509VerificationFlags.NoFlag
                };
                policy.CustomTrustStore.Add(this.trustCertificate);
                policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
                handler.SslOptions.CertificateChainPolicy = policy;
                handler.SslOptions.RemoteCertificateValidationCallback = serverTrust.MatchLeaf
                    ? (_, certificate, _, errors) => errors == SslPolicyErrors.None && certificate is not null && serverTrust.Matches(certificate)
                    : null;
            }

            this.httpClient = new HttpClient(handler, disposeHandler: true);
        }
        catch
        {
            handler.Dispose();
            this.trustCertificate?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gets the configured base URI without changing endpoint resolution.
    /// </summary>
    internal Uri BaseUri => this.baseUri;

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
            try
            {
                this.httpClient.Dispose();
            }
            finally
            {
                this.trustCertificate?.Dispose();
            }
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
    /// Sends an authenticated request and deserializes its JSON response.
    /// </summary>
    /// <remarks>HTTP errors throw when ensureSuccess is true.</remarks>
    public async Task<TResponse> SendAsync<TResponse>(
        HttpMethod method,
        string endpoint,
        object? body = null,
        bool ensureSuccess = true,
        CancellationToken cancellationToken = default)
    {
        return (await this.SendWithResponseAsync<TResponse>(method, endpoint, body, ensureSuccess, cancellationToken).ConfigureAwait(false)).Value;
    }

    /// <summary>
    /// Sends an authenticated request and returns the deserialized response and HTTP status.
    /// </summary>
    /// <remarks>
    /// When ensureSuccess is true, HTTP errors throw unless tolerateError accepts them; accepted errors return a default value.
    /// </remarks>
    public async Task<Response<TResponse>> SendWithResponseAsync<TResponse>(
        HttpMethod method,
        string endpoint,
        object? body = null,
        bool ensureSuccess = true,
        CancellationToken cancellationToken = default,
        Func<HttpStatusCode, ServerError?, bool>? tolerateError = null,
        bool authenticate = true,
        Func<HttpStatusCode, bool>? acceptStatus = null)
    {
        ObjectDisposedException.ThrowIf(this.disposed, this);
        ArgumentNullException.ThrowIfNull(method);
        cancellationToken.ThrowIfCancellationRequested();

        using HttpRequestMessage request = new(method, this.ResolveEndpoint(endpoint));
        if (authenticate && !string.IsNullOrEmpty(this.apiKey))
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

        if (acceptStatus is not null && !acceptStatus(response.StatusCode))
        {
            throw CreateHttpException(response, error: null);
        }

        if (ensureSuccess && !response.IsSuccessStatusCode)
        {
            ServerError? error = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
            if (tolerateError?.Invoke(response.StatusCode, error) == true)
            {
                return new Response<TResponse>(default!, response.StatusCode);
            }

            throw CreateHttpException(response, error);
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        TResponse? result = await JsonSerializer.DeserializeAsync<TResponse>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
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

        return new Response<TResponse>(result, response.StatusCode);
    }

    /// <summary>
    /// Opens an authenticated SSE request and verifies HTTP success before returning.
    /// </summary>
    /// <remarks>The caller must dispose the returned connection after reading stops.</remarks>
    public async Task<ServerEventConnection> OpenServerEventsAsync(
        HttpMethod method,
        string endpoint,
        object? body = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(this.disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        HttpRequestMessage request = new(method, this.ResolveEndpoint(endpoint));
        HttpResponseMessage? response = null;
        try
        {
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

            response = await this.httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                ServerError? error = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
                throw CreateHttpException(response, error);
            }

            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new ServerEventConnection(request, response, stream);
        }
        catch
        {
            response?.Dispose();
            request.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates an SDK-owned transport with connection routing configured before the first request.
    /// </summary>
    /// <remarks>The returned REST client owns the handler, HTTP client, and trust certificate.</remarks>
    internal static RestClient CreateOwned(Uri baseUri, string? apiKey, ServerCertificateTrust? serverTrust, SocketsHttpHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        try
        {
            return new RestClient(baseUri, apiKey, httpClient: null, serverTrust, handler);
        }
        catch
        {
            handler.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Requires an absolute HTTP or HTTPS URI without embedded user information.
    /// </summary>
    internal static void ValidateBaseUri(Uri baseUri)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        if (!baseUri.IsAbsoluteUri ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps) ||
            baseUri.UserInfo.Length != 0)
        {
            throw new ArgumentException("The base URI must be an absolute HTTP or HTTPS URI without user information.", nameof(baseUri));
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

    /// <summary>
    /// Reads server error details, returning null for malformed or missing error objects.
    /// </summary>
    private static async Task<ServerError?> ReadErrorAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            await using Stream stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("error", out JsonElement error) ||
                error.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            int? code = error.TryGetProperty("code", out JsonElement codeValue) &&
                        codeValue.ValueKind == JsonValueKind.Number &&
                        codeValue.TryGetInt32(out int number)
                ? number
                : null;

            string? message = error.TryGetProperty("message", out JsonElement messageValue) &&
                              messageValue.ValueKind == JsonValueKind.String
                ? messageValue.GetString()
                : null;

            return new ServerError(code, message);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Creates an HTTP exception retaining the status code and available server details.
    /// </summary>
    private static HttpRequestException CreateHttpException(HttpResponseMessage response, ServerError? error)
    {
        string message = $"HTTP/{(int)response.StatusCode} ({response.ReasonPhrase}).";
        if (error?.Code is { } code)
        {
            message += $" Server error code: {code}.";
        }

        if (!string.IsNullOrWhiteSpace(error?.Message))
        {
            message += $" {error.Message}";
        }

        return new HttpRequestException(message, null, response.StatusCode);
    }
}