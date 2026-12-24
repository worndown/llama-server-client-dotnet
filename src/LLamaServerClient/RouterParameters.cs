namespace LLamaServerClient;

/// <summary>
/// Configures a local llama-server routing requests to models described by a preset.
/// </summary>
public sealed class RouterParameters : ServerParameters
{
    /// <summary>
    /// Gets the required local INI preset path sent as --models-preset.
    /// </summary>
    public required string ModelsPreset { get; init; }

    /// <summary>
    /// Gets the maximum simultaneously loaded models sent as --models-max. Defaults to 1.
    /// </summary>
    /// <remarks>Accepts nonnegative values. Zero allows unlimited loaded models.</remarks>
    public int ModelsMax { get; init; } = 1;
}
