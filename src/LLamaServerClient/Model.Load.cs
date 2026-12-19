using System.Net;
using System.Text.Json;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

public abstract partial class Model
{
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>
    /// Loads model.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task representing async operation.</returns>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        TaskCompletionSource<ModelStatus>? completion = null;
        try
        {
            lock (this.statusLock)
            {
                completion = new TaskCompletionSource<ModelStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
                this.statusCompletionSource = completion;
            }

            JsonResponse<JsonElement> response = await this.Client.SendWithJsonAsync<JsonElement>(
                HttpMethod.Post,
                "models/load",
                new { model = this.Id },
                ensureSuccess: false,
                cancellationToken).ConfigureAwait(false);

            if (response.Status == HttpStatusCode.OK)
            {
                // HTTP/200 response means model loading has started
                SuccessResponseDto? success = response.Value.Deserialize<SuccessResponseDto>();
                if (success is null || !success.Success)
                {
                    throw new LLamaServerException("Unexpected HTTP/200 response.", response.Json);
                }
                
                lock (this.statusLock)
                {
                    if (!completion.Task.IsCompleted && this.status == ModelStatus.Loaded)
                    {
                        completion.TrySetResult(ModelStatus.Loaded);
                    }
                }

                ModelStatus result = await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (result != ModelStatus.Loaded)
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

            throw new LLamaServerException($"Error loading '{this.Id}'. HTTP/{error.Error.Code}: {error.Error.Message}.");
        }
        finally
        {
            lock (this.statusLock)
            {
                if (ReferenceEquals(this.statusCompletionSource, completion))
                {
                    this.statusCompletionSource = null;
                }
            }

            this.gate.Release();
        }
    }
}
