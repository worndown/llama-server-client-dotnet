using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

/// <summary>
/// Contains model settings and server features returned by /props.
/// </summary>
internal class ModelPropsDto
{
    /// <summary>
    /// The server's default generation settings.
    /// </summary>
    [JsonPropertyName("default_generation_settings")]
    public GenerationSettingsDto DefaultGenerationSettings { get; set; } = new();

    /// <summary>
    /// The number of parallel server slots.
    /// </summary>
    [JsonPropertyName("total_slots")]
    public int TotalSlots { get; set; }

    /// <summary>
    /// The model alias reported by the server.
    /// </summary>
    [JsonPropertyName("model_alias")]
    public string ModelAlias { get; set; } = string.Empty;

    /// <summary>
    /// The model's quantization or file type.
    /// </summary>
    [JsonPropertyName("model_ftype")]
    public string ModelFtype { get; set; } = string.Empty;

    /// <summary>
    /// The model file path on the server.
    /// </summary>
    [JsonPropertyName("model_path")]
    public string ModelPath { get; set; } = string.Empty;

    /// <summary>
    /// The additional input modalities supported by the model.
    /// </summary>
    [JsonPropertyName("modalities")]
    public ModalitiesDto Modalities { get; set; } = new();

    /// <summary>
    /// The placeholder marking multimodal inputs in a prompt.
    /// </summary>
    [JsonPropertyName("media_marker")]
    public string MediaMarker { get; set; } = string.Empty;

    /// <summary>
    /// Whether the slots endpoint is enabled.
    /// </summary>
    [JsonPropertyName("endpoint_slots")]
    public bool EndpointSlots { get; set; }

    /// <summary>
    /// Whether runtime property updates are enabled.
    /// </summary>
    [JsonPropertyName("endpoint_props")]
    public bool EndpointProps { get; set; }

    /// <summary>
    /// Whether the metrics endpoint is enabled.
    /// </summary>
    [JsonPropertyName("endpoint_metrics")]
    public bool EndpointMetrics { get; set; }

    /// <summary>
    /// Whether the server's web interface is enabled.
    /// </summary>
    [JsonPropertyName("ui")]
    public bool Ui { get; set; }

    /// <summary>
    /// The web interface settings, when provided.
    /// </summary>
    [JsonPropertyName("ui_settings")]
    public Dictionary<string, JsonElement>? UiSettings { get; set; }

    /// <summary>
    /// The chat template used to format model prompts.
    /// </summary>
    [JsonPropertyName("chat_template")]
    public string ChatTemplate { get; set; } = string.Empty;

    /// <summary>
    /// The features supported by the chat template.
    /// </summary>
    [JsonPropertyName("chat_template_caps")]
    public ChatTemplateCapabilitiesDto ChatTemplateCaps { get; set; } = new();

    /// <summary>
    /// The beginning-of-sequence token text.
    /// </summary>
    [JsonPropertyName("bos_token")]
    public string BosToken { get; set; } = string.Empty;

    /// <summary>
    /// The end-of-sequence token text.
    /// </summary>
    [JsonPropertyName("eos_token")]
    public string EosToken { get; set; } = string.Empty;

    /// <summary>
    /// The server's llama.cpp build information.
    /// </summary>
    [JsonPropertyName("build_info")]
    public string BuildInfo { get; set; } = string.Empty;

    /// <summary>
    /// Whether the model is currently sleeping.
    /// </summary>
    [JsonPropertyName("is_sleeping")]
    public bool IsSleeping { get; set; }

    /// <summary>
    /// Whether the server's CORS proxy is enabled.
    /// </summary>
    [JsonPropertyName("cors_proxy_enabled")]
    public bool CorsProxyEnabled { get; set; }

    /// <summary>
    /// Whether the web interface's agent mode is enabled.
    /// </summary>
    [JsonPropertyName("ui_agent")]
    public bool UiAgent { get; set; }

    /// <summary>
    /// The server error details, when present.
    /// </summary>
    [JsonPropertyName("error")]
    public ErrorDto? Error { get; set; }
}
