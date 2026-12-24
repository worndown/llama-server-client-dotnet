using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

/// <summary>
/// Contains a status response and optional server error details.
/// </summary>
internal class StatusResponseDto
{
    /// <summary>
    /// The status name returned by the server.
    /// </summary>
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    /// <summary>
    /// The server error details, when present.
    /// </summary>
    [JsonPropertyName("error")]
    public ErrorDto? Error { get; set; }
}