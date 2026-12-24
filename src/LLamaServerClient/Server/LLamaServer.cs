using System.Diagnostics;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using LLamaServerClient.Chat;
using LLamaServerClient.DTO;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Reranking;
using LLamaServerClient.Server.Launch;
using LLamaServerClient.Server.Process;
using LLamaServerClient.Transport;

namespace LLamaServerClient.Server;

/// <summary>
/// Starts or connects to llama-server and manages model discovery, lifecycle events, and shutdown.
/// </summary>
public partial class LLamaServer : IDisposable, IAsyncDisposable
{
    private readonly RestClient client;
    private readonly CancellationTokenSource cts = new();
    private readonly Lock lifetimeLock = new();
    private readonly CancellationToken lifetimeToken;
    private readonly Dictionary<string, Model> models = new(StringComparer.Ordinal);
    private IReadOnlyList<Model> modelSnapshot = Array.AsReadOnly(Array.Empty<Model>());
    private Task? shutdownTask;

    /// <summary>
    /// Creates an uninitialized server client for the normalized endpoint.
    /// </summary>
    /// <param name="baseUri">Base URI.</param>
    /// <param name="apiKey">API key or null.</param>
    /// <param name="httClient">HTTP client or null.</param>
    private LLamaServer(Uri baseUri, string? apiKey = null, HttpClient? httClient = null)
        : this(new ConnectionParameters { BaseUri = baseUri, ApiKey = apiKey, HttpClient = httClient })
    {
    }

    /// <summary>
    /// Creates an uninitialized server client with explicit connection and trust settings.
    /// </summary>
    private LLamaServer(ConnectionParameters parameters)
        : this(parameters, processOwner: null)
    {
    }

