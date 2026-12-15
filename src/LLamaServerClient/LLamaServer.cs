using System.Net;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

/// <summary>
/// Represents llama-server endpoint
/// </summary>
public class LLamaServer
{
    private readonly RestClient client;

    public LLamaServer(Uri baseUri, string? apiKey = null, HttpClient? httClient = null)
    {
        this.BaseUri = NormalizeEndpoint(baseUri);
        this.client = new RestClient(this.BaseUri, apiKey, httClient);
    }

    public Uri BaseUri { get; }

    public async Task<CheckHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        JsonResponse<HealthResponseDto> response = await this.client.SendWithJsonAsync<HealthResponseDto>(
            HttpMethod.Get, "health", null, HttpStatusCode.ServiceUnavailable, cancellationToken).ConfigureAwait(false);

        if (response is { Status: HttpStatusCode.OK, Value: { Status: "ok", Error: null } })
        {
            return new CheckHealthResult { Success = true };
        }

        return new CheckHealthResult
        {
            Success = false,
            Error = new ErrorDetails
            {
                Code = response.Value.Error?.Code ?? (int)response.Status,
                Message = response.Value.Error?.Message ?? "Unknown error",
                Type = response.Value.Error?.Type ?? string.Empty
            }
        };
    }

    /// <summary>
    /// Returns an endpoint URI whose path ends with a single slash.
    /// </summary>
    private static Uri NormalizeEndpoint(Uri endpoint)
    {
        return new UriBuilder(endpoint)
        {
            Path = endpoint.AbsolutePath.TrimEnd('/') + "/"
        }.Uri;
    }
}
