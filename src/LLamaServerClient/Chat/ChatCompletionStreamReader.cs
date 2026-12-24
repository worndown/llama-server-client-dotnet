using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using LLamaServerClient.Transport;
using Microsoft.Extensions.AI;
using static LLamaServerClient.Chat.ChatCompletionResponseReader;

namespace LLamaServerClient.Chat;

/// <summary>
/// Validates one chat SSE generation and keeps message updates separate from response metadata and usage.
/// </summary>
/// <param name="context">The snapshotted per-request response preferences.</param>
internal sealed class ChatCompletionStreamReader(ChatCompletionConversionContext context)
{
    private readonly SortedDictionary<int, ToolCallBuffer> toolCalls = [];
    private bool finished;
    private string? modelId;
    private string? responseId;

    /// <summary>
    /// Owns an authenticated connection until [DONE], failure, cancellation, or early consumer disposal.
    /// </summary>
    internal static async IAsyncEnumerable<ChatResponseUpdate> ReadAsync(
        RestClient client, ChatCompletionRequestBuilder request, ModelModalities inputModalities,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using ServerEventConnection connection = await client.OpenServerEventsAsync(
            HttpMethod.Post, "v1/chat/completions", request.Build(inputModalities), cancellationToken).ConfigureAwait(false);
        ChatCompletionStreamReader reader = new(request.ConversionContext);
        await foreach (SseItem<string> item in connection.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (string.IsNullOrWhiteSpace(item.Data))
            {
                continue;
            }

            if (item.EventType != "error" && item.Data.Trim() == "[DONE]")
            {
                if (!reader.finished)
                {
                    throw new JsonException("Chat stream completed without a finish event.");
                }

                yield break;
            }

            using JsonDocument document = JsonDocument.Parse(item.Data);
            JsonElement envelope = document.RootElement;
            RequireObject(envelope, "Chat stream chunk");
            if (envelope.TryGetProperty("error", out JsonElement error) && error.ValueKind != JsonValueKind.Null)
            {
                throw CreateError(envelope, error);
            }

            if (item.EventType == "error")
            {
                throw CreateError(envelope, envelope);
            }

            foreach (ChatResponseUpdate update in reader.ReadChunk(envelope))
            {
                yield return update;
            }
        }

        throw new IOException("Chat stream ended before [DONE].");
    }

