using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

/// <summary>
/// Reports additional input modalities supported by the model.
/// </summary>
internal sealed class ModalitiesDto
{
    /// <summary>
    /// Whether the model accepts image inputs.
    /// </summary>
    [JsonPropertyName("vision")]
    public bool Vision { get; set; }

    /// <summary>
    /// Whether the model accepts video inputs.
    /// </summary>
    [JsonPropertyName("video")]
    public bool Video { get; set; }

    /// <summary>
    /// Whether the model accepts audio inputs.
    /// </summary>
    [JsonPropertyName("audio")]
    public bool Audio { get; set; }

    /// <summary>
    /// Whether the model supports the server's decisions modality.
    /// </summary>
    [JsonPropertyName("decisions")]
    public bool Decisions { get; set; }
}
