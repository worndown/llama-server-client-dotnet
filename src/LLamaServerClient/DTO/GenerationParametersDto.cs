using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

internal class GenerationParametersDto
{
    [JsonPropertyName("seed")]
    public uint Seed { get; set; }

    [JsonPropertyName("temperature")]
    public double Temperature { get; set; }

    [JsonPropertyName("dynatemp_range")]
    public double DynatempRange { get; set; }

    [JsonPropertyName("dynatemp_exponent")]
    public double DynatempExponent { get; set; }

    [JsonPropertyName("top_k")]
    public int TopK { get; set; }

    [JsonPropertyName("top_p")]
    public double TopP { get; set; }

    [JsonPropertyName("min_p")]
    public double MinP { get; set; }

    [JsonPropertyName("top_n_sigma")]
    public double TopNSigma { get; set; }

    [JsonPropertyName("xtc_probability")]
    public double XtcProbability { get; set; }

    [JsonPropertyName("xtc_threshold")]
    public double XtcThreshold { get; set; }

    [JsonPropertyName("typical_p")]
    public double TypicalP { get; set; }

    [JsonPropertyName("repeat_last_n")]
    public int RepeatLastN { get; set; }

    [JsonPropertyName("repeat_penalty")]
    public double RepeatPenalty { get; set; }

    [JsonPropertyName("presence_penalty")]
    public double PresencePenalty { get; set; }

    [JsonPropertyName("frequency_penalty")]
    public double FrequencyPenalty { get; set; }

    [JsonPropertyName("dry_multiplier")]
    public double DryMultiplier { get; set; }

    [JsonPropertyName("dry_base")]
    public double DryBase { get; set; }

    [JsonPropertyName("dry_allowed_length")]
    public int DryAllowedLength { get; set; }

    [JsonPropertyName("dry_penalty_last_n")]
    public int DryPenaltyLastN { get; set; }

    [JsonPropertyName("mirostat")]
    public int Mirostat { get; set; }

    [JsonPropertyName("mirostat_tau")]
    public double MirostatTau { get; set; }

    [JsonPropertyName("mirostat_eta")]
    public double MirostatEta { get; set; }

    [JsonPropertyName("adaptive_target")]
    public double AdaptiveTarget { get; set; }

    [JsonPropertyName("adaptive_decay")]
    public double AdaptiveDecay { get; set; }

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