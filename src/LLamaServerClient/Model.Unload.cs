namespace LLamaServerClient;

public abstract partial class Model
{
    /// <summary>Unloads model.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task representing async operation.</returns>
    public Task UnloadAsync(CancellationToken cancellationToken = default)
        => this.RunOperationAsync(ModelStatus.Unloaded, cancellationToken);
}
