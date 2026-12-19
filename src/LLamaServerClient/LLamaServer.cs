using System.Net;
using System.Net.ServerSentEvents;
using System.Text.Json;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

/// <summary>
/// Represents llama-server endpoint
/// </summary>
public class LLamaServer : IDisposable
{
    private readonly RestClient client;
    private readonly Dictionary<string, Model> models = new Dictionary<string, Model>(StringComparer.Ordinal);
    private readonly CancellationTokenSource cts = new CancellationTokenSource();
    private Task sseProcessingTask = Task.CompletedTask;
    private bool initialized;
    private bool disposed;

    /// <summary>
    /// Private constructor.
    /// </summary>
    /// <param name="baseUri">Base URI.</param>
    /// <param name="apiKey">API key or null.</param>
    /// <param name="httClient">HTTP client or null.</param>
    private LLamaServer(Uri baseUri, string? apiKey = null, HttpClient? httClient = null)
    {
        this.BaseUri = NormalizeEndpoint(baseUri);
        this.client = new RestClient(this.BaseUri, apiKey, httClient);
    }

    /// <summary>
    /// Gets llama-server's base URI.
    /// </summary>
    public Uri BaseUri { get; }

    /// <summary>
    /// Whether server is functioning as router.
    /// </summary>
    public bool RouterMode { get; private set; }

    /// <summary>
    /// llama.cpp build information.
    /// </summary>
    public string BuildInfo { get; private set; } = string.Empty;

    /// <summary>
    /// Gets the list of models.
    /// </summary>
    public IReadOnlyList<Model> Models => this.models.Values.ToList().AsReadOnly();

    /// <summary>
    /// Creates llama-server client by connecting to existing endpoint.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation events.</param>
    /// <returns>llama-server client instance.</returns>
    public static Task<LLamaServer> ConnectAsync(CancellationToken cancellationToken = default)
    {
        return ConnectAsync(
            new Uri(Environment.GetEnvironmentVariable("LLAMA_SERVER_ENDPOINT") ?? throw new LLamaServerException("LLAMA_SERVER_ENDPOINT is not set.")),
            Environment.GetEnvironmentVariable("LLAMA_SERVER_API_KEY"),
            httClient: null,
            cancellationToken);
    }

    /// <summary>
    /// Creates llama-server client by connection to existing endpoint.
    /// </summary>
    /// <param name="baseUri">Server's base URI.</param>
    /// <param name="apiKey">API key or null.</param>
    /// <param name="httClient">HTTP client to use or null.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation events.</param>
    /// <returns>llama-server client instance.</returns>
    public static async Task<LLamaServer> ConnectAsync(
        Uri baseUri,
        string? apiKey = null,
        HttpClient? httClient = null,
        CancellationToken cancellationToken = default)
    {
        LLamaServer server = new LLamaServer(baseUri, apiKey, httClient);
        await server.InitializeAsync().ConfigureAwait(false);
        return server;
    }

    /// <summary>
    /// Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources.
    /// </summary>
    public void Dispose()
    {
        if (!this.disposed)
        {
            this.disposed = true;
            this.cts.Cancel();
            this.cts.Dispose();
            this.client.Dispose();
        }
    }

