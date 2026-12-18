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
        JsonResponse<JsonElement> response = await this.Client.SendWithJsonAsync<JsonElement>(
            HttpMethod.Post,
            "models/unload",
            new { model = this.Id },
            ensureSuccess: false,
            cancellationToken).ConfigureAwait(false);

        if (response.Status == HttpStatusCode.OK && response.Value.TryGetProperty("success", out JsonElement elem))
        {
            if (elem.GetBoolean())
            {
                return;
            }

            throw new LLamaServerException($"Error unloading model '{this.Id}'.");
        }

        ErrorResponseDto error = response.Value.Deserialize<ErrorResponseDto>() ??
                                 throw new LLamaServerException($"Error unloading model '{this.Id}': unexpected json response.", response.Json);

        if (error.Error.Code != 400 && !error.Error.Message.Equals("model is not running", StringComparison.OrdinalIgnoreCase))
        {
            throw new LLamaServerException($"Error unloading model '{this.Id}'. HTTP/{error.Error.Code} {error.Error.Message}");
        }
    }
}