using System.Text.Json;
using System.Text.Json.Serialization;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

/// <summary>
/// Converts supported model lifecycle events and skips other event types.
/// </summary>
internal sealed class ModelEventJsonConverter : JsonConverter<ModelEventDto>
{
    /// <summary>
    /// Routes JSON null through this converter so only unsupported events return null.
    /// </summary>
    public override bool HandleNull => true;

    /// <summary>
    /// Reads a lifecycle event and selects its payload type by status.
    /// </summary>
    /// <param name="reader">The reader.</param>
    /// <param name="typeToConvert">The type to convert.</param>
    /// <param name="options">An object that specifies serialization options to use.</param>
    /// <returns>The converted lifecycle event, or null for an unsupported event.</returns>
    public override ModelEventDto? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        JsonElement root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The event envelope must be a JSON object.");
        }

        string eventType = ReadRequiredString(root, "event");
        // llama-server uses model_status for router transitions and status_change
        // for child-process progress and completion notifications.
        if (eventType is not ("model_status" or "status_change"))
        {
            return null;
        }

        string model = ReadRequiredString(root, "model");
        if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("'data' must be a JSON object.");
        }

        string status = ReadRequiredString(data, "status");
        ModelEventDataDto payload = status switch
        {
            "loading" => ReadPayload<LoadingDataDto>(data, options),
            "loaded" => ReadPayload<LoadedDataDto>(data, options),
            "unloaded" => ReadPayload<UnloadedDataDto>(data, options),
            _ => ReadPayload<UnknownDataDto>(data, options)
        };

        if (payload is LoadedDataDto loaded)
        {
            ResponseValidation.ValidateLoadedData(loaded, $"Loaded event for '{model}'");
        }

        return new ModelEventDto
        {
            Model = model,
            Event = eventType,
            Data = payload
        };
    }

    /// <summary>
    /// Writes a lifecycle event with all concrete payload properties.
    /// </summary>
    /// <param name="writer">The writer to write to.</param>
    /// <param name="value">The value to convert to JSON.</param>
    /// <param name="options">An object that specifies serialization options to use.</param>
    public override void Write(Utf8JsonWriter writer, ModelEventDto value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        if (value.Data is null)
        {
            throw new JsonException("'data' cannot be null.");
        }

        writer.WriteStartObject();
        writer.WriteString("model", value.Model);
        writer.WriteString("event", value.Event);
        writer.WritePropertyName("data");

        // Use the concrete type so derived payload properties are included.
        JsonSerializer.Serialize(writer, value.Data, value.Data.GetType(), options);
        writer.WriteEndObject();
    }

    /// <summary>
    /// Reads a required JSON string or throws a JSON exception.
    /// </summary>
    private static string ReadRequiredString(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement property) ||
            property.ValueKind != JsonValueKind.String)
        {
            throw new JsonException($"'{propertyName}' must be present and must be a JSON string.");
        }

        return property.GetString()!;
    }

    /// <summary>
    /// Deserializes a lifecycle payload and rejects a null result.
    /// </summary>
    private static T ReadPayload<T>(
        JsonElement data,
        JsonSerializerOptions options)
        where T : ModelEventDataDto
    {
        return data.Deserialize<T>(options) ??
               throw new JsonException($"Could not deserialize payload as {typeof(T).Name}.");
    }
}

