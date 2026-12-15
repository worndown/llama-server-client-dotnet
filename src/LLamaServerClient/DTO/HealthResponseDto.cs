namespace LLamaServerClient.DTO;

using System.Text.Json.Serialization;

internal class HealthResponseDto
{
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("error")]
    public ErrorDto? Error { get; set; }
}
