namespace LLamaServerClient.Server;

/// <summary>
/// Configures a local llama-server hosting one model.
/// </summary>
public sealed class ModelParameters : ServerParameters
{
    /// <summary>
    /// Gets the required local GGUF file path sent as --model.
    /// </summary>
    /// <remarks>Relative paths resolve against the captured application working directory. llama-server validates GGUF contents.</remarks>
    public required string Model { get; init; }

    /// <summary>
    /// Gets the optional local multimodal projector GGUF path sent as --mmproj.
    /// </summary>
    /// <remarks>A supplied file must exist. Relative paths resolve against the captured application working directory.</remarks>
    public string? Projector { get; init; }
}