    /// <summary>
    /// Returns server health check result.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The health check result.</returns>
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
                    Code = (int)(ex.StatusCode ?? HttpStatusCode.NotFound),
                    Message = ex.Message,
                    Type = "http_request_error"
                }
            };
        }
    }

    /// <summary>
    /// Initializes server internal state by enumerating models and wiring notification hooks.
    /// This method must be called first, after creating this instance, before accessing models.
    /// </summary>
    /// <returns>Task representing async operations.</returns>
    private async Task InitializeAsync()
    {
        if (this.initialized)
        {
            return;
        }

        await this.ReadServerPropsAsync().ConfigureAwait(false);
        await this.EnumerateModelsAsync().ConfigureAwait(false);
        this.sseProcessingTask = Task.Run(() => this.ProcessModelEvents(this.cts.Token));
        this.initialized = true;
    }

    /// <summary>
    /// Model SSE event handler.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>Task representing async operation.</returns>
    private async Task ProcessModelEvents(CancellationToken cancellationToken)
    {
        await foreach (SseItem<string> item in this.client.StreamServerEventsAsync(
                           HttpMethod.Get, "models/sse", null, cancellationToken).ConfigureAwait(false))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            ModelEventDto message = JsonSerializer.Deserialize<ModelEventDto>(item.Data)
                                 ?? throw new JsonException("The SSE message contained JSON null.");

            // TODO: fire load progress events instead of console print
            switch (message.Data)
            {
                case LoadingDataDto { Progress: { Current: { } current, Value: { } fraction } }:
                    this.models[message.Model].SetModelStatus(ModelStatus.Loading);
                    Console.WriteLine($"{message.Model}: {current} {fraction:P1}");
                    break;

                case LoadingDataDto { Progress: { Stage: { } stage } }:
                    this.models[message.Model].SetModelStatus(ModelStatus.Loading);
                    Console.WriteLine($"{message.Model}: starting stage {stage}");
                    break;

                case LoadingDataDto:
                    this.models[message.Model].SetModelStatus(ModelStatus.Loading);
                    break;

                case LoadedDataDto loaded:
                    this.models[message.Model].SetModelStatus(ModelStatus.Loading);
                    this.models[message.Model].UpdateLoadedModel(loaded);
                    await this.models[message.Model].RefreshModelPropsAsync(cancellationToken).ConfigureAwait(false);
                    this.models[message.Model].SetModelStatus(ModelStatus.Loaded);
                    break;

                case UnloadedDataDto unloaded:
                    this.models[message.Model].SetModelStatus(ModelStatus.Unloaded);
                    break;

                case UnknownDataDto unknown:
                    this.models[message.Model].SetModelStatus(ModelStatus.Unknown);
                    break;
            }
        }
    }

    /// <summary>
    /// Creates model instance from model DTO.
    /// </summary>
    private Model CreateModel(ModelDto dto)
    {
        string id = dto.Id;
        if (!this.RouterMode && id.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
        {
            // Model id is important in router mode only. In non-router mode llama-server
            // doesn't require model id when calling endpoints - it would accept anything for model name.
            id = Path.GetFileNameWithoutExtension(id);
        }

        ModelType modelType = GetModelType(dto);
        
        Model model = modelType switch
        {
            ModelType.Embedding => new EmbeddingModel(id, this.client),
            ModelType.Reranking => new RerankerModel(id, this.client),
            _ => new ChatCompletionModel(id, this.client)
        };

        model.SetModelInfo(dto);
        return model;
    }

    /// <summary>
    /// Determines whether llama-server is running in router mode or hosting single model.
    /// </summary>
    private async Task ReadServerPropsAsync(CancellationToken cancellationToken = default)
    {
        // TODO: check if --props is set and set flag allowing using POST /prop
        using JsonDocument doc = await this.client.SendAsync(HttpMethod.Get, "props", null, true, cancellationToken).ConfigureAwait(false);
        if (doc.RootElement.TryGetProperty("role", out JsonElement value) &&
            value.ValueKind == JsonValueKind.String &&
            value.GetString() == "router")
        {
            this.RouterMode = true;
        }
        else
        {
            this.RouterMode = false;
        }

        if (doc.RootElement.TryGetProperty("build_info", out JsonElement build) && build.ValueKind == JsonValueKind.String)
        {
            this.BuildInfo = build.GetString()!;
        }
        else
        {
            this.BuildInfo = "unknown";
        }
    }

    /// <summary>
    /// Enumerates available models and populates internal model map.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>Task representing async operation.</returns>
    private async Task EnumerateModelsAsync(CancellationToken cancellationToken = default)
    {
        JsonResponse<ModelsResponseDto> response = await this.client.SendWithJsonAsync<ModelsResponseDto>(
            HttpMethod.Get, "models", null, true, cancellationToken).ConfigureAwait(false);

        if (!this.RouterMode && response.Value.Data.Count != 1)
        {
            throw new LLamaServerException($"Expected 1 model, actual: {response.Value.Data.Count}.", response.Json);
        }

        foreach (ModelDto dto in response.Value.Data)
        {
            this.models.Add(dto.Id, this.CreateModel(dto));
        }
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
        ModelType modelType = ModelType.Completion;

        // We are in router mode
        if (dto.Status.Args.Contains("--reranking") || dto.Status.Args.Contains("--rerank"))
        {
            modelType = ModelType.Reranking;
        }
        else if (dto.Status.Args.Contains("--embeddings") || dto.Status.Args.Contains("--embedding"))
        {
            modelType = ModelType.Embedding;
        }

        // Try to figure out model type from model name/path
        if (dto.Id.Contains("embed", StringComparison.OrdinalIgnoreCase))
        {
            modelType = ModelType.Embedding;
        }
        else if (dto.Id.Contains("rerank", StringComparison.OrdinalIgnoreCase))
        {
            modelType = ModelType.Reranking;
        }

        return modelType;
    }

    private enum ModelType
    {
        Unknown,
        Completion,
        Embedding,
        Reranking
    }
}
