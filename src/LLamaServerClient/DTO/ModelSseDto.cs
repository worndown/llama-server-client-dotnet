namespace LLamaServerClient.DTO;

using System.Text.Json;
using System.Text.Json.Serialization;

[JsonConverter(typeof(ModelEventJsonConverter))]
internal sealed record ModelEventDto
{
    [JsonPropertyName("model")]
    public required string Model { get; init; }

    [JsonPropertyName("event")]
    public required string Event { get; init; }

    [JsonPropertyName("data")]
    public required ModelEventDataDto Data { get; init; }
}

internal abstract record ModelEventDataDto
{
    [JsonPropertyName("status")]
    public required string Status { get; init; }
}

internal sealed record LoadingDataDto : ModelEventDataDto
{
    [JsonPropertyName("progress")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LoadingProgressDto? Progress { get; init; }
}

internal sealed record LoadingProgressDto
{
    // Present on a stage-start notification
    [JsonPropertyName("stage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Stage { get; init; }

    // Present on progress updates
    [JsonPropertyName("stages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Stages { get; init; }

    [JsonPropertyName("current")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Current { get; init; }

    [JsonPropertyName("value")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Value { get; init; }
}

internal sealed record LoadedDataDto : ModelEventDataDto
{
    [JsonPropertyName("info")]
    public required ModelInfoDto Info { get; init; }

    [JsonPropertyName("memory")]
    public required ModelMemoryDto Memory { get; init; }
}

internal sealed record UnloadedDataDto : ModelEventDataDto
{
    [JsonPropertyName("exit_code")]
    public required int ExitCode { get; init; }
}

// Forward-compatible fallback for statuses
internal sealed record UnknownDataDto : ModelEventDataDto
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> AdditionalProperties { get; init; } = new();
}

internal sealed record ModelInfoDto
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }
    
    [JsonPropertyName("aliases")]
    public required string[] Aliases { get; init; }
    
    [JsonPropertyName("tags")]
    public required string[] Tags { get; init; }
    
    [JsonPropertyName("object")]
    public required string Object { get; init; }

    [JsonPropertyName("architecture")]
    public required ModelArchitectureDto Architecture { get; init; }

    [JsonPropertyName("created")]
    public required long Created { get; init; }
    
    [JsonPropertyName("owned_by")]
    public required string OwnedBy { get; init; }
    
    [JsonPropertyName("meta")]
    public required ModelMetadataDto Meta { get; init; }
}

internal sealed record ModelArchitectureDto
{
    [JsonPropertyName("input_modalities")]
    public required string[] InputModalities { get; init; }

    [JsonPropertyName("output_modalities")]
    public required string[] OutputModalities { get; init; }
}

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

internal sealed record ModelMemoryDto
{
    [JsonPropertyName("n_ctx")]
    public required int ContextSize { get; init; }

    [JsonPropertyName("devices")]
    public required DeviceMemoryDto[] Devices { get; init; }
}

internal sealed record DeviceMemoryDto
{
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }
    
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    // Memory quantities are bytes and can exceed Int32.MaxValue.
    [JsonPropertyName("model")]
    public required long ModelBytes { get; init; }
    
    [JsonPropertyName("context")]
    public required long ContextBytes { get; init; }
    
    [JsonPropertyName("compute")]
    public required long ComputeBytes { get; init; }

    // Absent from the host entry in the supplied example.
    [JsonPropertyName("total")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? TotalBytes { get; init; }

    [JsonPropertyName("free")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? FreeBytes { get; init; }
}