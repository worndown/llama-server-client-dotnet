using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

/// <summary>
/// Contains models returned by the /models endpoint.
/// </summary>
internal sealed class ModelsResponseDto
{
    /// <summary>
    /// The models listed by the server.
    /// </summary>
    [JsonPropertyName("data")]
    [JsonRequired]
    public List<ModelDto> Data { get; set; } = [];
}

/// <summary>
/// Contains a model's identity, lifecycle status, and available metadata.
/// </summary>
internal sealed class ModelDto
{
    private ModelStatusDto status = new();

    /// <summary>
    /// Distinguishes a single-model listing without status from an explicit status object.
    /// </summary>
    [JsonIgnore]
    internal bool HasStatus { get; private set; }

    /// <summary>
    /// The model identity used in server requests.
    /// </summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// The alternative names reported for the model.
    /// </summary>
    [JsonPropertyName("aliases")]
    public List<string> Aliases { get; set; } = [];

    /// <summary>
    /// The tags assigned to the model.
    /// </summary>
    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// The object type reported by the API.
    /// </summary>
    [JsonPropertyName("object")]
    public string Object { get; set; } = string.Empty;

    /// <summary>
    /// The owner reported by the API.
    /// </summary>
    [JsonPropertyName("owned_by")]
    public string OwnedBy { get; set; } = string.Empty;

    /// <summary>
    /// The creation timestamp in Unix seconds, when available.
    /// </summary>
    [JsonPropertyName("created")]
    public long? Created { get; set; }

    /// <summary>
    /// The model's reported lifecycle status and launch arguments.
    /// </summary>
    [JsonPropertyName("status")]
    public ModelStatusDto Status
    {
        get => this.status;
        set
        {
            this.status = value;
            this.HasStatus = true;
        }
    }

    /// <summary>
    /// The model's reported input and output modalities.
    /// </summary>
    [JsonPropertyName("architecture")]
    public ModelArchitectureDto Architecture { get; set; } = new();

    /// <summary>
    /// The model metadata, when available.
    /// </summary>
    [JsonPropertyName("meta")]
    public ModelMetadataDto? Metadata { get; set; }

    /// <summary>
    /// The model source reported by the server, when available.
    /// </summary>
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    /// <summary>
    /// Whether the server permits removing the model, when reported.
    /// </summary>
    [JsonPropertyName("can_remove")]
    public bool? CanRemove { get; set; }

    /// <summary>
    /// The model context length in tokens, when reported.
    /// </summary>
    [JsonPropertyName("context_length")]
    public int? ContextLength { get; set; }
}

/// <summary>
/// Contains a model lifecycle status and server launch arguments.
/// </summary>
internal sealed class ModelStatusDto
{
    /// <summary>
    /// The lifecycle status name.
    /// </summary>
    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;

    /// <summary>
    /// The model's server launch arguments.
    /// </summary>
    [JsonPropertyName("args")]
    public List<string> Args { get; set; } = [];
}