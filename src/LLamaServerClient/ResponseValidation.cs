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
    /// Requires one indexed result per input and nonempty, finite vectors with consistent dimensions.
    /// </summary>
    internal static void ValidateEmbeddings(EmbeddingResultDto[] results, int expectedCount)
    {
        Require(results, "Embedding response");
        if (results.Length != expectedCount)
        {
            throw new JsonException($"Embedding response must contain {expectedCount} results; actual count: {results.Length}.");
        }

        bool[] indices = new bool[expectedCount];
        int? dimensions = null;
        for (int i = 0; i < results.Length; i++)
        {
            EmbeddingResultDto result = results[i];
            string context = $"Embedding response[{i}]";
            Require(result, context);
            if (result.Index < 0 || result.Index >= expectedCount || indices[result.Index])
            {
                throw new JsonException($"{context}.index must be unique and between 0 and {expectedCount - 1}.");
            }

            indices[result.Index] = true;
            Require(result.Embedding, $"{context}.embedding");
            if (result.Embedding.Length == 0)
            {
                throw new JsonException($"{context}.embedding must contain at least one vector.");
            }

            for (int j = 0; j < result.Embedding.Length; j++)
            {
                float[] vector = result.Embedding[j];
                string vectorContext = $"{context}.embedding[{j}]";
                Require(vector, vectorContext);
                if (vector.Length == 0)
                {
                    throw new JsonException($"{vectorContext} must be nonempty.");
                }

                dimensions ??= vector.Length;
                if (vector.Length != dimensions)
                {
                    throw new JsonException($"{vectorContext} must contain {dimensions} dimensions; actual count: {vector.Length}.");
                }

                if (vector.Any(value => !float.IsFinite(value)))
                {
                    throw new JsonException($"{vectorContext} must contain only finite values.");
                }
            }
        }
    }

    /// <summary>
    /// Requires the Jina envelope, usage, and an ordered, unique subset of original document indices.
    /// </summary>
    internal static void ValidateReranking(RerankingResponseDto response, int documentCount, int? topN)
    {
        Require(response, "Reranking response");
        ValidateIdentity(response.Model, "Reranking response.model");
        if (!string.Equals(response.Object, "list", StringComparison.Ordinal))
        {
            throw new JsonException("Reranking response.object must be list.");
        }

        Require(response.Usage, "Reranking response.usage");
        if (response.Usage.PromptTokens < 0 || response.Usage.TotalTokens < 0)
        {
            throw new JsonException("Reranking response.usage token counts must be nonnegative.");
        }

        Require(response.Results, "Reranking response.results");
        int expectedCount = Math.Min(topN ?? documentCount, documentCount);
        if (response.Results.Length != expectedCount)
        {
            throw new JsonException($"Reranking response must contain {expectedCount} results; actual count: {response.Results.Length}.");
        }

        bool[] indices = new bool[documentCount];
        double previousScore = double.PositiveInfinity;
        for (int i = 0; i < response.Results.Length; i++)
        {
            RerankingResultDto result = response.Results[i];
            string context = $"Reranking response.results[{i}]";
            Require(result, context);
            if (result.Index < 0 || result.Index >= documentCount || indices[result.Index])
            {
                throw new JsonException($"{context}.index must be unique and between 0 and {documentCount - 1}.");
            }

            indices[result.Index] = true;
            if (!double.IsFinite(result.RelevanceScore))
            {
                throw new JsonException($"{context}.relevance_score must be finite.");
            }

            if (result.RelevanceScore > previousScore)
            {
                throw new JsonException($"{context}.relevance_score must be in non-increasing order.");
            }

            previousScore = result.RelevanceScore;
        }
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
