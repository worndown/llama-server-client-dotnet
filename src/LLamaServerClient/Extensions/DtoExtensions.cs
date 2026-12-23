namespace LLamaServerClient.Extensions;

using LLamaServerClient.DTO;

/// <summary>
/// Converts server DTOs to public contract types.
/// </summary>
internal static class DtoExtensions
{
    /// <summary>
    /// Copies supported sampling parameters into the public settings record.
    /// </summary>
    public static SamplingSettings AsSamplingSettings(this GenerationParametersDto dto)
    {
        return new SamplingSettings
        {
            Temperature = dto.Temperature,
            TopK = dto.TopK,
            TopP = dto.TopP,
            MinP = dto.MinP,
            XtcProbability = dto.XtcProbability,
            XtcThreshold = dto.XtcThreshold,
            TypicalP = dto.TypicalP,
            RepeatPenalty = dto.RepeatPenalty,
            PresencePenalty = dto.PresencePenalty,
            FrequencyPenalty = dto.FrequencyPenalty,
            DryMultiplier = dto.DryMultiplier,
            DryBase = dto.DryBase,
            DryAllowedLength = dto.DryAllowedLength,
            DryPenaltyLastN = dto.DryPenaltyLastN,
            AdaptiveTarget = dto.AdaptiveTarget,
            AdaptiveDecay = dto.AdaptiveDecay,
            DynaTempRange = dto.DynatempRange,
            DynaTempExponent = dto.DynatempExponent,
            BackendSampling = dto.BackendSampling,
            Samplers = dto.Samplers.AsReadOnly()
        };
    }

    /// <summary>
    /// Converts chat template support flags to model capabilities.
    /// </summary>
    public static ModelCapabilities AsCapabilitiesFlags(this ChatTemplateCapabilitiesDto dto)
    {
        ModelCapabilities capabilities = ModelCapabilities.None;


        if (dto.SupportsTools)
        {
            capabilities |= ModelCapabilities.Tools;
        }

        if (dto.SupportsToolCalls)
        {
            capabilities |= ModelCapabilities.ToolCalls;
        }

        if (dto.SupportsParallelToolCalls)
        {
            capabilities |= ModelCapabilities.ParallelToolCalls;
        }

        if (dto.SupportsSystemRole)
        {
            capabilities |= ModelCapabilities.SystemRole;
        }

        if (dto.SupportsObjectArguments)
        {
            capabilities |= ModelCapabilities.ObjectArguments;
        }

        if (dto.SupportsTypedContent)
        {
            capabilities |= ModelCapabilities.TypedContent;
        }

        if (dto.SupportsStringContent)
        {
            capabilities |= ModelCapabilities.StringContent;
        }

        if (dto.SupportsReasoningEffort)
        {
            capabilities |= ModelCapabilities.ReasoningEffort;
        }

        if (dto.SupportsPreserveReasoning)
        {
            capabilities |= ModelCapabilities.PreserveReasoning;
        }

        return capabilities;
    }

    /// <summary>
    /// Converts input modality support to flags, always including text.
    /// </summary>
    public static ModelModalities AsModalitiesFlags(this ModalitiesDto dto)
    {
        ModelModalities result = ModelModalities.Text;
        if (dto.Vision)
        {
            result |= ModelModalities.Image;
        }

        if (dto.Audio)
        {
            result |= ModelModalities.Audio;
        }

        if (dto.Video)
        {
            result |= ModelModalities.Video;
        }

        if (dto.Decisions)
        {
            result |= ModelModalities.Decisions;
        }

        return result;
    }
}

