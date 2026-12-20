using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

/// <summary>
/// Contains the native Jina-format /reranking request body.
/// </summary>
internal sealed class RerankingRequestDto
{
    /// <summary>
    /// The model identity used to route the request.
    /// </summary>
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// A text string or image-bearing object compared against every document.
    /// </summary>
    [JsonPropertyName("query")]
    public object Query { get; set; } = string.Empty;

    /// <summary>
    /// Text strings and image-bearing objects in original document order.
    /// </summary>
    [JsonPropertyName("documents")]
    public object[] Documents { get; set; } = [];

    /// <summary>
    /// The optional result limit; omitted to retain the server's default.
    /// </summary>
    [JsonPropertyName("top_n")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TopN { get; set; }
}

/// <summary>
/// Contains optional text followed by images for one native reranking input.
/// </summary>
internal sealed class RerankingMultimodalContentDto
{
    /// <summary>
    /// The supplied text, omitted when absent. The server inserts media markers.
    /// </summary>
    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }

    /// <summary>
    /// Raw base64 image payloads in their supplied order, including for one image.
    /// </summary>
    [JsonPropertyName("image")]
    public string[] Images { get; set; } = [];
}
