using System.Text.Json;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

/// <summary>
/// Rejects unusable server responses with JSON exceptions.
/// </summary>
internal static class ResponseValidation
{
    /// <summary>
    /// Validates listed models and indexes them by unique, nonempty identity.
    /// </summary>
    internal static Dictionary<string, ModelDto> ValidateModels(ModelsResponseDto response)
    {
        Require(response, "Models response");
        Require(response.Data, "Models response.data");
        Dictionary<string, ModelDto> models = new(StringComparer.Ordinal);
        for (int i = 0; i < response.Data.Count; i++)
        {
            ModelDto dto = response.Data[i];
            ValidateModel(dto, $"Models response.data[{i}]");
            if (!models.TryAdd(dto.Id, dto))
            {
                throw new JsonException($"Models response contains duplicate identity '{dto.Id}'.");
            }
        }

        return models;
    }

    /// <summary>
    /// Validates model identity, status, architecture, and supplied metadata.
    /// </summary>
    internal static void ValidateModel(ModelDto dto, string context)
    {
        Require(dto, context);
        ValidateIdentity(dto.Id, $"{context}.id");
        Require(dto.Status, $"{context}.status");
        Require(dto.Status.Value, $"{context}.status.value");
        ValidateStrings(dto.Status.Args, $"{context}.status.args");
        ValidateArchitecture(dto.Architecture, $"{context}.architecture");
        if (dto.Metadata is { } metadata)
        {
            Require(metadata.FType, $"{context}.meta.ftype");
        }
    }

    /// <summary>
    /// Validates loaded event data, allowing model information to be absent.
    /// </summary>
    internal static void ValidateLoadedData(LoadedDataDto data, string context)
    {
        Require(data, context);
        Require(data.Status, $"{context}.status");
        if (data.Info is { } info)
        {
            ValidateIdentity(info.Id, $"{context}.info.id");
            ValidateArchitecture(info.Architecture, $"{context}.info.architecture");
            Require(info.Meta, $"{context}.info.meta");
            Require(info.Meta.FType, $"{context}.info.meta.ftype");
        }
    }

    /// <summary>
    /// Validates properties needed to update a loaded model.
    /// </summary>
    internal static void ValidateProperties(ModelPropsDto props, string context)
    {
        Require(props, context);
        Require(props.DefaultGenerationSettings, $"{context}.default_generation_settings");
        Require(props.DefaultGenerationSettings.Params, $"{context}.default_generation_settings.params");
        ValidateStrings(props.DefaultGenerationSettings.Params.Samplers, $"{context}.default_generation_settings.params.samplers");
        Require(props.ChatTemplateCaps, $"{context}.chat_template_caps");
        ValidateStrings(props.ChatTemplateCaps.ReasoningEffortLevels, $"{context}.chat_template_caps.reasoning_effort_levels");
        Require(props.Modalities, $"{context}.modalities");
        Require(props.MediaMarker, $"{context}.media_marker");
        Require(props.ModelFtype, $"{context}.model_ftype");
    }

    /// <summary>
    /// Requires architecture data and modality lists without null entries.
    /// </summary>
    private static void ValidateArchitecture(ModelArchitectureDto architecture, string context)
    {
        Require(architecture, context);
        ValidateStrings(architecture.InputModalities, $"{context}.input_modalities");
        ValidateStrings(architecture.OutputModalities, $"{context}.output_modalities");
    }

    /// <summary>
    /// Rejects an empty or whitespace-only model identity.
    /// </summary>
    private static void ValidateIdentity(string identity, string context)
    {
        if (string.IsNullOrWhiteSpace(identity))
        {
            throw new JsonException($"{context} must be a nonempty model identity.");
        }
    }

    /// <summary>
    /// Rejects a null string collection or null entries.
    /// </summary>
    private static void ValidateStrings(IEnumerable<string> values, string context)
    {
        Require(values, context);
        if (values.Any(value => value is null))
        {
            throw new JsonException($"{context} cannot contain null entries.");
        }
    }

    /// <summary>
    /// Rejects a null value and identifies it in the error message.
    /// </summary>
    private static void Require(object? value, string context)
    {
        if (value is null)
        {
            throw new JsonException($"{context} cannot be null.");
        }
    }
}
