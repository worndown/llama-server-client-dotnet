namespace LLamaServerClient;

/// <summary>
/// Contains the supported sampling settings reported by the server.
/// </summary>
public sealed record SamplingSettings
{
    /// <summary>
    /// The sampling temperature controlling token probability sharpness.
    /// </summary>
    public float Temperature { get; init; }

    /// <summary>
    /// The maximum number of highest-probability token candidates.
    /// </summary>
    public int TopK { get; init; }

    /// <summary>
    /// The cumulative probability threshold for nucleus sampling.
    /// </summary>
    public float TopP { get; init; }

    /// <summary>
    /// The minimum token probability relative to the most likely token.
    /// </summary>
    public float MinP { get; init; }

    /// <summary>
    /// The probability of applying exclude-top-choices sampling.
    /// </summary>
    public float XtcProbability { get; init; }

    /// <summary>
    /// The probability threshold for exclude-top-choices sampling.
    /// </summary>
    public float XtcThreshold { get; init; }

    /// <summary>
    /// The probability threshold for locally typical sampling.
    /// </summary>
    public float TypicalP { get; init; }

    /// <summary>
    /// The penalty applied to repeated tokens.
    /// </summary>
    public float RepeatPenalty { get; init; }

    /// <summary>
    /// The penalty applied to tokens already present in the context.
    /// </summary>
    public float PresencePenalty { get; init; }

    /// <summary>
    /// The penalty scaled by a token's frequency in the context.
    /// </summary>
    public float FrequencyPenalty { get; init; }

    /// <summary>
    /// The strength of DRY sequence repetition penalties.
    /// </summary>
    public float DryMultiplier { get; init; }

    /// <summary>
    /// The exponential base for DRY sequence repetition penalties.
    /// </summary>
    public float DryBase { get; init; }

    /// <summary>
    /// The repeated sequence length allowed before DRY penalization.
    /// </summary>
    public int DryAllowedLength { get; init; }

    /// <summary>
    /// The recent token window used for DRY penalties.
    /// </summary>
    public int DryPenaltyLastN { get; init; }

    /// <summary>
    /// The target probability used by adaptive sampling.
    /// </summary>
    public float AdaptiveTarget { get; init; }

    /// <summary>
    /// The decay rate used by adaptive sampling.
    /// </summary>
    public float AdaptiveDecay { get; init; }

    /// <summary>
    /// The range for dynamic temperature adjustment.
    /// </summary>
    public float DynaTempRange { get; init; }

    /// <summary>
    /// The exponent controlling dynamic temperature adjustment.
    /// </summary>
    public float DynaTempExponent { get; init; }

    /// <summary>
    /// Whether sampling is performed by the model backend.
    /// </summary>
    public bool BackendSampling { get; init; }

    /// <summary>
    /// The ordered sampling stages used by the server.
    /// </summary>
    public IReadOnlyList<string> Samplers { get; init; } = [];
}
