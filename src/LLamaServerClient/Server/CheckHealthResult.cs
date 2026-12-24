namespace LLamaServerClient.Server;

/// <summary>
/// Contains the outcome of a server health check.
/// </summary>
public class CheckHealthResult
{
    /// <summary>
    /// Whether the server passed the health check.
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// The server error code or HTTP status code on failure, when available; null on success.
    /// </summary>
    public int? Code { get; init; }

    /// <summary>
    /// Describes the health check failure; null on success.
    /// </summary>
    public string? Message { get; init; }
}