using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace LLamaServerClient.Chat;

/// <summary>
/// Snapshots caller inputs and builds independent /v1/chat/completions payloads.
/// </summary>
/// <remarks>
/// Create one builder per call before waiting for the model gate. Build the payload with the
/// input modalities captured by the request runner after acquiring that gate.
/// </remarks>
internal sealed class ChatCompletionRequestBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly JsonObject[] messages;
    private readonly string modelId;
    private readonly JsonObject options;
    private readonly bool streaming;
    private readonly ModelModalities usedModalities;

    /// <summary>
    /// Enumerates messages once and copies contents, typed options, and native JSON without modifying caller inputs.
    /// </summary>
    /// <param name="client">The chat client passed to the raw representation factory and used for model routing.</param>
    /// <param name="messages">The nonempty conversation to snapshot.</param>
    /// <param name="options">Typed and native options, or null to preserve server defaults.</param>
    /// <param name="streaming">Whether this call uses the streaming inference method.</param>
    /// <exception cref="ArgumentNullException">client or messages is null.</exception>
    /// <exception cref="ArgumentException">Messages or protected native fields are invalid.</exception>
    /// <exception cref="NotSupportedException">Content, typed options, or the raw representation is unsupported.</exception>
    internal ChatCompletionRequestBuilder(
        ChatCompletionModel client, IEnumerable<ChatMessage> messages, ChatOptions? options, bool streaming)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(messages);
        this.modelId = client.Id;
        this.streaming = streaming;
        this.ConversionContext = new ChatCompletionConversionContext(options?.Reasoning?.Output);

        List<JsonObject> snapshot = [];
        foreach (ChatMessage message in messages)
        {
            if (message is null)
            {
                throw new ArgumentException("Messages cannot contain null entries.", nameof(messages));
            }

            if (string.IsNullOrEmpty(message.Role.Value))
            {
                throw new ArgumentException("Messages must have nonempty roles.", nameof(messages));
            }

            this.usedModalities |= SnapshotMessage(message, snapshot);
        }

        if (snapshot.Count == 0)
        {
            throw new ArgumentException("Messages cannot be empty.", nameof(messages));
        }

        if (!string.IsNullOrEmpty(options?.Instructions))
        {
            snapshot.Insert(0, new JsonObject { ["role"] = ChatRole.System.Value, ["content"] = options.Instructions });
            this.usedModalities |= ModelModalities.Text;
        }

        this.messages = snapshot.ToArray();
        this.options = this.SnapshotOptions(client, options);
    }

    /// <summary>
    /// Gets the snapshotted response preferences shared by nonstreaming and streaming conversion.
    /// </summary>
    internal ChatCompletionConversionContext ConversionContext { get; }

    /// <summary>
    /// Converts the snapshot using current resident input modalities and applies adapter-controlled fields.
    /// </summary>
    /// <param name="inputModalities">Input modalities captured after acquiring the model gate.</param>
    /// <returns>An owned JSON payload that can be sent through the shared REST client.</returns>
    /// <exception cref="NotSupportedException">A used modality is absent from the captured model inputs.</exception>
    /// <exception cref="ArgumentException">Known streaming options have invalid JSON types.</exception>
    internal JsonObject Build(ModelModalities inputModalities)
    {
        ModelModalities unsupportedModalities = this.usedModalities & ~inputModalities;
        if (unsupportedModalities != ModelModalities.Unknown)
        {
            throw new NotSupportedException($"Model '{this.modelId}' does not support {unsupportedModalities} input.");
        }

        JsonObject payload = (JsonObject)this.options.DeepClone();
        JsonArray messages = [];
        foreach (JsonObject message in this.messages)
        {
            messages.Add(message.DeepClone());
        }

        payload["messages"] = messages;
        payload["model"] = this.modelId;
        payload["stream"] = this.streaming;
        if (this.streaming)
        {
            JsonObject streamOptions;
            if (payload["stream_options"] is null)
            {
                streamOptions = new JsonObject();
                payload["stream_options"] = streamOptions;
            }
            else if (payload["stream_options"] is JsonObject suppliedOptions)
            {
                streamOptions = suppliedOptions;
            }
            else
            {
                throw new ArgumentException("The stream_options field must be a JSON object.", "options");
            }

            if (!streamOptions.ContainsKey("include_usage"))
            {
                streamOptions["include_usage"] = true;
            }
            else if (streamOptions["include_usage"] is not JsonValue usage || !usage.TryGetValue<bool>(out _))
            {
                throw new ArgumentException("The stream_options.include_usage field must be a Boolean.", "options");
            }
        }

        return payload;
    }

    /// <summary>
    /// Copies ordered text/media, assistant reasoning, and calls and expands function results into separate tool messages.
    /// </summary>
    private static ModelModalities SnapshotMessage(ChatMessage message, List<JsonObject> snapshot)
    {
        StringBuilder text = new();
        StringBuilder reasoning = new();
        JsonArray parts = [];
        JsonArray calls = [];
        List<JsonObject> results = [];
        ModelModalities mediaModalities = ModelModalities.Unknown;
        bool hasText = false;
        bool pendingText = false;
        bool hasReasoning = false;
        foreach (AIContent content in message.Contents)
        {
            switch (content)
            {
                case null:
                    throw new ArgumentException("Message contents cannot contain null entries.", "messages");
                case TextContent textContent:
                    hasText = true;
                    pendingText = true;
                    text.Append(textContent.Text);
                    break;
                case DataContent dataContent:
                    JsonObject dataPart = ChatCompletionMediaConverter.Snapshot(dataContent, out ModelModalities dataModality);
                    AppendText();
                    parts.Add(dataPart);
                    mediaModalities |= dataModality;
                    break;
                case UriContent uriContent:
                    JsonObject uriPart = ChatCompletionMediaConverter.Snapshot(uriContent, out ModelModalities uriModality);
                    AppendText();
                    parts.Add(uriPart);
                    mediaModalities |= uriModality;
                    break;
                case TextReasoningContent reasoningContent:
                    if (message.Role != ChatRole.Assistant)
                    {
                        throw new ArgumentException("Reasoning content requires an assistant message.", "messages");
                    }

                    if (!string.IsNullOrEmpty(reasoningContent.ProtectedData))
                    {
                        throw new NotSupportedException("Protected reasoning data cannot be round-tripped by /v1/chat/completions.");
                    }

                    hasReasoning = true;
                    reasoning.Append(reasoningContent.Text);
                    break;
                case FunctionCallContent call:
                    if (message.Role != ChatRole.Assistant)
                    {
                        throw new ArgumentException("Function calls require an assistant message.", "messages");
                    }

                    ValidateIdentity(call.CallId, "Function call ID");
                    ValidateIdentity(call.Name, "Function name");
                    calls.Add(new JsonObject
                    {
                        ["id"] = call.CallId,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["arguments"] = call.Arguments is null ? "{}" : CopyValue(call.Arguments)!.ToJsonString()
                        }
                    });
                    break;
                case FunctionResultContent result:
                    ValidateIdentity(result.CallId, "Function result call ID");
                    JsonObject toolMessage = new()
                    {
                        ["role"] = ChatRole.Tool.Value,
                        ["tool_call_id"] = result.CallId,
                        ["content"] = result.Result switch
                        {
                            null => "",
                            string value => value,
                            _ => CopyValue(result.Result)?.ToJsonString() ?? "null"
                        }
                    };
                    if (message.AuthorName is not null)
                    {
                        toolMessage["name"] = message.AuthorName;
                    }

                    results.Add(toolMessage);
                    break;
                default:
                    throw new NotSupportedException($"Chat content of type '{content.GetType().Name}' is not supported.");
            }
        }

        if (results.Count != 0)
        {
            if (hasText || hasReasoning || calls.Count != 0 || mediaModalities != ModelModalities.Unknown)
            {
                throw new ArgumentException("Function results cannot be mixed with unrelated message contents.", "messages");
            }

            snapshot.AddRange(results);
            return ModelModalities.Text;
        }

        if (mediaModalities != ModelModalities.Unknown)
        {
            AppendText();
        }

        JsonObject item = new()
        {
            ["role"] = message.Role.Value,
            ["content"] = mediaModalities == ModelModalities.Unknown ? JsonValue.Create(text.ToString()) : parts
        };
        if (message.AuthorName is not null)
        {
            item["name"] = message.AuthorName;
        }

        if (calls.Count != 0)
        {
            item["tool_calls"] = calls;
        }

        if (hasReasoning)
        {
            item["reasoning_content"] = reasoning.ToString();
        }

        if (message.Role == ChatRole.Tool)
        {
            object? callId = null;
            message.AdditionalProperties?.TryGetValue("tool_call_id", out callId);
            JsonNode? identity = CopyValue(callId);
            if (identity is not JsonValue value || !value.TryGetValue<string>(out string? id) || string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentException("Plain tool messages require a nonempty tool_call_id in additional properties.", "messages");
            }

            item["tool_call_id"] = id;
        }

        snapshot.Add(item);
        return mediaModalities | (hasText || hasReasoning || calls.Count != 0 || mediaModalities == ModelModalities.Unknown
            ? ModelModalities.Text
            : ModelModalities.Unknown);

        void AppendText()
        {
            if (pendingText)
            {
                parts.Add(new JsonObject { ["type"] = "text", ["text"] = text.ToString() });
                text.Clear();
                pendingText = false;
            }
        }
    }

    /// <summary>
    /// Preserves function definitions and maps tool choices, validating required choices against the effective tools.
    /// </summary>
    private static void SnapshotTools(JsonObject payload, ChatOptions options)
    {
        if (options.Tools is not null)
        {
            JsonArray tools = [];
            foreach (AITool tool in options.Tools)
            {
                if (tool is null)
                {
                    throw new ArgumentException("Tools cannot contain null entries.", nameof(options));
                }

                if (tool is not AIFunctionDeclaration function)
                {
                    throw new NotSupportedException($"Chat tool of type '{tool.GetType().Name}' is not supported.");
                }

                ValidateIdentity(function.Name, "Function name");
                JsonElement schema = function.JsonSchema;
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = function.Name,
                        ["description"] = function.Description,
                        ["parameters"] = schema.ValueKind == JsonValueKind.Undefined ? new JsonObject() : CopyValue(schema)
                    }
                });
            }

            payload["tools"] = tools;
        }

        switch (options.ToolMode)
        {
            case null:
                if (options.Tools is not null && !payload.ContainsKey("tool_choice"))
                {
                    payload["tool_choice"] = "auto";
                }

                break;
            case AutoChatToolMode:
                payload["tool_choice"] = "auto";
                break;
            case NoneChatToolMode:
                payload["tool_choice"] = "none";
                break;
            case RequiredChatToolMode required:
                if (payload["tools"] is not JsonArray { Count: > 0 } suppliedTools)
                {
                    throw new ArgumentException("Required tool modes require usable function tools.", nameof(options));
                }

                int matches = 0;
                foreach (JsonNode? tool in suppliedTools)
                {
                    if (tool is not JsonObject definition || definition["type"] is not JsonValue type ||
                        !type.TryGetValue<string>(out string? kind) || kind != "function" ||
                        definition["function"] is not JsonObject function || function["name"] is not JsonValue name ||
                        !name.TryGetValue<string>(out string? functionName) || string.IsNullOrWhiteSpace(functionName))
                    {
                        throw new ArgumentException("Required tool modes require usable function tools.", nameof(options));
                    }

                    if (string.Equals(required.RequiredFunctionName, functionName, StringComparison.Ordinal))
                    {
                        matches++;
                    }
                }

                if (required.RequiredFunctionName is null)
                {
                    payload["tool_choice"] = "required";
                }
                else if (matches == 1)
                {
                    payload["tool_choice"] = new JsonObject
                    {
                        ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = required.RequiredFunctionName }
                    };
                }
                else
                {
                    throw new ArgumentException("A required function must identify exactly one supplied tool.", nameof(options));
                }

                break;
            default:
                throw new NotSupportedException("The requested tool mode is not supported.");
        }
    }

    /// <summary>
    /// Maps text, schema-free JSON, and the JSON schema wrapper without transforming supplied schemas.
    /// </summary>
    private static JsonObject SnapshotResponseFormat(ChatResponseFormat format)
    {
        switch (format)
        {
            case ChatResponseFormatText:
                return new JsonObject { ["type"] = "text" };
            case ChatResponseFormatJson { Schema: null }:
                return new JsonObject { ["type"] = "json_object" };
            case ChatResponseFormatJson json:
                JsonObject schema = new()
                {
                    ["name"] = json.SchemaName ?? "response",
                    ["schema"] = CopyValue(json.Schema!.Value)
                };
                if (json.SchemaDescription is not null)
                {
                    schema["description"] = json.SchemaDescription;
                }

                return new JsonObject { ["type"] = "json_schema", ["json_schema"] = schema };
            default:
                throw new NotSupportedException("The requested response format is not supported.");
        }
    }

    /// <summary>
    /// Requires a usable identity without renaming functions or rewriting call IDs.
    /// </summary>
    private static void ValidateIdentity(string value, string context)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{context} must be nonempty.");
        }
    }

    /// <summary>
    /// Creates an owned JSON value, preserving native names and nested values.
    /// </summary>
    private static JsonNode? CopyValue(object? value)
        => value is JsonNode node ? node.DeepClone() : JsonSerializer.SerializeToNode(value, JsonOptions);

    /// <summary>
    /// Copies raw and additional options in order, then overlays nonnull typed options.
    /// </summary>
    private JsonObject SnapshotOptions(ChatCompletionModel client, ChatOptions? options)
    {
        if (options is null)
        {
            return new JsonObject();
        }

        if (options.ConversationId is not null || options.ContinuationToken is not null || options.AllowBackgroundResponses == true)
        {
            throw new NotSupportedException("Conversation identifiers, continuation tokens, and background responses are not supported.");
        }

        if (options.ModelId is not null && !string.Equals(options.ModelId, this.modelId, StringComparison.Ordinal))
        {
            throw new ArgumentException($"The requested model must be '{this.modelId}'.", nameof(options));
        }

        object? raw = options.RawRepresentationFactory?.Invoke(client);
        JsonObject payload = raw switch
        {
            null => new JsonObject(),
            JsonObject value => (JsonObject)value.DeepClone(),
            _ => throw new NotSupportedException("The raw chat options representation must be a JsonObject.")
        };
        this.ValidateProtectedFields(payload);

        if (options.AdditionalProperties is { } additionalProperties)
        {
            JsonObject additional = new();
            foreach (KeyValuePair<string, object?> property in additionalProperties)
            {
                additional[property.Key] = CopyValue(property.Value);
            }

            this.ValidateProtectedFields(additional);
            foreach (KeyValuePair<string, JsonNode?> property in additional)
            {
                payload[property.Key] = property.Value?.DeepClone();
            }
        }

        Set("temperature", options.Temperature);
        Set("top_p", options.TopP);
        Set("top_k", options.TopK);
        Set("frequency_penalty", options.FrequencyPenalty);
        Set("presence_penalty", options.PresencePenalty);
        Set("seed", options.Seed);
        Set("stop", options.StopSequences);
        Set("parallel_tool_calls", options.AllowMultipleToolCalls);
        if (options.Reasoning?.Effort is { } effort)
        {
            payload["reasoning_effort"] = effort switch
            {
                ReasoningEffort.None => "none",
                ReasoningEffort.Low => "low",
                ReasoningEffort.Medium => "medium",
                ReasoningEffort.High => "high",
                ReasoningEffort.ExtraHigh => "xhigh",
                _ => throw new NotSupportedException("The requested reasoning effort is not supported.")
            };
        }

        switch (this.ConversionContext.ReasoningOutput)
        {
            case null:
                break;
            case ReasoningOutput.Full:
            case ReasoningOutput.None:
                payload["reasoning_format"] = "deepseek";
                break;
            case ReasoningOutput.Summary:
                throw new NotSupportedException("Reasoning summaries are not supported by /v1/chat/completions.");
            default:
                throw new NotSupportedException("The requested reasoning output is not supported.");
        }

        SnapshotTools(payload, options);
        if (options.ResponseFormat is not null)
        {
            payload["response_format"] = SnapshotResponseFormat(options.ResponseFormat);
        }

        if (options.MaxOutputTokens is not null)
        {
            payload.Remove("n_predict");
            payload.Remove("max_tokens");
            Set("max_completion_tokens", options.MaxOutputTokens);
        }

        return payload;

        void Set(string name, object? value)
        {
            if (value is not null)
            {
                payload[name] = CopyValue(value);
            }
        }
    }

    /// <summary>
    /// Rejects routing, message, streaming, and completion-count overrides before merging each native source.
    /// </summary>
    private void ValidateProtectedFields(JsonObject options)
    {
        if (options.ContainsKey("model") &&
            (options["model"] is not JsonValue model || !model.TryGetValue<string>(out string? id) ||
             !string.Equals(id, this.modelId, StringComparison.Ordinal)))
        {
            throw new ArgumentException($"The model field must match '{this.modelId}'.", nameof(options));
        }

        if (options.ContainsKey("messages"))
        {
            throw new ArgumentException("The messages field is controlled by the chat client.", nameof(options));
        }

        if (options.ContainsKey("stream") &&
            (options["stream"] is not JsonValue stream || !stream.TryGetValue<bool>(out bool value) || value != this.streaming))
        {
            throw new ArgumentException("The stream field must match the selected chat method.", nameof(options));
        }

        foreach (string name in new[] { "n", "n_cmpl" })
        {
            if (options.ContainsKey(name))
            {
                JsonElement count = JsonSerializer.SerializeToElement(options[name]);
                if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt64(out long completions) || completions != 1)
                {
                    throw new ArgumentException($"The {name} field must be the integer 1.", nameof(options));
                }
            }
        }
    }
}