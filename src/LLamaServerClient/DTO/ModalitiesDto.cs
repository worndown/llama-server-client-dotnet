using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

public sealed class ModalitiesDto
{
    [JsonPropertyName("vision")]
    public bool Vision { get; set; }

    [JsonPropertyName("video")]
    public bool Video { get; set; }

    [JsonPropertyName("audio")]
    public bool Audio { get; set; }
}