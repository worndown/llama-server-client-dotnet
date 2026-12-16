namespace LLamaServerClient.DTO;

using System.Text.Json.Serialization;

internal class GenerationSettingsDto
{
    [JsonPropertyName("params")]
    public GenerationParametersDto Params { get; set; } = new();

    [JsonPropertyName("n_ctx")]
    public int ContextSize { get; set; }
}

