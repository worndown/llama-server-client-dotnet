using System.Text.Json;
using System.Text.Json.Serialization;
using LLamaServerClient.DTO;

namespace LLamaServerClient.Server;

/// <summary>
/// Converts supported lifecycle, registry, and discovery events and skips other types.
/// </summary>
internal sealed class ModelEventJsonConverter : JsonConverter<ModelEventDto>
{
    /// <summary>
    /// Routes JSON null through this converter so only unsupported events return null.
    /// </summary>
    public override bool HandleNull => true;

    /// <summary>
    /// Reads registry and discovery events, or selects a lifecycle payload type by status.
    /// </summary>
    /// <param name="reader">The reader.</param>
    /// <param name="typeToConvert">The type to convert.</param>
    /// <param name="options">An object that specifies serialization options to use.</param>
    /// <returns>The converted supported event, or null for an unsupported event.</returns>
    public override ModelEventDto? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        JsonElement root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The event envelope must be a JSON object.");
        }

        string eventType = ReadRequiredString(root, "event");
        if (eventType is "models_reload" or "download_finished" or "download_failed")
        {
            return new ModelEventDto { Event = eventType };
        }

        if (eventType == "model_remove")
        {
            return new ModelEventDto { Event = eventType, Model = ReadModel(root) };
        }

        // llama-server uses model_status for router transitions and status_change
        // for child-process progress and completion notifications.
        if (eventType is not ("model_status" or "status_change"))
        {
            return null;
        }

        string model = ReadModel(root);
        if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("'data' must be a JSON object.");
        }

        string status = ReadRequiredString(data, "status");
        ModelEventDataDto payload = Model.ConvertStatus(status) switch
        {
            ModelStatus.Loading => ReadPayload<LoadingDataDto>(data, options),
            ModelStatus.Loaded => ReadPayload<LoadedDataDto>(data, options),
            ModelStatus.Unloaded => ReadPayload<UnloadedDataDto>(data, options),
            ModelStatus.Sleeping => ReadPayload<SleepingDataDto>(data, options),
            ModelStatus.Downloading => ReadPayload<DownloadingDataDto>(data, options),
            ModelStatus.Incomplete => ReadPayload<IncompleteDataDto>(data, options),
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
    /// Writes an event, including concrete lifecycle payload properties when present.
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

        if (value.Data is null && value.Event is ("model_status" or "status_change"))
        {
            throw new JsonException("'data' cannot be null.");
        }

        writer.WriteStartObject();
        writer.WriteString("model", value.Model);
        writer.WriteString("event", value.Event);
        if (value.Data is { } data)
        {
            writer.WritePropertyName("data");

            // Use the concrete type so derived payload properties are included.
            JsonSerializer.Serialize(writer, data, data.GetType(), options);
        }

        writer.WriteEndObject();
    }

    /// <summary>
    /// Reads a nonempty model identity for events targeting a registry entry.
    /// </summary>
    private static string ReadModel(JsonElement root)
    {
        string model = ReadRequiredString(root, "model");
        return string.IsNullOrWhiteSpace(model)
            ? throw new JsonException("'model' must be a nonempty model identity.")
            : model;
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