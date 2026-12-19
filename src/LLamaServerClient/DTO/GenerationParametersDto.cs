using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLamaServerClient.DTO;

/// <summary>
/// Contains generation and sampling parameters reported by the server.
/// </summary>
internal class GenerationParametersDto
{
    /// <summary>
    /// The random seed used for generation.
    /// </summary>
    [JsonPropertyName("seed")]
    public uint Seed { get; set; }

    /// <summary>
    /// The sampling temperature controlling token probability sharpness.
    /// </summary>
    [JsonPropertyName("temperature")]
    public float Temperature { get; set; }

    /// <summary>
    /// The range for dynamic temperature adjustment.
    /// </summary>
    [JsonPropertyName("dynatemp_range")]
    public float DynatempRange { get; set; }

    /// <summary>
    /// The exponent controlling dynamic temperature adjustment.
    /// </summary>
    [JsonPropertyName("dynatemp_exponent")]
    public float DynatempExponent { get; set; }

    /// <summary>
    /// The maximum number of highest-probability token candidates.
    /// </summary>
    [JsonPropertyName("top_k")]
    public int TopK { get; set; }

    /// <summary>
    /// The cumulative probability threshold for nucleus sampling.
    /// </summary>
    [JsonPropertyName("top_p")]
    public float TopP { get; set; }

    /// <summary>
    /// The minimum token probability relative to the most likely token.
    /// </summary>
    [JsonPropertyName("min_p")]
    public float MinP { get; set; }

    /// <summary>
    /// The standard-deviation threshold for top-n-sigma sampling.
    /// </summary>
    [JsonPropertyName("top_n_sigma")]
    public float TopNSigma { get; set; }

    /// <summary>
    /// The probability of applying exclude-top-choices sampling.
    /// </summary>
    [JsonPropertyName("xtc_probability")]
    public float XtcProbability { get; set; }

    /// <summary>
    /// The probability threshold for exclude-top-choices sampling.
    /// </summary>
    [JsonPropertyName("xtc_threshold")]
    public float XtcThreshold { get; set; }

    /// <summary>
    /// The probability threshold for locally typical sampling.
    /// </summary>
    [JsonPropertyName("typical_p")]
    public float TypicalP { get; set; }

    /// <summary>
    /// The recent token window used for repetition penalties.
    /// </summary>
    [JsonPropertyName("repeat_last_n")]
    public int RepeatLastN { get; set; }

    /// <summary>
    /// The penalty applied to repeated tokens.
    /// </summary>
    [JsonPropertyName("repeat_penalty")]
    public float RepeatPenalty { get; set; }

    /// <summary>
    /// The penalty applied to tokens already present in the context.
    /// </summary>
    [JsonPropertyName("presence_penalty")]
    public float PresencePenalty { get; set; }

    /// <summary>
    /// The penalty scaled by a token's frequency in the context.
    /// </summary>
    [JsonPropertyName("frequency_penalty")]
    public float FrequencyPenalty { get; set; }

    /// <summary>
    /// The strength of DRY sequence repetition penalties.
    /// </summary>
    [JsonPropertyName("dry_multiplier")]
    public float DryMultiplier { get; set; }

    /// <summary>
    /// The exponential base for DRY sequence repetition penalties.
    /// </summary>
    [JsonPropertyName("dry_base")]
    public float DryBase { get; set; }

    /// <summary>
    /// The repeated sequence length allowed before DRY penalization.
    /// </summary>
    [JsonPropertyName("dry_allowed_length")]
    public int DryAllowedLength { get; set; }

    /// <summary>
    /// The recent token window used for DRY penalties.
    /// </summary>
    [JsonPropertyName("dry_penalty_last_n")]
    public int DryPenaltyLastN { get; set; }

    /// <summary>
    /// The Mirostat sampling mode.
    /// </summary>
    [JsonPropertyName("mirostat")]
    public int Mirostat { get; set; }

