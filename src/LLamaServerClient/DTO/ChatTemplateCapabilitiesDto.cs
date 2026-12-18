namespace LLamaServerClient.DTO;

using System.Text.Json.Serialization;

internal sealed class ChatTemplateCapabilitiesDto
{
    [JsonPropertyName("supports_object_arguments")]
    public bool SupportsObjectArguments { get; set; }

    [JsonPropertyName("supports_parallel_tool_calls")]
    public bool SupportsParallelToolCalls { get; set; }

    [JsonPropertyName("supports_preserve_reasoning")]
    public bool SupportsPreserveReasoning { get; set; }

    [JsonPropertyName("supports_reasoning_effort")]
    public bool SupportsReasoningEffort { get; set; }

    [JsonPropertyName("supports_string_content")]
    public bool SupportsStringContent { get; set; }

    [JsonPropertyName("supports_system_role")]
    public bool SupportsSystemRole { get; set; }

    [JsonPropertyName("supports_tool_calls")]
    public bool SupportsToolCalls { get; set; }

    [JsonPropertyName("supports_tools")]
    public bool SupportsTools { get; set; }

    [JsonPropertyName("supports_typed_content")]
    public bool SupportsTypedContent { get; set; }

    [JsonPropertyName("reasoning_effort_levels")]
    public List<string> ReasoningEffortLevels { get; set; } = new();

    [JsonPropertyName("reasoning_effort_rejected")]
    public List<string> ReasoningEffortRejected { get; set; } = new();
}