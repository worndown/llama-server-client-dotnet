using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

/// <summary>
/// Contains one result from the native /embedding response array.
/// </summary>
internal sealed class EmbeddingResultDto
{
    /// <summary>
    /// The zero-based index of the corresponding request content.
    /// </summary>
    [JsonPropertyName("index")]
    [JsonRequired]
    public int Index { get; set; }

    /// <summary>
    /// All pooled or per-token embedding vectors returned for this input.
    /// </summary>
    [JsonPropertyName("embedding")]
    [JsonRequired]
    public float[][] Embedding { get; set; } = [];
}
