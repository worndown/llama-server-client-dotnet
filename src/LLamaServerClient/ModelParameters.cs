namespace LLamaServerClient;

/// <summary>
/// Configures a local llama-server hosting one model.
/// </summary>
public sealed class ModelParameters : ServerParameters
{
    /// <summary>
    /// Gets the required local GGUF file path sent as --model.
    /// </summary>
    public required string Model { get; init; }

    /// <summary>
    /// Gets the optional local multimodal projector GGUF path sent as --mmproj.
    /// </summary>
    public string? Projector { get; init; }
}
