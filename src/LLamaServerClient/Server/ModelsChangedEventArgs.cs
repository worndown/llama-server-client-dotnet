namespace LLamaServerClient.Server;

/// <summary>
/// Describes the additions and removals in one committed model registry update.
/// </summary>
public sealed class ModelsChangedEventArgs : EventArgs
{
    /// <summary>
    /// Creates a notification with read-only copies of the supplied model collections.
    /// </summary>
    /// <param name="addedModels">The models added to the registry.</param>
    /// <param name="removedModels">The models removed from the registry.</param>
    public ModelsChangedEventArgs(IEnumerable<Model> addedModels, IEnumerable<Model> removedModels)
    {
        ArgumentNullException.ThrowIfNull(addedModels);
        ArgumentNullException.ThrowIfNull(removedModels);
        this.AddedModels = Array.AsReadOnly(addedModels.ToArray());
        this.RemovedModels = Array.AsReadOnly(removedModels.ToArray());
    }

    /// <summary>
    /// Gets the models added to the registry.
    /// </summary>
    public IReadOnlyList<Model> AddedModels { get; }

    /// <summary>
    /// Gets the models removed from the registry.
    /// </summary>
    public IReadOnlyList<Model> RemovedModels { get; }
}