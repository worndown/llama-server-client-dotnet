using System.Text.Json;

namespace LLamaServerClient;

public abstract partial class Model
{
    /// <summary>
    /// Requests loading and waits for Loaded or Sleeping status with initialized properties.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when loading is confirmed.</returns>
    /// <exception cref="HttpRequestException">The request or event connection fails; unsuccessful HTTP responses retain their status code.</exception>
    /// <exception cref="IOException">A response or event stream fails.</exception>
    /// <exception cref="JsonException">A required server response is malformed or unusable.</exception>
    /// <exception cref="InvalidOperationException">The server rejects loading, reports an incompatible state, or no longer lists this model.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels, shutdown interrupts the operation, or HttpClient reaches its native timeout.</exception>
    /// <exception cref="ObjectDisposedException">The operation starts after server disposal.</exception>
    /// <exception cref="TimeoutException">A library-owned property refresh or event recovery deadline expires.</exception>
    /// <remarks>
    /// Terminal event processing failures propagate to active, queued, and future operations with their original types.
    /// Establish a new server connection after a terminal failure. Check the caller token to distinguish caller cancellation from a native HTTP timeout.
    /// Sleeping models satisfy loading once current properties are initialized; this operation does not explicitly wake them.
    /// An Incomplete transition fails loading with InvalidOperationException.
    /// </remarks>
    public Task LoadAsync(CancellationToken cancellationToken = default)
        => this.RunOperationAsync(ModelStatus.Loaded, cancellationToken);
}