    /// <summary>
    /// The target surprise for Mirostat sampling.
    /// </summary>
    [JsonPropertyName("mirostat_tau")]
    public float MirostatTau { get; set; }

    /// <summary>
    /// The learning rate for Mirostat sampling.
    /// </summary>
    [JsonPropertyName("mirostat_eta")]
    public float MirostatEta { get; set; }

    /// <summary
    /// >The target probability used by adaptive sampling.
    /// </summary>
    [JsonPropertyName("adaptive_target")]
    public float AdaptiveTarget { get; set; }

    /// <summary>
    /// The decay rate used by adaptive sampling.
    /// </summary>
    [JsonPropertyName("adaptive_decay")]
    public float AdaptiveDecay { get; set; }

    /// <summary>
    /// The maximum output token count reported as max_tokens.
    /// </summary>
    [JsonPropertyName("max_tokens")]
    public int MaxTokens { get; set; }

    /// <summary>
    /// The prediction token limit reported as n_predict.
    /// </summary>
    [JsonPropertyName("n_predict")]
    public int PredictCount { get; set; }

    /// <summary>
    /// The initial prompt token count retained during context shifts.
    /// </summary>
    [JsonPropertyName("n_keep")]
    public int KeepCount { get; set; }

    /// <summary>
    /// The token count discarded during context shifts.
    /// </summary>
    [JsonPropertyName("n_discard")]
    public int DiscardCount { get; set; }

    /// <summary>
    /// Whether end-of-sequence tokens are ignored.
    /// </summary>
    [JsonPropertyName("ignore_eos")]
    public bool IgnoreEos { get; set; }

    /// <summary>
    /// Whether generation responses are streamed.
    /// </summary>
    [JsonPropertyName("stream")]
    public bool Stream { get; set; }

    /// <summary>
    /// The number of token probabilities requested per generated token.
    /// </summary>
    [JsonPropertyName("n_probs")]
    public int ProbabilityCount { get; set; }

    /// <summary>
    /// The minimum number of candidates retained by probability filters.
    /// </summary>
    [JsonPropertyName("min_keep")]
    public int MinKeep { get; set; }

    /// <summary>
    /// The chat format selected by the server.
    /// </summary>
    [JsonPropertyName("chat_format")]
    public string ChatFormat { get; set; } = string.Empty;

    /// <summary>
    /// The format used for reasoning output.
    /// </summary>
    [JsonPropertyName("reasoning_format")]
    public string ReasoningFormat { get; set; } = string.Empty;

    /// <summary>
    /// Whether reasoning is included in message content.
    /// </summary>
    [JsonPropertyName("reasoning_in_content")]
    public bool ReasoningInContent { get; set; }

    /// <summary>
    /// The prompt suffix used to begin generation.
    /// </summary>
    [JsonPropertyName("generation_prompt")]
    public string GenerationPrompt { get; set; } = string.Empty;

    /// <summary>
    /// The ordered sampling stages used by the server.
    /// </summary>
    [JsonPropertyName("samplers")]
    public List<string> Samplers { get; set; } = new();

    /// <summary>
    /// The configured speculative decoding types.
    /// </summary>
    [JsonPropertyName("speculative.types")]
    public string SpeculativeTypes { get; set; } = string.Empty;

    /// <summary>
    /// Whether timing information is reported for each token.
    /// </summary>
    [JsonPropertyName("timings_per_token")]
    public bool TimingsPerToken { get; set; }

    /// <summary>
    /// Whether reported probabilities reflect sampling filters.
    /// </summary>
    [JsonPropertyName("post_sampling_probs")]
    public bool PostSamplingProbs { get; set; }

    /// <summary>
    /// Whether sampling is performed by the model backend.
    /// </summary>
    [JsonPropertyName("backend_sampling")]
    public bool BackendSampling { get; set; }

    /// <summary>
    /// The server's LoRA adapter configurations.
    /// </summary>
    [JsonPropertyName("lora")]
    public List<JsonElement> Lora { get; set; } = new();
}
