using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

internal class GenerationParametersDto
{
    [JsonPropertyName("seed")]
    public uint Seed { get; set; }

    [JsonPropertyName("temperature")]
    public float Temperature { get; set; }

    [JsonPropertyName("dynatemp_range")]
    public float DynatempRange { get; set; }

    [JsonPropertyName("dynatemp_exponent")]
    public float DynatempExponent { get; set; }

    [JsonPropertyName("top_k")]
    public int TopK { get; set; }

    [JsonPropertyName("top_p")]
    public float TopP { get; set; }

    [JsonPropertyName("min_p")]
    public float MinP { get; set; }

    [JsonPropertyName("top_n_sigma")]
    public float TopNSigma { get; set; }

    [JsonPropertyName("xtc_probability")]
    public float XtcProbability { get; set; }

    [JsonPropertyName("xtc_threshold")]
    public float XtcThreshold { get; set; }

    [JsonPropertyName("typical_p")]
    public float TypicalP { get; set; }

    [JsonPropertyName("repeat_last_n")]
    public int RepeatLastN { get; set; }

    [JsonPropertyName("repeat_penalty")]
    public float RepeatPenalty { get; set; }

    [JsonPropertyName("presence_penalty")]
    public float PresencePenalty { get; set; }

    [JsonPropertyName("frequency_penalty")]
    public float FrequencyPenalty { get; set; }

    [JsonPropertyName("dry_multiplier")]
    public float DryMultiplier { get; set; }

    [JsonPropertyName("dry_base")]
    public float DryBase { get; set; }

    [JsonPropertyName("dry_allowed_length")]
    public int DryAllowedLength { get; set; }

    [JsonPropertyName("dry_penalty_last_n")]
    public int DryPenaltyLastN { get; set; }

    [JsonPropertyName("mirostat")]
    public int Mirostat { get; set; }

    [JsonPropertyName("mirostat_tau")]
    public float MirostatTau { get; set; }

    [JsonPropertyName("mirostat_eta")]
    public float MirostatEta { get; set; }

    [JsonPropertyName("adaptive_target")]
    public float AdaptiveTarget { get; set; }

    [JsonPropertyName("adaptive_decay")]
    public float AdaptiveDecay { get; set; }

    [JsonPropertyName("max_tokens")]
    public int MaxTokens { get; set; }

    [JsonPropertyName("n_predict")]
    public int PredictCount { get; set; }

    [JsonPropertyName("n_keep")]
    public int KeepCount { get; set; }

    [JsonPropertyName("n_discard")]
    public int DiscardCount { get; set; }

    [JsonPropertyName("ignore_eos")]
    public bool IgnoreEos { get; set; }

    [JsonPropertyName("stream")]
    public bool Stream { get; set; }

    [JsonPropertyName("n_probs")]
    public int ProbabilityCount { get; set; }

    [JsonPropertyName("min_keep")]
    public int MinKeep { get; set; }

    [JsonPropertyName("chat_format")]
    public string ChatFormat { get; set; } = string.Empty;

    [JsonPropertyName("reasoning_format")]
    public string ReasoningFormat { get; set; } = string.Empty;

    [JsonPropertyName("reasoning_in_content")]
    public bool ReasoningInContent { get; set; }

    [JsonPropertyName("generation_prompt")]
    public string GenerationPrompt { get; set; } = string.Empty;

    [JsonPropertyName("samplers")]
    public List<string> Samplers { get; set; } = new();

    [JsonPropertyName("speculative.types")]
    public string SpeculativeTypes { get; set; } = string.Empty;

    [JsonPropertyName("timings_per_token")]
    public bool TimingsPerToken { get; set; }

    [JsonPropertyName("post_sampling_probs")]
    public bool PostSamplingProbs { get; set; }

    [JsonPropertyName("backend_sampling")]
    public bool BackendSampling { get; set; }

    [JsonPropertyName("lora")]
    public List<JsonElement> Lora { get; set; } = new();
}