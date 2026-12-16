namespace LLamaServerClient.DTO;

using System.Text.Json.Serialization;

internal class SuccessResponseDto
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }
}

