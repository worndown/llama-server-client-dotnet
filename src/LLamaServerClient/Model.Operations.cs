using System.Net;
using System.Text.Json;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

public abstract partial class Model
{
    private readonly SemaphoreSlim gate = new(1, 1);

    // Cancellation and registration cleanup share statusLock, so a failure cannot
    // cancel a source that the operation has already disposed.
    internal void FailOperations(LLamaServerException failure)
    {
        lock (this.statusLock)
        {
            this.terminalFailure ??= failure;
            this.terminalFailureCancellation.Cancel();
        }
    }

    internal void FailPendingOperation(LLamaServerException failure, ModelStatus? target = null)
    {
        lock (this.statusLock)
        {
            if (this.operation is { } current && !current.Completion.Task.IsCompleted &&
                (target is null || current.Target == target))
            {
                current.Failure ??= failure;
                current.FailureCancellation.Cancel();
            }
        }
    }

    internal void CancelPendingOperation()
    {
        lock (this.statusLock)
        {
            this.operation?.Completion.TrySetCanceled(this.lifetimeToken);
        }
    }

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
                throw failure;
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
            JsonResponse<JsonElement> response = await this.Client.SendWithJsonAsync<JsonElement>(
                HttpMethod.Post, load ? "models/load" : "models/unload", new { model = this.Id },
                ensureSuccess: false, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            this.lifetimeToken.ThrowIfCancellationRequested();

            if (response.Status == HttpStatusCode.OK)
            {
                bool success = load
                    ? response.Value.Deserialize<SuccessResponseDto>() is { Success: true }
                    : response.Value.TryGetProperty("success", out JsonElement value) && value.GetBoolean();
                if (!success)
                {
                    throw load
                        ? new LLamaServerException("Unexpected HTTP/200 response.", response.Json)
                        : new LLamaServerException($"Error unloading model '{this.Id}'.");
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
                    throw new LLamaServerException($"Unexpected model status: {result}.");
                }

                return;
            }

            ErrorResponseDto? error = response.Value.Deserialize<ErrorResponseDto>();
            if (error is null)
            {
                throw new LLamaServerException("Unexpected response JSON.", response.Json);
            }

            if (load || error.Error.Code != 400 ||
                !error.Error.Message.Equals("model is not running", StringComparison.OrdinalIgnoreCase))
            {
                throw new LLamaServerException(
                    $"Error {(load ? "loading" : "unloading")} '{this.Id}'. HTTP/{error.Error.Code}: {error.Error.Message}.");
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
                    throw failure;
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

    private sealed class OperationRegistration(ModelStatus target)
    {
        public ModelStatus Target { get; } = target;
        public TaskCompletionSource<ModelStatus> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource FailureCancellation { get; } = new();
        public LLamaServerException? Failure { get; set; }
    }
}
