using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

internal sealed class ModelsResponseDto
{
    [JsonPropertyName("data")]
    [JsonRequired]
    public List<ModelDto> Data { get; set; } = [];
}

internal sealed class ModelDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("aliases")]
    public List<string> Aliases { get; set; } = [];

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = [];

    [JsonPropertyName("object")]
    public string Object { get; set; } = string.Empty;

    [JsonPropertyName("owned_by")]
    public string OwnedBy { get; set; } = string.Empty;

    [JsonPropertyName("created")]
    public long? Created { get; set; }

    [JsonPropertyName("status")]
    public ModelStatusDto Status { get; set; } = new();

    [JsonPropertyName("architecture")]
    public ModelArchitectureDto Architecture { get; set; } = new();

    [JsonPropertyName("meta")]
    public ModelMetadataDto? Metadata { get; set; }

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
    public string Value { get; set; } = string.Empty;

    [JsonPropertyName("args")]
    public List<string> Args { get; set; } = [];
}
