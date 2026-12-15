using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

internal sealed class ModelsResponseDto
{
    [JsonPropertyName("data")]
    public List<ModelDto> Data { get; set; } = [];
}

internal sealed class ModelDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("aliases")]
    public List<string>? Aliases { get; set; }

    [JsonPropertyName("tags")]
    public List<string>? Tags { get; set; }

    [JsonPropertyName("object")]
    public string? Object { get; set; }

    [JsonPropertyName("owned_by")]
    public string? OwnedBy { get; set; }

    [JsonPropertyName("created")]
    public long? Created { get; set; }

    [JsonPropertyName("status")]
    public ModelStatusDto? Status { get; set; }

    [JsonPropertyName("architecture")]
    public ModelArchitectureDto? Architecture { get; set; }

    [JsonPropertyName("meta")]
    public ModelMetaDto? Meta { get; set; }

    [JsonPropertyName("source")]
    public string? Source { get; set; }

    [JsonPropertyName("can_remove")]
    public bool? CanRemove { get; set; }

    [JsonPropertyName("context_length")]
    public int? ContextLength { get; set; }
}

internal sealed class ModelStatusDto
{
    [JsonPropertyName("value")]
    public string? Value { get; set; }

    [JsonPropertyName("args")]
    public List<string>? Args { get; set; }

    [JsonPropertyName("preset")]
    public string? Preset { get; set; }
}

internal sealed class ModelArchitectureDto
{
    [JsonPropertyName("input_modalities")]
    public List<string>? InputModalities { get; set; }

    [JsonPropertyName("output_modalities")]
    public List<string>? OutputModalities { get; set; }
}

internal sealed class ModelMetaDto
{
    [JsonPropertyName("vocab_type")]
    public int VocabType { get; set; }

    [JsonPropertyName("n_vocab")]
    public int NVocab { get; set; }

    [JsonPropertyName("n_ctx")]
    public int NCtx { get; set; }

    [JsonPropertyName("n_ctx_train")]
    public int NCtxTrain { get; set; }

    [JsonPropertyName("n_embd")]
    public int NEmbd { get; set; }

    [JsonPropertyName("n_params")]
    public long NParams { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("ftype")]
    public string FType { get; set; } = string.Empty;
}