using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

/// <summary>
/// Contains the native Jina-format /reranking response envelope.
/// </summary>
internal sealed class RerankingResponseDto
{
    /// <summary>
    /// The model identity returned by the server.
    /// </summary>
    [JsonPropertyName("model")]
    [JsonRequired]
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// The response object type, which must be list.
    /// </summary>
    [JsonPropertyName("object")]
    [JsonRequired]
    public string Object { get; set; } = string.Empty;

    /// <summary>
    /// Token usage across all scored query/document pairs.
    /// </summary>
    [JsonPropertyName("usage")]
    [JsonRequired]
    public RerankingUsageDto Usage { get; set; } = new();

    /// <summary>
    /// Results in descending score order, with indices referring to original documents.
    /// </summary>
    [JsonPropertyName("results")]
    [JsonRequired]
    public RerankingResultDto[] Results { get; set; } = [];
}

/// <summary>
/// Contains token usage from the native reranking response.
/// </summary>
internal sealed class RerankingUsageDto
{
    /// <summary>
    /// Prompt tokens across all scored pairs, including those omitted from results.
    /// </summary>
    [JsonPropertyName("prompt_tokens")]
    [JsonRequired]
    public int PromptTokens { get; set; }

    /// <summary>
    /// Total tokens reported by the server, preserved independently of prompt tokens.
    /// </summary>
    [JsonPropertyName("total_tokens")]
    [JsonRequired]
    public int TotalTokens { get; set; }
}

/// <summary>
/// Contains one ranked result from the native reranking response.
/// </summary>
internal sealed class RerankingResultDto
{
    /// <summary>
    /// The zero-based index of the corresponding request document.
    /// </summary>
    [JsonPropertyName("index")]
    [JsonRequired]
    public int Index { get; set; }

    /// <summary>
    /// The finite model score, which may be outside the interval from zero to one.
    /// </summary>
    [JsonPropertyName("relevance_score")]
    [JsonRequired]
    public double RelevanceScore { get; set; }
}
