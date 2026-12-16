namespace LLamaServerClient.DTO;

using System.Text.Json.Serialization;

internal class ErrorResponseDto
{
    [JsonPropertyName("error")]
    public ErrorDto Error { get; set; } = new();
}
