namespace LLamaServerClient.DTO;

using System.Text.Json.Serialization;

/// <summary>
/// Describes features supported by the model's chat template.
/// </summary>
internal sealed class ChatTemplateCapabilitiesDto
{
    /// <summary>
    /// Whether tool arguments can be supplied as JSON objects.
    /// </summary>
    [JsonPropertyName("supports_object_arguments")]
    public bool SupportsObjectArguments { get; set; }

    /// <summary>
    /// Whether a message can contain multiple tool calls.
    /// </summary>
    [JsonPropertyName("supports_parallel_tool_calls")]
    public bool SupportsParallelToolCalls { get; set; }

    /// <summary>
    /// Whether reasoning can be preserved in the conversation.
    /// </summary>
    [JsonPropertyName("supports_preserve_reasoning")]
    public bool SupportsPreserveReasoning { get; set; }

    /// <summary>
    /// Whether the template supports selecting a reasoning effort.
    /// </summary>
    [JsonPropertyName("supports_reasoning_effort")]
    public bool SupportsReasoningEffort { get; set; }

    /// <summary>
    /// Whether message content can be supplied as a plain string.
    /// </summary>
    [JsonPropertyName("supports_string_content")]
    public bool SupportsStringContent { get; set; }

    /// <summary>
    /// Whether the template supports system messages.
    /// </summary>
    [JsonPropertyName("supports_system_role")]
    public bool SupportsSystemRole { get; set; }

    /// <summary>
    /// Whether the template supports tool call messages.
    /// </summary>
    [JsonPropertyName("supports_tool_calls")]
    public bool SupportsToolCalls { get; set; }

    /// <summary>
    /// Whether the template accepts tool definitions.
    /// </summary>
    [JsonPropertyName("supports_tools")]
    public bool SupportsTools { get; set; }

    /// <summary>
    /// Whether message content can contain typed parts.
    /// </summary>
    [JsonPropertyName("supports_typed_content")]
    public bool SupportsTypedContent { get; set; }

    /// <summary>
    /// The reasoning effort levels accepted by the template.
    /// </summary>
    [JsonPropertyName("reasoning_effort_levels")]
    public List<string> ReasoningEffortLevels { get; set; } = [];

    /// <summary>
    /// The reasoning effort levels rejected by the template.
    /// </summary>
    [JsonPropertyName("reasoning_effort_rejected")]
    public List<string> ReasoningEffortRejected { get; set; } = [];
}