    /// <summary>
    /// Accepts omitted continuation fields, requiring strings for every supplied tool field.
    /// </summary>
    private static string? ReadToolString(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out JsonElement property))
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            throw new JsonException($"Chat streamed tool field '{name}' must be a string when supplied.");
        }

        return property.GetString();
    }

    /// <summary>
    /// Validates known object metadata without imposing a schema on unfamiliar properties.
    /// </summary>
    private static void ValidateOptionalObject(JsonElement value, string name)
    {
        if (value.TryGetProperty(name, out JsonElement property) && property.ValueKind != JsonValueKind.Null)
        {
            RequireObject(property, $"Chat stream field '{name}'");
        }
    }

    /// <summary>
    /// Retains embedded SSE error details without treating the server's error code as an HTTP status.
    /// </summary>
    private static HttpRequestException CreateError(JsonElement envelope, JsonElement error)
    {
        RequireObject(error, "Chat stream error");
        string message = "Chat streaming error.";
        if (error.TryGetProperty("code", out JsonElement code) && code.ValueKind != JsonValueKind.Null)
        {
            if (code.ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
            {
                throw new JsonException("Chat stream error code must be a number, string, or null.");
            }

            message += $" Server error code: {(code.ValueKind == JsonValueKind.String ? code.GetString() : code.GetRawText())}.";
        }

        if (ReadOptionalString(error, "type") is { } type)
        {
            message += $" Server error type: {type}.";
        }

        if (ReadOptionalString(error, "message") is { } details)
        {
            message += $" {details}";
        }

        HttpRequestException result = new(message);
        result.Data[nameof(ChatResponseUpdate.RawRepresentation)] = envelope.Clone();
        return result;
    }

    /// <summary>
    /// Validates the entire chunk before emitting independently owned updates at their original scopes.
    /// </summary>
    private IEnumerable<ChatResponseUpdate> ReadChunk(JsonElement envelope)
    {
        string id = ReadRequiredString(envelope, "id");
        string model = ReadRequiredString(envelope, "model");
        DateTimeOffset created = ReadTimestamp(envelope, "created");
        if ((this.responseId is not null && this.responseId != id) ||
            (this.modelId is not null && this.modelId != model))
        {
            throw new JsonException("Chat stream response ID and model must remain stable.");
        }

        _ = ReadOptionalString(envelope, "object");
        _ = ReadOptionalString(envelope, "system_fingerprint");
        ValidateOptionalObject(envelope, "timings");
        ValidateOptionalObject(envelope, "prompt_progress");
        UsageDetails? usage = ReadUsage(envelope);
        if (!envelope.TryGetProperty("choices", out JsonElement choices) ||
            choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() > 1)
        {
            throw new JsonException("Chat stream chunk must contain zero or one choice.");
        }

        ChatResponseUpdate? message = null;
        if (choices.GetArrayLength() == 1)
        {
            JsonElement choice = choices[0];
            RequireObject(choice, "Chat stream choice");
            if (!choice.TryGetProperty("index", out JsonElement index) ||
                index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int number) || number != 0)
            {
                throw new JsonException("Chat stream choice index must be the integer 0.");
            }

            if (!choice.TryGetProperty("delta", out JsonElement delta))
            {
                throw new JsonException("Chat stream choice must contain a delta object.");
            }

            RequireObject(delta, "Chat stream delta");
            string? role = ReadOptionalString(delta, "role");
            if (role is not null && string.IsNullOrWhiteSpace(role))
            {
                throw new JsonException("Chat stream role must be nonempty when supplied.");
            }

            string? text = ReadOptionalString(delta, "content");
            string? reasoning = ReadOptionalString(delta, "reasoning_content");
            string? authorName = ReadOptionalString(delta, "name");
            if (delta.TryGetProperty("created", out _))
            {
                _ = ReadTimestamp(delta, "created");
            }

            ValidateOptionalObject(choice, "logprobs");
            ValidateSupportedContent(envelope, delta);
            string? finish = ReadOptionalString(choice, "finish_reason");
            if (finish is not null && string.IsNullOrWhiteSpace(finish))
            {
                throw new JsonException("Chat stream finish reason must be nonempty when supplied.");
            }

            if (this.finished)
            {
                throw new JsonException("Chat stream cannot contain another choice after its finish event.");
            }

            this.ReadToolCalls(delta);

            AdditionalPropertiesDictionary properties = CopyUnmappedProperties(choice, "index", "delta", "finish_reason");
            foreach (KeyValuePair<string, object?> property in CopyUnmappedProperties(delta, "role", "content", "name"))
            {
                properties[property.Key] = property.Value;
            }

            message = new ChatResponseUpdate(role is null ? null : new ChatRole(role), [])
            {
                ResponseId = id,
                ModelId = model,
                MessageId = id,
                CreatedAt = created,
                AuthorName = authorName,
                FinishReason = finish is null ? null : new ChatFinishReason(finish),
                RawRepresentation = envelope.Clone(),
                AdditionalProperties = properties
            };
            if (context.ReasoningOutput != ReasoningOutput.None && !string.IsNullOrEmpty(reasoning))
            {
                message.Contents.Add(new TextReasoningContent(reasoning)
                {
                    RawRepresentation = delta.GetProperty("reasoning_content").Clone()
                });
            }

            if (text is not null)
            {
                message.Contents.Add(new TextContent(text));
            }

            if (finish is not null)
            {
                foreach (KeyValuePair<int, ToolCallBuffer> tool in this.toolCalls)
                {
                    message.Contents.Add(ReadToolCall(JsonSerializer.SerializeToElement(new
                    {
                        index = tool.Key,
                        id = tool.Value.Id,
                        type = "function",
                        function = new { name = tool.Value.Name, arguments = tool.Value.Arguments.ToString() }
                    })));
                }

                this.toolCalls.Clear();
            }

            this.finished = finish is not null;
        }

        this.responseId = id;
        this.modelId = model;
        AdditionalPropertiesDictionary metadata = CopyUnmappedProperties(envelope, "id", "model", "created", "choices", "usage");
        if (message is not null)
        {
            yield return message;
        }

        if (message is null || metadata.Count != 0 || usage is not null)
        {
            ChatResponseUpdate response = new()
            {
                ResponseId = id,
                ModelId = model,
                CreatedAt = created,
                RawRepresentation = envelope.Clone(),
                AdditionalProperties = metadata
            };
            if (usage is not null)
            {
                response.Contents.Add(new UsageContent(usage)
                {
                    RawRepresentation = envelope.GetProperty("usage").Clone()
                });
            }

            yield return response;
        }
    }

    /// <summary>
    /// Buffers interleaved function fragments by index without exposing executable partial calls.
    /// </summary>
    private void ReadToolCalls(JsonElement delta)
    {
        if (!delta.TryGetProperty("tool_calls", out JsonElement tools) || tools.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (tools.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Chat stream tool_calls must be an array or null.");
        }

        foreach (JsonElement tool in tools.EnumerateArray())
        {
            RequireObject(tool, "Chat streamed tool call");
            if (!tool.TryGetProperty("index", out JsonElement index) ||
                index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int number) || number < 0)
            {
                throw new JsonException("Chat streamed tool index must be a nonnegative integer.");
            }

            string? id = ReadToolString(tool, "id");
            string? type = ReadToolString(tool, "type");
            if (type is not null && type != "function")
            {
                throw new JsonException("Chat tool calls must have function type.");
            }

            string? name = null;
            string? arguments = null;
            if (tool.TryGetProperty("function", out JsonElement function))
            {
                RequireObject(function, "Chat streamed tool function");
                name = ReadToolString(function, "name");
                arguments = ReadToolString(function, "arguments");
            }

            if (!this.toolCalls.TryGetValue(number, out ToolCallBuffer? buffer))
            {
                buffer = new ToolCallBuffer();
                this.toolCalls.Add(number, buffer);
            }

            if ((id is not null && buffer.Id is not null && buffer.Id != id) ||
                (name is not null && buffer.Name is not null && buffer.Name != name))
            {
                throw new JsonException("Chat streamed tool ID and name must remain stable for each index.");
            }

            buffer.Id ??= id;
            buffer.Name ??= name;
            buffer.Arguments.Append(arguments);
        }
    }

    /// <summary>
    /// Owns the identity and argument text for one tool index within one enumeration.
    /// </summary>
    private sealed class ToolCallBuffer
    {
        internal string? Id { get; set; }
        internal string? Name { get; set; }
        internal StringBuilder Arguments { get; } = new();
    }
}