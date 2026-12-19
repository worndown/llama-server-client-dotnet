namespace LLamaServerClient.DTO;

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// Contains a supported lifecycle, registry, or discovery event.
/// </summary>
[JsonConverter(typeof(ModelEventJsonConverter))]
internal sealed record ModelEventDto
{
    /// <summary>
    /// The model identity targeted by the event.
    /// </summary>
    [JsonPropertyName("model")]
    public string Model { get; init; } = string.Empty;

    /// <summary>
    /// The event discriminator, such as model_status or status_change.
    /// </summary>
    [JsonPropertyName("event")]
    public required string Event { get; init; }

    /// <summary>
    /// The lifecycle payload selected by status, or null for registry and discovery events.
    /// </summary>
    [JsonPropertyName("data")]
    public ModelEventDataDto? Data { get; init; }
}

/// <summary>
/// Provides the status shared by model lifecycle payloads.
/// </summary>
internal abstract record ModelEventDataDto
{
    /// <summary>
    /// The lifecycle status name reported by the server.
    /// </summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }
}

/// <summary>
/// Contains a loading transition and optional progress details.
/// </summary>
internal sealed record LoadingDataDto : ModelEventDataDto
{
    /// <summary>
    /// The loading progress details, when provided.
    /// </summary>
    [JsonPropertyName("progress")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LoadingProgressDto? Progress { get; init; }
}

/// <summary>
/// Contains loading stages and progress reported by the server.
/// </summary>
internal sealed record LoadingProgressDto
{
    /// <summary>
    /// The stage being started, when this is a stage-start notification.
    /// </summary>
    [JsonPropertyName("stage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Stage { get; init; }

    /// <summary>
    /// The loading stages reported by a progress update.
    /// </summary>
    [JsonPropertyName("stages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Stages { get; init; }

    /// <summary>
    /// The current stage reported by a progress update.
    /// </summary>
    [JsonPropertyName("current")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Current { get; init; }

    /// <summary>
    /// The reported progress fraction, when available.
    /// </summary>
    [JsonPropertyName("value")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Value { get; init; }
}

/// <summary>
/// Contains a loaded transition with optional model and memory information.
/// </summary>
internal sealed record LoadedDataDto : ModelEventDataDto
{
    /// <summary>
    /// The model information, which may be omitted on wakeup.
    /// </summary>
    [JsonPropertyName("info")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModelInfoDto? Info { get; init; }

    /// <summary>
    /// The model memory usage, when provided.
    /// </summary>
    [JsonPropertyName("memory")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModelMemoryDto? Memory { get; init; }
}

/// <summary>
/// Contains an unloaded transition and the model process exit code.
/// </summary>
internal sealed record UnloadedDataDto : ModelEventDataDto
{
    /// <summary>
    /// The model process exit code reported on unloading.
    /// </summary>
    [JsonPropertyName("exit_code")]
    public required int ExitCode { get; init; }
}

/// <summary>
/// Preserves payload fields for unrecognized lifecycle statuses.
/// </summary>
internal sealed record UnknownDataDto : ModelEventDataDto
{
    /// <summary>
    /// The payload fields other than status.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement> AdditionalProperties { get; init; } = new();
}

/// <summary>
/// Contains a transition to a resident, sleeping model.
/// </summary>
internal sealed record SleepingDataDto : ModelEventDataDto;

/// <summary>
/// Contains a downloading transition.
/// </summary>
internal sealed record DownloadingDataDto : ModelEventDataDto;

/// <summary>
/// Contains a stopped model with an incomplete download.
/// </summary>
internal sealed record IncompleteDataDto : ModelEventDataDto;

/// <summary>
/// Contains model identity and metadata supplied by a loaded event.
/// </summary>
internal sealed record ModelInfoDto
{
    /// <summary>
    /// The model identity reported by the server.
    /// </summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }
    
    /// <summary>
    /// The model's alternative names.
    /// </summary>
    [JsonPropertyName("aliases")]
    public required string[] Aliases { get; init; }
    
    /// <summary>
    /// The tags assigned to the model.
    /// </summary>
    [JsonPropertyName("tags")]
    public required string[] Tags { get; init; }
    
    /// <summary>
    /// The object type reported by the API.
    /// </summary>
    [JsonPropertyName("object")]
    public required string Object { get; init; }

    /// <summary>
    /// The model's reported input and output modalities.
    /// </summary>
    [JsonPropertyName("architecture")]
    public required ModelArchitectureDto Architecture { get; init; }

    /// <summary>
    /// The creation timestamp in Unix seconds.
    /// </summary>
    [JsonPropertyName("created")]
    public required long Created { get; init; }
    
    /// <summary>
    /// The owner reported by the API.
    /// </summary>
    [JsonPropertyName("owned_by")]
    public required string OwnedBy { get; init; }
    
    /// <summary>
    /// The model's vocabulary, context, size, and quantization metadata.
    /// </summary>
    [JsonPropertyName("meta")]
    public required ModelMetadataDto Meta { get; init; }
}

/// <summary>
/// Contains model context size and memory usage by device.
/// </summary>
internal sealed record ModelMemoryDto
{
    /// <summary>
    /// The runtime context size in tokens.
    /// </summary>
    [JsonPropertyName("n_ctx")]
    public required int ContextSize { get; init; }

    /// <summary>
    /// The memory usage entries for host and accelerator devices.
    /// </summary>
    [JsonPropertyName("devices")]
    public required DeviceMemoryDto[] Devices { get; init; }
}

/// <summary>
/// Contains a device's model memory usage in bytes.
/// </summary>
internal sealed record DeviceMemoryDto
{
    /// <summary>
    /// The device kind, such as host or accelerator.
    /// </summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }
    
    /// <summary>
    /// The device name reported by the server.
    /// </summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>
    /// The bytes used for model weights on this device.
    /// </summary>
    [JsonPropertyName("model")]
    public required long ModelBytes { get; init; }
    
    /// <summary>
    /// The bytes used for context storage on this device.
    /// </summary>
    [JsonPropertyName("context")]
    public required long ContextBytes { get; init; }
    
    /// <summary>
    /// The bytes used for compute buffers on this device.
    /// </summary>
    [JsonPropertyName("compute")]
    public required long ComputeBytes { get; init; }

    /// <summary>
    /// The device's total memory in bytes, when reported.
    /// </summary>
    [JsonPropertyName("total")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? TotalBytes { get; init; }

    /// <summary>
    /// The device's free memory in bytes, when reported.
    /// </summary>
    [JsonPropertyName("free")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? FreeBytes { get; init; }
}
