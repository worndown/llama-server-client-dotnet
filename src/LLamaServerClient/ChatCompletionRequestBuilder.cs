using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace LLamaServerClient;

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
    private readonly string modelId;
    private readonly bool streaming;
    private readonly MessageSnapshot[] messages;
    private readonly JsonObject options;

    /// <summary>
    /// Enumerates messages once and copies text, core options, and native JSON without modifying caller inputs.
    /// </summary>
    /// <param name="client">The chat client passed to the raw representation factory and used for model routing.</param>
    /// <param name="messages">The nonempty conversation to snapshot.</param>
    /// <param name="options">Core and native options, or null to preserve server defaults.</param>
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

        List<MessageSnapshot> snapshot = [];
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

            StringBuilder text = new();
            foreach (AIContent content in message.Contents)
            {
                if (content is null)
                {
                    throw new ArgumentException("Message contents cannot contain null entries.", nameof(messages));
                }

                if (content is not TextContent textContent)
                {
                    throw new NotSupportedException($"Chat content of type '{content.GetType().Name}' is not supported.");
                }

                text.Append(textContent.Text);
            }

            snapshot.Add(new MessageSnapshot(message.Role.Value, message.AuthorName, text.ToString()));
        }

        if (snapshot.Count == 0)
        {
            throw new ArgumentException("Messages cannot be empty.", nameof(messages));
        }

        if (!string.IsNullOrEmpty(options?.Instructions))
        {
            snapshot.Insert(0, new MessageSnapshot(ChatRole.System.Value, null, options.Instructions));
        }

        this.messages = snapshot.ToArray();
        this.options = this.SnapshotOptions(client, options);
    }

    /// <summary>
    /// Converts the snapshot using current resident input modalities and applies adapter-controlled fields.
    /// </summary>
    /// <param name="inputModalities">Input modalities captured after acquiring the model gate.</param>
    /// <returns>An owned JSON payload that can be sent through the shared REST client.</returns>
    /// <exception cref="NotSupportedException">The captured modalities do not include text.</exception>
    /// <exception cref="ArgumentException">Known streaming options have invalid JSON types.</exception>
    internal JsonObject Build(ModelModalities inputModalities)
    {
        if ((inputModalities & ModelModalities.Text) == 0)
        {
            throw new NotSupportedException($"Model '{this.modelId}' does not support Text input.");
        }

        JsonObject payload = (JsonObject)this.options.DeepClone();
        JsonArray messages = [];
        foreach (MessageSnapshot message in this.messages)
        {
            JsonObject item = new() { ["role"] = message.Role, ["content"] = message.Text };
            if (message.AuthorName is not null)
            {
                item["name"] = message.AuthorName;
            }

            messages.Add(item);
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

        if (options.Tools is not null || options.ToolMode is not null || options.AllowMultipleToolCalls is not null ||
            options.ResponseFormat is not null || options.Reasoning is not null)
        {
            throw new NotSupportedException("Typed tools, response formats, and reasoning options are not supported yet.");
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

    /// <summary>
    /// Creates an owned JSON value, preserving native names and nested values.
    /// </summary>
    private static JsonNode? CopyValue(object? value)
        => value is JsonNode node ? node.DeepClone() : JsonSerializer.SerializeToNode(value, JsonOptions);

    private sealed record MessageSnapshot(string Role, string? AuthorName, string Text);
}
