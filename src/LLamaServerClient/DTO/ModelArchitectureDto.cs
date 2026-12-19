using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

/// <summary>
/// Lists input and output modalities reported for a model.
/// </summary>
internal sealed record ModelArchitectureDto
{
    /// <summary>
    /// The input modality names reported by the server.
    /// </summary>
    [JsonPropertyName("input_modalities")]
    public string[] InputModalities { get; init; } = [];

    /// <summary>
    /// The output modality names reported by the server.
    /// </summary>
    [JsonPropertyName("output_modalities")]
    public string[] OutputModalities { get; init; } = [];
}
