namespace LLamaServerClient.Server;

/// <summary>
/// Configures a connection to an externally hosted llama-server.
/// </summary>
public sealed class ConnectionParameters
{
    /// <summary>
    /// Gets the absolute HTTP or HTTPS base URI without embedded user information.
    /// </summary>
    public required Uri BaseUri { get; init; }

    /// <summary>
    /// Gets the optional API key used for bearer authentication at the configured origin.
    /// </summary>
    public string? ApiKey { get; init; }

    /// <summary>
    /// Gets the HTTPS certificate trust policy, or null to use system trust.
    /// </summary>
    /// <remarks>Cannot be combined with <see cref="HttpClient"/> or an HTTP endpoint.</remarks>
    public ServerCertificateTrust? ServerTrust { get; init; }

    /// <summary>
    /// Gets a caller-owned HTTP client, or null to create an SDK-owned transport.
    /// </summary>
    /// <remarks>
    /// The caller configures certificate validation and remains responsible for disposal.
    /// The SDK does not change the supplied client's transport settings.
    /// </remarks>
    public HttpClient? HttpClient { get; init; }
}