namespace LLamaServerClient;

public abstract partial class Model
{
    /// <summary>Loads model.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task representing async operation.</returns>
    public Task LoadAsync(CancellationToken cancellationToken = default)
        => this.RunOperationAsync(ModelStatus.Loaded, cancellationToken);
}
