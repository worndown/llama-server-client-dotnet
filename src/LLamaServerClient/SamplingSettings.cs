namespace LLamaServerClient;

/// <summary>
/// Sampling settings.
/// </summary>
public sealed record SamplingSettings
{
    public float Temperature { get; init; }
    public int TopK { get; init; }
    public float TopP { get; init; }
    public float MinP { get; init; }
    public float XtcProbability { get; init; }
    public float XtcThreshold { get; init; }
    public float TypicalP { get; init; }
    public float RepeatPenalty { get; init; }
    public float PresencePenalty { get; init; }
    public float FrequencyPenalty { get; init; }
    public float DryMultiplier { get; init; }
    public float DryBase { get; init; }
    public int DryAllowedLength { get; init; }
    public int DryPenaltyLastN { get; init; }
    public float AdaptiveTarget { get; init; }
    public float AdaptiveDecay { get; init; }
    public float DynaTempRange { get; init; }
    public float DynaTempExponent { get; init; }
    public bool BackendSampling { get; init; }
    public IReadOnlyList<string> Samplers { get; init; } = [];
}
