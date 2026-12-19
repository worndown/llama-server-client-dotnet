using System.Net;
using System.Text.Json;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

public abstract partial class Model
{
    /// <summary>
    /// Unloads model.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task representing async operation.</returns>
    public async Task UnloadAsync(CancellationToken cancellationToken = default)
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
                "models/unload",
                new { model = this.Id },
                ensureSuccess: false,
                cancellationToken).ConfigureAwait(false);

            if (response.Status == HttpStatusCode.OK)
            {
                if (response.Value.TryGetProperty("success", out JsonElement elem) && elem.GetBoolean())
                {
                    lock (this.statusLock)
                    {
                        if (!completion.Task.IsCompleted && this.status == ModelStatus.Unloaded)
                        {
                            completion.TrySetResult(ModelStatus.Unloaded);
                        }
                    }

                    ModelStatus result = await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (result != ModelStatus.Unloaded)
                    {
                        throw new LLamaServerException($"Unexpected model status: {result}.");
                    }

                    return;
                }
                
                throw new LLamaServerException($"Error unloading model '{this.Id}'.");
            }

            ErrorResponseDto? error = response.Value.Deserialize<ErrorResponseDto>();
            if (error is null)
            {
                throw new LLamaServerException("Unexpected response JSON.", response.Json);
            }

            if (error.Error.Code != 400 && !error.Error.Message.Equals("model is not running", StringComparison.OrdinalIgnoreCase))
            {
                throw new LLamaServerException($"Error unloading '{this.Id}'. HTTP/{error.Error.Code}: {error.Error.Message}.");
            }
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
