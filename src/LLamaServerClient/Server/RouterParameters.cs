namespace LLamaServerClient.Server;

/// <summary>
/// Configures a local llama-server routing requests to models described by a preset.
/// </summary>
public sealed class RouterParameters : ServerParameters
{
    /// <summary>
    /// Gets the required local INI preset path sent as --models-preset.
    /// </summary>
    /// <remarks>
    /// Relative paths resolve against the captured application working directory, also used for the child.
    /// llama-server interprets paths inside the unchanged INI against that directory and validates preset syntax.
    /// </remarks>
    public required string ModelsPreset { get; init; }

    /// <summary>
    /// Gets the maximum simultaneously loaded models sent as --models-max. Defaults to 1.
    /// </summary>
    /// <remarks>Accepts nonnegative values. Zero allows unlimited loaded models.</remarks>
    public int ModelsMax { get; init; } = 1;
}