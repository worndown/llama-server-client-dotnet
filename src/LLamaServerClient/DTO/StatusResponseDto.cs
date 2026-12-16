namespace LLamaServerClient.DTO;

using System.Text.Json.Serialization;

internal class StatusResponseDto
{
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("error")]
    public ErrorDto? Error { get; set; }
}
