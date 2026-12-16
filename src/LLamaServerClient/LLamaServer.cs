using System.Net;
using System.Text.Json;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

/// <summary>
/// Represents llama-server endpoint
/// </summary>
public class LLamaServer
{
    private readonly RestClient client;
    private readonly Dictionary<string, Model> models = new Dictionary<string, Model>(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the LLamaServer class.
    /// </summary>
    /// <param name="baseUri">Base URI.</param>
    /// <param name="apiKey">API key or null.</param>
    /// <param name="httClient">HTTP client or null.</param>
    public LLamaServer(Uri baseUri, string? apiKey = null, HttpClient? httClient = null)
    {
        this.BaseUri = NormalizeEndpoint(baseUri);
        this.client = new RestClient(this.BaseUri, apiKey, httClient);
        this.ReadServerPropsAsync().Wait();
    }

    /// <summary>
    /// Gets llama-server's base URI.
    /// </summary>
    public Uri BaseUri { get; }

    /// <summary>
    /// Whether server is functioning as router.
    /// </summary>
    public bool RouterMode { get; private set; }

    public async Task<IReadOnlyList<Model>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        List<Model> result = new();

        try
        {
            JsonResponse<ModelsResponseDto> response = await this.client.SendWithJsonAsync<ModelsResponseDto>(
                HttpMethod.Get, "models", null, true, cancellationToken).ConfigureAwait(false);

            if (!this.RouterMode && response.Value.Data.Count != 1)
            {
                // We should have a single, loaded model here
                throw new LLamaServerException($"Expected 1 model, actual: {response.Value.Data.Count}.", response.Json);
            }

            foreach (ModelDto dto in response.Value.Data)
            {
                result.Add(this.CreateModelFromDto(dto));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex);
            throw;
        }

        return result.AsReadOnly();
    }

    public async Task<CheckHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            JsonResponse<StatusResponseDto> response = await this.client.SendWithJsonAsync<StatusResponseDto>(
                HttpMethod.Get, "health", null, false, cancellationToken).ConfigureAwait(false);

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
        catch (HttpRequestException ex)
        {
            return new CheckHealthResult
            {
                Success = false,
                Error = new ErrorDetails
                {
                    Code = -1,
                    Message = ex.Message,
                    Type = "http_request_error"
                }
            };
        }
    }

    private Model CreateModelFromDto(ModelDto dto)
    {
        // TODO: test with -hf option
        string id = dto.Id;
        if (!this.RouterMode && id.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
        {
            // llama-server doesn't require model id when calling endpoints - it would accept anything for model name.
            // This is purely for display purposes, so client apps not showing full model file path.
            id = Path.GetFileNameWithoutExtension(id);
        }

        Modalities inputModalities = ConvertModalities(id, dto.Architecture?.InputModalities);
        Modalities outputModalities = ConvertModalities(id, dto.Architecture?.OutputModalities);

        int ctxTrain = dto.Meta?.NCtxTrain ??
                       dto.ContextLength ??
                       throw new LLamaServerException(
                           $"Could not determine context size for model '{id}'.");

        ModelType modelType = GetModelType(dto);
        bool loaded = dto.Status?.Value is not {} value || value == "loaded";

        if (modelType == ModelType.Embedding)
        {
            return new EmbeddingModel(id, this.client)
            {
                ContextLengthTrained = ctxTrain,
                InputModalities = inputModalities,
                OutputModalities = outputModalities,
                IsRouted = this.RouterMode
            };
        }

        if (modelType == ModelType.Reranking)
        {
            return new RerankerModel(id, this.client)
            {
                ContextLengthTrained = ctxTrain,
                InputModalities = inputModalities,
                OutputModalities = outputModalities,
                IsRouted = this.RouterMode
            };
        }

        return new ChatCompletionModel(id, this.client)
        {
            ContextLengthTrained = ctxTrain,
            InputModalities = inputModalities,
            OutputModalities = outputModalities,
            IsRouted = this.RouterMode
        };
    }

    

    /// <summary>
    /// Determines whether llama-server is running in router mode or hosting single model.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task representing async operation.</returns>
    private async Task ReadServerPropsAsync(CancellationToken cancellationToken = default)
    {
        using JsonDocument doc = await this.client.SendAsync(HttpMethod.Get, "props", null, true, cancellationToken).ConfigureAwait(false);
        if (doc.RootElement.TryGetProperty("role", out JsonElement value) &&
            value.ValueKind == JsonValueKind.String &&
            value.GetString() == "router")
        {
            this.RouterMode = true;
            return;
        }

        // TODO: We received full model 
        this.RouterMode = false;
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

    /// <summary>
    /// Determines model type from model response object.
    /// </summary>
    /// <param name="dto">Model DTO.</param>
    /// <returns>Model type.</returns>
    private static ModelType GetModelType(ModelDto dto)
    {
        ModelType modelType = ModelType.Unknown;

        if (dto.Status?.Args is { } args)
        {
            // We are in router mode
            if (args.Contains("--reranking") || args.Contains("--rerank"))
            {
                modelType = ModelType.Reranking;
            }
            else if (args.Contains("--embeddings") || args.Contains("--embedding"))
            {
                modelType = ModelType.Embedding;
            }
            else
            {
                modelType = ModelType.Completion;
            }
        }

        if (modelType == ModelType.Unknown)
        {
            // Try to figure out model type from model name/path
            if (dto.Id.Contains("embed", StringComparison.OrdinalIgnoreCase))
            {
                modelType = ModelType.Embedding;
            }
            else if (dto.Id.Contains("rerank", StringComparison.OrdinalIgnoreCase))
            {
                modelType = ModelType.Reranking;
            }
            else
            {
                modelType = ModelType.Completion;
            }
        }

        return modelType;
    }

    /// <summary>
    /// Converts list of string modalities to flags.
    /// </summary>
    /// <param name="modelId">Model id.</param>
    /// <param name="modalities">List of modalities to convert.</param>
    /// <returns>Modalities flags.</returns>
    private static Modalities ConvertModalities(string modelId, List<string>? modalities)
    {
        Modalities result = Modalities.Unknown;
        if (modalities is not null)
        {
            foreach (string modality in modalities)
            {
                result |= modality switch
                {
                    "text" => Modalities.Text,
                    "image" => Modalities.Image,
                    "video" => Modalities.Video,
                    "audio" => Modalities.Audio,
                    _ => throw new LLamaServerException($"Model '{modelId}' has unsupported input modality '{modality}'.")
                };
            }
        }

        return result;
    }

    private enum ModelType
    {
        Unknown,
        Completion,
        Embedding,
        Reranking
    }
}
