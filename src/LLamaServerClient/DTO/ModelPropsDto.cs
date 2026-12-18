using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

internal class ModelPropsDto
{
    [JsonPropertyName("default_generation_settings")]
    public GenerationSettingsDto DefaultGenerationSettings { get; set; } = new();

    [JsonPropertyName("total_slots")]
    public int TotalSlots { get; set; }

    [JsonPropertyName("model_alias")]
    public string ModelAlias { get; set; } = string.Empty;

    [JsonPropertyName("model_ftype")]
    public string ModelFtype { get; set; } = string.Empty;

    [JsonPropertyName("model_path")]
    public string ModelPath { get; set; } = string.Empty;

    [JsonPropertyName("modalities")]
    public ModalitiesDto Modalities { get; set; } = new();

    [JsonPropertyName("media_marker")]
    public string MediaMarker { get; set; } = string.Empty;

    [JsonPropertyName("endpoint_slots")]
    public bool EndpointSlots { get; set; }

    [JsonPropertyName("endpoint_props")]
    public bool EndpointProps { get; set; }

    [JsonPropertyName("endpoint_metrics")]
    public bool EndpointMetrics { get; set; }

    [JsonPropertyName("ui")]
    public bool Ui { get; set; }

    [JsonPropertyName("ui_settings")]
    public Dictionary<string, JsonElement>? UiSettings { get; set; }

    [JsonPropertyName("chat_template")]
    public string ChatTemplate { get; set; } = string.Empty;

    [JsonPropertyName("chat_template_caps")]
    public ChatTemplateCapabilitiesDto ChatTemplateCaps { get; set; } = new();

    [JsonPropertyName("bos_token")]
    public string BosToken { get; set; } = string.Empty;

    [JsonPropertyName("eos_token")]
    public string EosToken { get; set; } = string.Empty;

    [JsonPropertyName("build_info")]
    public string BuildInfo { get; set; } = string.Empty;

    [JsonPropertyName("is_sleeping")]
    public bool IsSleeping { get; set; }

    [JsonPropertyName("cors_proxy_enabled")]
    public bool CorsProxyEnabled { get; set; }

    [JsonPropertyName("ui_agent")]
    public bool UiAgent { get; set; }

    [JsonPropertyName("error")]
    public ErrorDto? Error { get; set; }
}
