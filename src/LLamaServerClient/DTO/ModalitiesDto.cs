using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

internal sealed class ModalitiesDto
{
    [JsonPropertyName("vision")]
    public bool Vision { get; set; }

    [JsonPropertyName("video")]
    public bool Video { get; set; }

    [JsonPropertyName("audio")]
    public bool Audio { get; set; }

    [JsonPropertyName("decisions")]
    public bool Decisions { get; set; }
}