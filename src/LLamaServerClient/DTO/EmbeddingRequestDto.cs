using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

/// <summary>
/// Contains the native /embedding request body.
/// </summary>
internal sealed class EmbeddingRequestDto
{
    /// <summary>
    /// The model identity used to route the request.
    /// </summary>
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// A text string or multimodal object for one input, or an array of those values for a batch.
    /// </summary>
    [JsonPropertyName("content")]
    public object Content { get; set; } = string.Empty;

    /// <summary>
    /// The optional normalization performed by the server; omitted to retain its configured default.
    /// </summary>
    [JsonPropertyName("embd_normalize")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Normalization { get; set; }
}

/// <summary>
/// Contains ordered text and media for one native embedding input.
/// </summary>
internal sealed class EmbeddingMultimodalContentDto
{
    /// <summary>
    /// Text with the current media marker inserted once per media payload.
    /// </summary>
    [JsonPropertyName("prompt_string")]
    public string PromptString { get; set; } = string.Empty;

    /// <summary>
    /// Raw base64 media payloads in the same order as their prompt markers.
    /// </summary>
    [JsonPropertyName("multimodal_data")]
    public string[] MultimodalData { get; set; } = [];
}