    /// <summary>
    /// Creates a private client with optional process ownership and an injectable transport.
    /// </summary>
    private LLamaServer(ConnectionParameters parameters, IServerProcess? processOwner, Func<Uri, RestClient>? createClient = null)
    {
        try
        {
            this.BaseUri = NormalizeEndpoint(parameters.BaseUri);
            this.client = createClient is null
                ? new RestClient(this.BaseUri, parameters.ApiKey, parameters.HttpClient, parameters.ServerTrust)
                : createClient(this.BaseUri);
            this.lifetimeToken = this.cts.Token;
            this.processOwner = processOwner;
        }
        catch
        {
            this.cts.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gets llama-server's base URI.
    /// </summary>
    public Uri BaseUri { get; }

    /// <summary>
    /// Whether the server routes requests to multiple models.
    /// </summary>
    public bool RouterMode { get; private set; }

    /// <summary>
    /// The server's llama.cpp build information, or "unknown" when absent.
    /// </summary>
    public string BuildInfo { get; private set; } = string.Empty;

    /// <summary>
    /// Gets a read-only snapshot of the server's current model registry.
    /// </summary>
    public IReadOnlyList<Model> Models => Volatile.Read(ref this.modelSnapshot);

    /// <summary>
    /// Ends the server client's lifetime and waits for background processing and resource cleanup.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        return new ValueTask(this.BeginShutdown());
    }

    /// <summary>
    /// Initiates shutdown without waiting for background processing and resource cleanup.
    /// </summary>
    /// <remarks>
    /// Use <see cref="DisposeAsync"/> to wait for shutdown to finish.
    /// </remarks>
    public void Dispose()
    {
        _ = this.ObserveShutdownAsync(this.BeginShutdown());
    }

    /// <summary>
    /// Occurs after models are added to or removed from the registry.
    /// </summary>
    /// <remarks>
    /// Handlers run sequentially on the background event-processing task, after
    /// <see cref="Models"/> is updated. Return promptly and marshal UI work yourself.
    /// Subscriber exceptions are traced without stopping event processing or other handlers.
    /// Notifications are not replayed; subscribe first, then read <see cref="Models"/>.
    /// Initial enumeration and disposal do not raise this event.
    /// </remarks>
    public event EventHandler<ModelsChangedEventArgs>? ModelsChanged;

    /// <summary>
    /// Occurs when the server reports model loading progress.
    /// </summary>
    /// <remarks>
    /// Reports live progress for loading initiated by any client, including models not yet discovered.
    /// Known model status is updated before handlers run. Notifications are not retained, replayed,
    /// throttled, or supplemented with synthetic completion updates.
    /// Handlers run sequentially on the background event-processing task, outside locks.
    /// Return promptly; individual subscriber exceptions are traced without stopping processing or other handlers.
    /// To dispatch through <see cref="IProgress{T}"/>, forward the event arguments to its Report method.
    /// <see cref="Progress{T}"/> captures its construction-time synchronization context, so UI callers
    /// should construct it on the UI thread. Handle callback exceptions yourself: posted callbacks
    /// execute outside the server's subscriber exception handling.
    /// </remarks>
    public event EventHandler<ModelLoadingProgressEventArgs>? ModelLoadingProgress;

    /// <summary>
    /// Connects with explicit endpoint, authentication, and certificate trust settings.
    /// </summary>
    /// <param name="parameters">Connection settings for an externally hosted server.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation events.</param>
    /// <returns>llama-server client instance.</returns>
    /// <remarks>
    /// Initializes loaded and sleeping model properties and establishes the event stream before returning.
    /// When a single-model listing omits status, model properties establish resident readiness.
    /// The SDK does not read connection settings from the environment; applications supply them explicitly.
    /// Disposal releases SDK-owned transport resources but does not stop the external server.
    /// A supplied HTTP client retains its transport settings and remains owned by the caller.
    /// </remarks>
    /// <exception cref="ArgumentNullException">parameters or its BaseUri is null.</exception>
    /// <exception cref="ArgumentException">The endpoint is invalid, or ServerTrust is combined with HTTP or a supplied HttpClient.</exception>
    /// <exception cref="InvalidOperationException">The single-model server lists an invalid number of models.</exception>
    /// <exception cref="HttpRequestException">A request fails; unsuccessful HTTP responses retain their status code.</exception>
    /// <exception cref="IOException">A response stream fails.</exception>
    /// <exception cref="JsonException">A required server response is malformed or unusable.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels or HttpClient reaches its native timeout.</exception>
    public static Task<LLamaServer> ConnectAsync(ConnectionParameters parameters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return ConnectInitializedAsync(new LLamaServer(parameters), cancellationToken);
    }

    /// <summary>
    /// Connects to the endpoint, initializes models, and establishes the event stream.
    /// </summary>
    /// <param name="baseUri">Server's base URI.</param>
    /// <param name="apiKey">API key or null.</param>
    /// <param name="httClient">An HTTP client owned by the caller, or null to create an owned client.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation events.</param>
    /// <returns>llama-server client instance.</returns>
    /// <remarks>
    /// Initializes loaded and sleeping model properties before returning. A supplied HTTP client remains owned by the caller.
    /// When a single-model listing omits status, model properties establish resident readiness.
    /// HTTPS uses system trust unless the caller supplies a configured HTTP client.
    /// Applications migrating from the removed environment-based overload must pass their endpoint and optional API key explicitly.
    /// Disposal releases SDK-owned transport resources but does not stop the external server.
    /// </remarks>
    /// <exception cref="ArgumentNullException">baseUri is null.</exception>
    /// <exception cref="ArgumentException">baseUri is not an absolute HTTP or HTTPS URI without user information.</exception>
    /// <exception cref="InvalidOperationException">The single-model server lists an invalid number of models.</exception>
    /// <exception cref="HttpRequestException">A request fails; unsuccessful HTTP responses retain their status code.</exception>
    /// <exception cref="IOException">A response stream fails.</exception>
    /// <exception cref="JsonException">A required server response is malformed or unusable.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels or HttpClient reaches its native timeout.</exception>
    public static Task<LLamaServer> ConnectAsync(
        Uri baseUri,
        string? apiKey = null,
        HttpClient? httClient = null,
        CancellationToken cancellationToken = default)
    {
        return ConnectInitializedAsync(new LLamaServer(baseUri, apiKey, httClient), cancellationToken);
    }

    /// <summary>
    /// Checks server health without throwing exceptions.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation events.</param>
    /// <returns>A health check result with null code and message on success.</returns>
    /// <remarks>
    /// Request failures, invalid responses, cancellation, and use after disposal are returned as failed results.
    /// </remarks>
    public async Task<CheckHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            this.lifetimeToken.ThrowIfCancellationRequested();
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.lifetimeToken);
            Response<StatusResponseDto> response = await this.client.SendWithResponseAsync<StatusResponseDto>(
                HttpMethod.Get, "health", null, false, cancellation.Token).ConfigureAwait(false);
            this.lifetimeToken.ThrowIfCancellationRequested();

            if (response is { Status: HttpStatusCode.OK, Value: { Status: "ok", Error: null } })
            {
                return new CheckHealthResult { Success = true };
            }

