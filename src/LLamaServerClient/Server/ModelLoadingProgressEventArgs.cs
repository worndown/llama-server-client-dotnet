namespace LLamaServerClient.Server;

/// <summary>
/// Describes one model loading progress update reported by the server.
/// </summary>
public sealed class ModelLoadingProgressEventArgs : EventArgs
{
    /// <summary>
    /// Creates an immutable notification with a read-only copy of the supplied stages.
    /// </summary>
    /// <param name="modelId">The exact server model ID, including before discovery.</param>
    /// <param name="stage">The stage being started, or null when omitted.</param>
    /// <param name="current">The current stage, or null when omitted.</param>
    /// <param name="stages">The reported loading stages, or null when omitted.</param>
    /// <param name="value">The reported progress value, or null when omitted.</param>
    /// <exception cref="ArgumentNullException">modelId is null.</exception>
    public ModelLoadingProgressEventArgs(
        string modelId,
        string? stage = null,
        string? current = null,
        IEnumerable<string>? stages = null,
        double? value = null)
    {
        ArgumentNullException.ThrowIfNull(modelId);
        this.ModelId = modelId;
        this.Stage = stage;
        this.Current = current;
        this.Stages = stages is null ? null : Array.AsReadOnly(stages.ToArray());
        this.Value = value;
    }

    /// <summary>
    /// Gets the exact server model ID, which may differ from a single-model client's normalized Model.Id.
    /// </summary>
    public string ModelId { get; }

    /// <summary>
    /// Gets the stage being started, or null when the server omitted it.
    /// </summary>
    public string? Stage { get; }

    /// <summary>
    /// Gets the current stage, or null when the server omitted it.
    /// </summary>
    public string? Current { get; }

    /// <summary>
    /// Gets a read-only snapshot of the reported stages, or null when the server omitted them.
    /// </summary>
    public IReadOnlyList<string>? Stages { get; }

    /// <summary>
    /// Gets the reported progress value without rounding or clamping, or null when the server omitted it.
    /// </summary>
    public double? Value { get; }
}