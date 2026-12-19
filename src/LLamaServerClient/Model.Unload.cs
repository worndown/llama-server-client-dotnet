using System.Text.Json;

namespace LLamaServerClient;

public abstract partial class Model
{
    /// <summary>
    /// Requests unloading and waits for Unloaded or Incomplete status, or accepts an already-stopped model.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when unloading is confirmed or the model is already stopped.</returns>
    /// <exception cref="HttpRequestException">The request or event connection fails; unsuccessful HTTP responses retain their status code.</exception>
    /// <exception cref="IOException">A response or event stream fails.</exception>
    /// <exception cref="JsonException">A required server response is malformed or unusable.</exception>
    /// <exception cref="InvalidOperationException">The server rejects unloading, reports an incompatible state, or no longer lists this model.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels, shutdown interrupts the operation, or HttpClient reaches its native timeout.</exception>
    /// <exception cref="ObjectDisposedException">The operation starts after server disposal.</exception>
    /// <exception cref="TimeoutException">A library-owned event recovery deadline expires.</exception>
    /// <remarks>
    /// An HTTP 400 with server code 400 and message "model is not running" is accepted without waiting for an event.
    /// Terminal event processing failures propagate to active, queued, and future operations with their original types.
    /// Establish a new server connection after a terminal failure. Check the caller token to distinguish caller cancellation from a native HTTP timeout.
    /// </remarks>
    public Task UnloadAsync(CancellationToken cancellationToken = default)
        => this.RunOperationAsync(ModelStatus.Unloaded, cancellationToken);
}
