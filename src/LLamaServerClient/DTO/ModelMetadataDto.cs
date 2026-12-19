using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

/// <summary>
/// Contains vocabulary, context, size, and quantization metadata.
/// </summary>
internal sealed record ModelMetadataDto
{
    /// <summary>
    /// The numeric vocabulary type reported by llama.cpp.
    /// </summary>
    [JsonPropertyName("vocab_type")]
    public required int VocabType { get; init; }
    
    /// <summary>
    /// The number of tokens in the vocabulary.
    /// </summary>
    [JsonPropertyName("n_vocab")]
    public required int VocabSize { get; init; }
    
    /// <summary>
    /// The effective context size in tokens.
    /// </summary>
    [JsonPropertyName("n_ctx")]
    public required int ContextSize { get; init; }
    
    /// <summary>
    /// The training context size in tokens.
    /// </summary>
    [JsonPropertyName("n_ctx_train")]
    public required int MaxContextSize { get; init; }
    
    /// <summary>
    /// The number of embedding dimensions.
    /// </summary>
    [JsonPropertyName("n_embd")]
    public required int EmbeddingDimensions { get; init; }
    
    /// <summary>
    /// The total model parameter count.
    /// </summary>
    [JsonPropertyName("n_params")]
    public required long TotalParameters { get; init; }
    
    /// <summary>
    /// The model size in bytes.
    /// </summary>
    [JsonPropertyName("size")]
    public required long Size { get; init; }
    
    /// <summary>
    /// The model's quantization or file type.
    /// </summary>
    [JsonPropertyName("ftype")]
    public required string FType { get; init; }
}
