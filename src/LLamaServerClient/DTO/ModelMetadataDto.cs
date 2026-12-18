using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

internal sealed record ModelMetadataDto
{
    [JsonPropertyName("vocab_type")]
    public required int VocabType { get; init; }
    
    [JsonPropertyName("n_vocab")]
    public required int VocabSize { get; init; }
    
    [JsonPropertyName("n_ctx")]
    public required int ContextSize { get; init; }
    
    [JsonPropertyName("n_ctx_train")]
    public required int MaxContextSize { get; init; }
    
    [JsonPropertyName("n_embd")]
    public required int EmbeddingDimensions { get; init; }
    
    [JsonPropertyName("n_params")]
    public required long TotalParameters { get; init; }
    
    [JsonPropertyName("size")]
    public required long Size { get; init; }
    
    [JsonPropertyName("ftype")]
    public required string FType { get; init; }
}