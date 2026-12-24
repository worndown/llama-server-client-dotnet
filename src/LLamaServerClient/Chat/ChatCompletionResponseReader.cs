using System.Text.Json;
using Microsoft.Extensions.AI;

namespace LLamaServerClient.Chat;

/// <summary>
/// Carries immutable per-request preferences into nonstreaming and streaming response conversion.
/// </summary>
/// <param name="ReasoningOutput">The typed output preference, or null to expose any reported reasoning.</param>
internal readonly record struct ChatCompletionConversionContext(ReasoningOutput? ReasoningOutput);

/// <summary>
/// Validates chat completion JSON and converts text, reasoning, and function calls into independently owned chat values.
/// </summary>
internal static class ChatCompletionResponseReader
{
    /// <summary>
    /// Reads one completion at index zero, cloning all retained JSON before the caller disposes its document.
    /// </summary>
    internal static ChatResponse Read(JsonElement envelope, ChatCompletionConversionContext context)
    {
        RequireObject(envelope, "Chat response");
        string id = ReadRequiredString(envelope, "id");
        string model = ReadRequiredString(envelope, "model");
        DateTimeOffset created = ReadTimestamp(envelope, "created");
        if (!envelope.TryGetProperty("choices", out JsonElement choices) ||
            choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() != 1)
        {
            throw new JsonException("Chat response must contain exactly one choice.");
        }

        JsonElement choice = choices[0];
        RequireObject(choice, "Chat choice");
        if (!choice.TryGetProperty("index", out JsonElement index) ||
            index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int number) || number != 0)
        {
            throw new JsonException("Chat choice index must be the integer 0.");
        }

        string finishReason = ReadRequiredString(choice, "finish_reason");
        if (!choice.TryGetProperty("message", out JsonElement wireMessage))
        {
            throw new JsonException("Chat choice must contain a message object.");
        }

        RequireObject(wireMessage, "Chat message");
        string role = ReadRequiredString(wireMessage, "role");
        string? text = ReadOptionalString(wireMessage, "content");
        string? reasoning = ReadOptionalString(wireMessage, "reasoning_content");
        string? authorName = ReadOptionalString(wireMessage, "name");
        DateTimeOffset messageCreated = wireMessage.TryGetProperty("created", out _)
            ? ReadTimestamp(wireMessage, "created")
            : created;
        UsageDetails? usage = ReadUsage(envelope);
        ValidateSupportedContent(envelope, wireMessage);

        AdditionalPropertiesDictionary messageProperties = CopyUnmappedProperties(choice, "index", "message", "finish_reason");
        foreach (KeyValuePair<string, object?> property in CopyUnmappedProperties(wireMessage, "role", "content", "name", "created"))
        {
            messageProperties[property.Key] = property.Value;
        }

        ChatMessage message = new(new ChatRole(role), [])
        {
            MessageId = id,
            CreatedAt = messageCreated,
            AuthorName = authorName,
            RawRepresentation = wireMessage.Clone(),
            AdditionalProperties = messageProperties
        };
        if (context.ReasoningOutput != ReasoningOutput.None && !string.IsNullOrEmpty(reasoning))
        {
            message.Contents.Add(new TextReasoningContent(reasoning)
            {
                RawRepresentation = wireMessage.GetProperty("reasoning_content").Clone()
            });
        }

        if (text is not null)
        {
            message.Contents.Add(new TextContent(text));
        }

