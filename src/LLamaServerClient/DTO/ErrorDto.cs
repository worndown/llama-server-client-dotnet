namespace LLamaServerClient.DTO;

using System.Text.Json.Serialization;

/// <summary>
/// Contains server error details returned in a JSON response.
/// </summary>
internal class ErrorDto
{
    /// <summary>
    /// The server error code.
    /// </summary>
    [JsonPropertyName("code")]
    public int Code { get; set; }

    /// <summary>
    /// The server error message.
    /// </summary>
    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// The server error category.
    /// </summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;
}
