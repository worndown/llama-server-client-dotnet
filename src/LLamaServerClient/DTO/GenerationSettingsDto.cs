namespace LLamaServerClient.DTO;

using System.Text.Json.Serialization;

/// <summary>
/// Contains default generation parameters and runtime context size.
/// </summary>
internal class GenerationSettingsDto
{
    /// <summary>
    /// The default generation and sampling parameters.
    /// </summary>
    [JsonPropertyName("params")]
    public GenerationParametersDto Params { get; set; } = new();

    /// <summary>
    /// The runtime context size in tokens.
    /// </summary>
    [JsonPropertyName("n_ctx")]
    public int ContextSize { get; set; }
}

