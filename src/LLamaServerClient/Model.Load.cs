using System.Net;
using System.Text.Json;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

public abstract partial class Model
{
    private readonly SemaphoreSlim gate = new(1, 1);

    private ManualResetEventSlim? loadedEvent;

    /// <summary>
    /// Loads model.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task representing async operation.</returns>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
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
                
                // Create event and wait for the model to load
                this.loadedEvent = new ManualResetEventSlim();
                this.loadedEvent.Wait(cancellationToken);
                if (this.Status != ModelStatus.Loaded)
                {
                    throw new LLamaServerException($"Unexpected model status: {this.Status}.");
                }

                return;
            }

            ErrorResponseDto error = response.Value.Deserialize<ErrorResponseDto>() ??
                                     throw new LLamaServerException("Error parsing error response.", response.Json);
            if (error.Error.Code == 400 && error.Error.Message.Equals("model is already running", StringComparison.OrdinalIgnoreCase))
            {
                // Refresh properties since model could have been loaded from "outside"
                await this.RefreshModelPropsAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            // or 503 if model loading is in progress.
            if (error.Error.Code == 503 && error.Error.Message.Equals("Loading model", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            throw new LLamaServerException($"Error loading '{this.Id}': HTTP/{error.Error.Code}, {error.Error.Message}.");
        }
        finally
        {
            this.loadedEvent?.Dispose();
            this.gate.Release();
        }
    }
}