        ReadToolCalls(wireMessage, message.Contents);
        return new ChatResponse(message)
        {
            ResponseId = id,
            ModelId = model,
            CreatedAt = created,
            FinishReason = new ChatFinishReason(finishReason),
            Usage = usage,
            RawRepresentation = envelope.Clone(),
            AdditionalProperties = CopyUnmappedProperties(envelope, "id", "model", "created", "choices", "usage")
        };
    }

    /// <summary>
    /// Converts a complete wire or assembled streamed call using the same argument validation and raw ownership.
    /// </summary>
    internal static FunctionCallContent ReadToolCall(JsonElement tool)
    {
        RequireObject(tool, "Chat tool call");
        string id = ReadRequiredString(tool, "id");
        if (ReadRequiredString(tool, "type") != "function")
        {
            throw new JsonException("Chat tool calls must have function type.");
        }

        if (!tool.TryGetProperty("function", out JsonElement function))
        {
            throw new JsonException("Chat tool calls must contain a function object.");
        }

        RequireObject(function, "Chat tool function");
        string name = ReadRequiredString(function, "name");
        if (!function.TryGetProperty("arguments", out JsonElement arguments) || arguments.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("Chat tool function arguments must be a string.");
        }

        FunctionCallContent call = new(id, name) { RawRepresentation = tool.Clone() };
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(arguments.GetString()!);
            RequireObject(parsed.RootElement, "Chat tool function arguments");
            Dictionary<string, object?> values = new(StringComparer.Ordinal);
            foreach (JsonProperty property in parsed.RootElement.EnumerateObject())
            {
                values[property.Name] = property.Value.Clone();
            }

            call.Arguments = values;
        }
        catch (JsonException error)
        {
            call.Exception = error;
        }

        return call;
    }

    /// <summary>
    /// Requires a JSON object before reading its properties.
    /// </summary>
    internal static void RequireObject(JsonElement value, string context)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException($"{context} must be an object.");
        }
    }

    /// <summary>
    /// Requires a nonempty string usable as a protocol identity, role, or finish reason.
    /// </summary>
    internal static string ReadRequiredString(JsonElement value, string name)
    {
        string? result = ReadOptionalString(value, name);
        if (string.IsNullOrWhiteSpace(result))
        {
            throw new JsonException($"Chat response field '{name}' must be a nonempty string.");
        }

        return result;
    }

    /// <summary>
    /// Reads an optional string, accepting absent and JSON-null values without coercing other types.
    /// </summary>
    internal static string? ReadOptionalString(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out JsonElement property) || property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            throw new JsonException($"Chat response field '{name}' must be a string or null.");
        }

        return property.GetString();
    }

    /// <summary>
    /// Reads a required integer Unix timestamp within the DateTimeOffset range.
    /// </summary>
    internal static DateTimeOffset ReadTimestamp(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out JsonElement property) ||
            property.ValueKind != JsonValueKind.Number || !property.TryGetInt64(out long seconds))
        {
            throw new JsonException($"Chat response field '{name}' must be an integer Unix timestamp.");
        }

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException error)
        {
            throw new JsonException($"Chat response field '{name}' is outside the supported timestamp range.", error);
        }
    }

    /// <summary>
    /// Reads an optional nonnegative 64-bit count; absent values remain unset.
    /// </summary>
    internal static long? ReadOptionalCount(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out JsonElement property))
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt64(out long count) || count < 0)
        {
            throw new JsonException($"Chat usage field '{name}' must be a nonnegative 64-bit integer.");
        }

        return count;
    }

    /// <summary>
    /// Copies unmapped properties at their original scope, cloning nested values as well.
    /// </summary>
    internal static AdditionalPropertiesDictionary CopyUnmappedProperties(JsonElement value, params string[] mappedNames)
    {
        AdditionalPropertiesDictionary properties = new();
        foreach (JsonProperty property in value.EnumerateObject())
        {
            if (!mappedNames.Contains(property.Name, StringComparer.Ordinal))
            {
                properties[property.Name] = property.Value.Clone();
            }
        }

        return properties;
    }

    /// <summary>
    /// Maps only reported prompt, completion, total, and cached prompt counts, without inferring timing-based usage.
    /// </summary>
    internal static UsageDetails? ReadUsage(JsonElement envelope)
    {
        if (!envelope.TryGetProperty("usage", out JsonElement usage) || usage.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        RequireObject(usage, "Chat usage");
        UsageDetails result = new()
        {
            InputTokenCount = ReadOptionalCount(usage, "prompt_tokens"),
            OutputTokenCount = ReadOptionalCount(usage, "completion_tokens"),
            TotalTokenCount = ReadOptionalCount(usage, "total_tokens")
        };
        if (usage.TryGetProperty("prompt_tokens_details", out JsonElement details) && details.ValueKind != JsonValueKind.Null)
        {
            RequireObject(details, "Chat prompt token details");
            result.CachedInputTokenCount = ReadOptionalCount(details, "cached_tokens");
        }

        return result;
    }

    /// <summary>
    /// Rejects unimplemented semantic content instead of returning an apparently complete text-only response.
    /// </summary>
    internal static void ValidateSupportedContent(JsonElement envelope, JsonElement message)
    {
        bool unsupported = false;
        foreach (string name in new[] { "function_call", "audio", "images", "video" })
        {
            if (message.TryGetProperty(name, out JsonElement content) && content.ValueKind != JsonValueKind.Null)
            {
                unsupported = true;
            }
        }

        if (unsupported)
        {
            NotSupportedException error = new("Chat legacy function and media response content is not supported yet.");
            error.Data[nameof(ChatResponse.RawRepresentation)] = envelope.Clone();
            throw error;
        }
    }

    /// <summary>
    /// Converts structurally valid function calls, retaining model argument failures on the individual call.
    /// </summary>
    private static void ReadToolCalls(JsonElement message, IList<AIContent> contents)
    {
        if (!message.TryGetProperty("tool_calls", out JsonElement tools) || tools.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (tools.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Chat message field 'tool_calls' must be an array or null.");
        }

        foreach (JsonElement tool in tools.EnumerateArray())
        {
            contents.Add(ReadToolCall(tool));
        }
    }
}