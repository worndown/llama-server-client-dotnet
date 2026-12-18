using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

internal sealed record ModelArchitectureDto
{
    [JsonPropertyName("input_modalities")]
    public string[] InputModalities { get; init; } = [];

    [JsonPropertyName("output_modalities")]
    public string[] OutputModalities { get; init; } = [];
}