using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace LLamaServerClient;

public abstract partial class Model
{
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>
    /// Captures a terminal failure and fails active, queued, and future operations.
    /// </summary>
    internal void FailOperations(Exception failure) => this.FailOperations(ExceptionDispatchInfo.Capture(failure));

    /// <summary>
    /// Retains the first terminal failure and cancels all operations.
    /// </summary>
    internal void FailOperations(ExceptionDispatchInfo failure)
    {
        lock (this.statusLock)
        {
            this.terminalFailure ??= failure;
            this.terminalFailureCancellation.Cancel();
        }
    }

    /// <summary>
    /// Fails an incomplete operation, optionally limiting the failure to a target status.
    /// </summary>
    internal void FailPendingOperation(Exception failure, ModelStatus? target = null)
    {
        lock (this.statusLock)
        {
            if (this.operation is { } current && !current.Completion.Task.IsCompleted &&
                (target is null || current.Target == target))
            {
                current.Failure ??= ExceptionDispatchInfo.Capture(failure);
                current.FailureCancellation.Cancel();
            }
        }
    }

    /// <summary>
    /// Cancels the pending completion using the server lifetime token.
    /// </summary>
    internal void CancelPendingOperation()
    {
        lock (this.statusLock)
        {
            this.operation?.Completion.TrySetCanceled(this.lifetimeToken);
        }
    }

    /// <summary>
    /// Serializes a load or unload request and awaits the target status with linked cancellation.
    /// </summary>
    private async Task RunOperationAsync(ModelStatus target, CancellationToken callerToken)
    {
        callerToken.ThrowIfCancellationRequested();
        if (this.lifetimeToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(LLamaServer));
        }

        lock (this.statusLock)
        {
            if (this.terminalFailure is { } failure)
            {
                failure.Throw();
            }
        }

        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            callerToken, this.lifetimeToken, this.terminalFailureCancellation.Token);
        OperationRegistration? registration = null;
        bool acquired = false;

        try
        {
            await this.gate.WaitAsync(cancellation.Token).ConfigureAwait(false);
            acquired = true;
            lock (this.statusLock)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                // CancelAsync can release the active waiter before linked-token callbacks run.
                this.lifetimeToken.ThrowIfCancellationRequested();
                registration = new OperationRegistration(target);
                this.operation = registration;
            }

            using CancellationTokenSource requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellation.Token, registration.FailureCancellation.Token);
            CancellationToken token = requestCancellation.Token;
            bool load = target == ModelStatus.Loaded;
            
            Response<JsonElement> response = await this.Client.SendWithResponseAsync<JsonElement>(
                HttpMethod.Post,
                load ? "models/load" : "models/unload",
                new { model = this.Id },
                ensureSuccess: true,
                token,
                tolerateError: (code, error)
                    => !load &&
                       code == HttpStatusCode.BadRequest &&
                       error is { Code: 400 } &&
                       string.Equals(error.Message, "model is not running", StringComparison.OrdinalIgnoreCase))
                .ConfigureAwait(false);
            
            token.ThrowIfCancellationRequested();
            this.lifetimeToken.ThrowIfCancellationRequested();

            if ((int)response.Status is >= 200 and <= 299)
            {
                string operationName = load ? "loading" : "unloading";
                if (response.Value.ValueKind != JsonValueKind.Object ||
                    !response.Value.TryGetProperty("success", out JsonElement value) ||
                    value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new JsonException($"Response for {operationName} model '{this.Id}' must be an object containing boolean 'success'.");
                }

                if (!value.GetBoolean())
                {
                    throw new InvalidOperationException($"Server reported success: false when {operationName} model '{this.Id}'.");
                }

                lock (this.statusLock)
                {
                    if (!registration.Completion.Task.IsCompleted && this.status == target)
                    {
                        registration.Completion.TrySetResult(target);
                    }
                }

                ModelStatus result = await registration.Completion.Task.WaitAsync(token).ConfigureAwait(false);
                if (result != target)
                {
                    throw new InvalidOperationException($"Error {operationName} model '{this.Id}': expected {target}, received {result}.");
                }

                return;
            }
        }
        catch (Exception error)
        {
            if (error is OperationCanceledException)
            {
                callerToken.ThrowIfCancellationRequested();
            }

            lock (this.statusLock)
            {
                if ((this.terminalFailure ?? registration?.Failure) is { } failure)
                {
                    callerToken.ThrowIfCancellationRequested();
                    failure.Throw();
                }
            }

            if (this.lifetimeToken.IsCancellationRequested &&
                error is HttpRequestException or IOException or ObjectDisposedException)
            {
                callerToken.ThrowIfCancellationRequested();
                throw new OperationCanceledException("The server is shutting down.", error, this.lifetimeToken);
            }

            throw;
        }
        finally
        {
            lock (this.statusLock)
            {
                if (ReferenceEquals(this.operation, registration))
                {
                    this.operation = null;
                }

                registration?.FailureCancellation.Dispose();
            }

            if (acquired)
            {
                this.gate.Release();
            }
        }
    }

    /// <summary>
    /// Tracks the target, completion, and failure of one model operation.
    /// </summary>
    /// <param name="target">The status expected when the operation completes.</param>
    private sealed class OperationRegistration(ModelStatus target)
    {
        /// <summary>
        /// The status required for successful completion.
        /// </summary>
        public ModelStatus Target { get; } = target;

        /// <summary>
        /// The completion signaled by a loaded or unloaded transition.
        /// </summary>
        public TaskCompletionSource<ModelStatus> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        
        /// <summary>
        /// The cancellation source used to interrupt a failed operation.
        /// </summary>
        public CancellationTokenSource FailureCancellation { get; } = new();
        
        /// <summary>
        /// The first operation failure, preserved for rethrowing.
        /// </summary>
        public ExceptionDispatchInfo? Failure { get; set; }
    }
}