            string? message = response.Value.Error?.Message;
            return new CheckHealthResult
            {
                Success = false,
                Code = response.Value.Error?.Code ?? (int)response.Status,
                Message = string.IsNullOrWhiteSpace(message) ? "Unknown error" : message
            };
        }
        catch (Exception ex)
        {
            return new CheckHealthResult
            {
                Success = false,
                Code = ex is HttpRequestException { StatusCode: { } statusCode } ? (int)statusCode : null,
                Message = string.IsNullOrWhiteSpace(ex.Message) ? "Health check failed." : ex.Message
            };
        }
    }

    /// <summary>
    /// Initializes a connection and completes shared cleanup before reporting failure.
    /// </summary>
    private static async Task<LLamaServer> ConnectInitializedAsync(LLamaServer server, CancellationToken cancellationToken)
    {
        try
        {
            await server.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return server;
        }
        catch
        {
            await server.CleanupFailedInitializationAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Returns an endpoint URI whose path ends with a single slash.
    /// </summary>
    private static Uri NormalizeEndpoint(Uri baseUri)
    {
        RestClient.ValidateBaseUri(baseUri);
        return new UriBuilder(baseUri)
        {
            Path = baseUri.AbsolutePath.TrimEnd('/') + "/"
        }.Uri;
    }

    /// <summary>
    /// Discovers models, initializes loaded and sleeping model properties, and establishes stream readiness before exposing the server.
    /// </summary>
    private async Task InitializeAsync(CancellationToken cancellationToken, ServerLaunchMode? expectedMode = null,
        Action<string>? stage = null)
    {
        stage?.Invoke("server properties");
        await this.ReadServerPropsAsync(cancellationToken).ConfigureAwait(false);
        if (expectedMode is { } mode && this.RouterMode != (mode == ServerLaunchMode.Router))
        {
            throw new InvalidOperationException($"Server role does not match the requested {mode} mode during server properties at {this.BaseUri}.");
        }

        stage?.Invoke("model discovery");
        await this.EnumerateModelsAsync(cancellationToken).ConfigureAwait(false);
        foreach (Model model in this.models.Values)
        {
            stage?.Invoke("model properties");
            if (this.ownedSingleModel && model.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping) &&
                this.initialModelHasStatus)
            {
                throw new InvalidOperationException($"Owned single-model server reports a nonresident model during startup at {this.BaseUri}.");
            }

            if (model.Status is ModelStatus.Loaded or ModelStatus.Sleeping || this.ownedSingleModel ||
                (!this.RouterMode && !this.initialModelHasStatus))
            {
                ModelPropsDto props = await model.ReadModelPropsAsync(cancellationToken).ConfigureAwait(false);
                model.InitializeModelProperties(props);
            }
        }

        stage?.Invoke("SSE establishment");
        ServerEventConnection connection = await this.client.OpenServerEventsAsync(
            HttpMethod.Get, "models/sse", cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (Model model in this.models.Values)
        {
            this.lifecycle.Add(model, new ModelLifecycle());
        }

        CancellationToken token = this.lifetimeToken;
        this.EventProcessingTask = Task.Run(() => this.SuperviseModelEventsAsync(connection, token));
    }

    /// <summary>
    /// Creates a classified model and applies its discovered information and status.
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

        ModelType modelType = this.GetModelType(dto);

        Model model = modelType switch
        {
            ModelType.Embedding => new EmbeddingModel(id, this.client, this.lifetimeToken),
            ModelType.Reranking => new RerankerModel(id, this.client, this.lifetimeToken),
            _ => new ChatCompletionModel(id, this.client, this.lifetimeToken)
        };

        model.SetModelInfo(dto);
        return model;
    }

    /// <summary>
    /// Reads the server role and build information from /props.
    /// </summary>
    private async Task ReadServerPropsAsync(CancellationToken cancellationToken = default)
    {
        // TODO: check if --props is set and set flag allowing using POST /prop
        using JsonDocument doc = await this.client.SendAsync(HttpMethod.Get, "props", null, true, cancellationToken).ConfigureAwait(false);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Server properties must be a JSON object.");
        }

        foreach (string property in new[] { "role", "build_info" })
        {
            if (doc.RootElement.TryGetProperty(property, out JsonElement field) && field.ValueKind != JsonValueKind.String)
            {
                throw new JsonException($"Server properties.{property} must be a string.");
            }
        }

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
    private async Task EnumerateModelsAsync(CancellationToken cancellationToken = default)
    {
        Response<ModelsResponseDto> response = await this.client.SendWithResponseAsync<ModelsResponseDto>(
            HttpMethod.Get, "models", null, true, cancellationToken).ConfigureAwait(false);

        Dictionary<string, ModelDto> listed = this.ValidateModelSnapshot(response.Value);

        foreach (ModelDto dto in listed.Values)
        {
            this.initialModelHasStatus = dto.HasStatus;
            this.models.Add(dto.Id, this.CreateModel(dto));
        }

        this.PublishModels();
    }

    /// <summary>
    /// Cancels the server lifetime and starts or returns the shared shutdown task.
    /// </summary>
    private Task BeginShutdown(ShutdownReason reason = ShutdownReason.Disposal)
    {
        TaskCompletionSource completion;
        Task cancellation;
        lock (this.lifetimeLock)
        {
            if (this.shutdownTask is { } shutdown)
            {
                return shutdown;
            }

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            this.shutdownTask = completion.Task;
            this.shutdownReason = reason;

            // CancelAsync marks the token canceled immediately, without running callbacks here.
            cancellation = this.cts.CancelAsync();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await this.ShutdownAsync(cancellation).ConfigureAwait(false);
                completion.SetResult();
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        });

        return completion.Task;
    }

    /// <summary>
    /// Joins independent cleanup work and releases resources even when cleanup fails.
    /// </summary>
    private async Task ShutdownAsync(Task cancellation)
    {
        List<Exception> errors = [];
        foreach (Model model in this.Models)
        {
            try
            {
                model.CancelPendingOperation();
            }
            catch (Exception error)
            {
                errors.Add(error);
            }
        }

        // Start process cleanup before joining callbacks or a potentially stalled SSE reader.
        Task processStop;
        try
        {
            processStop = this.processOwner?.StopAsync(rollback: this.shutdownReason == ShutdownReason.FailedInitialization) ?? Task.CompletedTask;
        }
        catch (Exception error)
        {
            processStop = Task.FromException(error);
        }

        Task[] cleanup = [cancellation, this.EventProcessingTask, processStop, this.processObservationTask];
        try
        {
            await Task.WhenAll(cleanup).ConfigureAwait(false);
        }
        catch
        {
            foreach (Task task in cleanup)
            {
                if (task.Exception is { } failure)
                {
                    errors.AddRange(failure.InnerExceptions);
                }
                else if (task.IsCanceled)
                {
                    try
                    {
                        await task.ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        errors.Add(error);
                    }
                }
            }
        }

        try
        {
            this.client.Dispose();
        }
        catch (Exception error)
        {
            errors.Add(error);
        }
        finally
        {
            try
            {
                this.cts.Dispose();
            }
            catch (Exception error)
            {
                errors.Add(error);
            }
        }

        if (errors.Count == 1)
        {
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        }

        if (errors.Count > 1)
        {
            throw new AggregateException("Server shutdown failed.", errors);
        }
    }

    /// <summary>
    /// Observes asynchronous shutdown and traces any failure.
    /// </summary>
    private async Task ObserveShutdownAsync(Task shutdown)
    {
        try
        {
            await shutdown.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (this.processOwner is { } owner)
            {
                Trace.TraceError("Server shutdown failed: child: {0}, error type: {1}.", owner.ChildId, error.GetType().Name);
            }
            else
            {
                Trace.TraceError("Server shutdown failed: {0}", error);
            }
        }
    }

    /// <summary>
    /// Cleans up failed initialization without replacing the original exception.
    /// </summary>
    private async Task CleanupFailedInitializationAsync()
    {
        try
        {
            await this.BeginShutdown(ShutdownReason.FailedInitialization).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (this.processOwner is { } owner)
            {
                Trace.TraceError("Server initialization cleanup failed; child: {0}, error type: {1}.", owner.ChildId, error.GetType().Name);
            }
            else
            {
                Trace.TraceError("Server initialization cleanup failed: {0}", error);
            }
        }
    }

    /// <summary>
    /// Classifies a model from explicit server arguments, falling back to name heuristics.
    /// </summary>
    private ModelType GetModelType(ModelDto dto)
    {
        if (this.ownedSingleModel && this.ownedModelType is { } kind)
        {
            return kind;
        }

        if (dto.Status.Args.Contains("--reranking") || dto.Status.Args.Contains("--rerank"))
        {
            return ModelType.Reranking;
        }

        if (dto.Status.Args.Contains("--embeddings") || dto.Status.Args.Contains("--embedding"))
        {
            return ModelType.Embedding;
        }

        // Try to figure out model type from model name/path
        if (dto.Id.Contains("embed", StringComparison.OrdinalIgnoreCase))
        {
            return ModelType.Embedding;
        }

        if (dto.Id.Contains("rerank", StringComparison.OrdinalIgnoreCase))
        {
            return ModelType.Reranking;
        }

        return ModelType.Completion;
    }

    /// <summary>
    /// Selects the model subclass created during discovery.
    /// </summary>
    private enum ModelType
    {
        /// <summary>
        /// No model type is known.
        /// </summary>
        Unknown,

        /// <summary>
        /// A model for chat completion.
        /// </summary>
        Completion,

        /// <summary>
        /// A model for embedding generation.
        /// </summary>
        Embedding,

        /// <summary>
        /// A model for document reranking.
        /// </summary>
        Reranking
    }
}