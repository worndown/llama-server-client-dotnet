using System.Runtime.ExceptionServices;
using System.Text.Json;
using LLamaServerClient.DTO;
using LLamaServerClient.Extensions;
using LLamaServerClient.Transport;

namespace LLamaServerClient;

/// <summary>
/// Represents a discovered model with metadata, settings, and lifecycle operations.
/// </summary>
public abstract partial class Model : IEquatable<Model>, IComparable<Model>
{
    private static readonly Dictionary<string, ModelStatus> StatusNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["loaded"] = ModelStatus.Loaded,
        ["unloaded"] = ModelStatus.Unloaded,
        ["loading"] = ModelStatus.Loading,
        ["downloading"] = ModelStatus.Downloading,
        ["sleeping"] = ModelStatus.Sleeping,
        ["incomplete"] = ModelStatus.Incomplete
    };

    private readonly CancellationToken lifetimeToken;

    private readonly Lock statusLock = new();
    private readonly CancellationTokenSource terminalFailureCancellation = new();
    private OperationRegistration? operation;
    private bool propertiesInitialized;
    private ModelStatus status;
    private ExceptionDispatchInfo? terminalFailure;

    /// <summary>
    /// Initializes a new instance of the Model class.
    /// </summary>
    /// <param name="id">Model id.</param>
    /// <param name="client">REST client.</param>
    /// <param name="lifetimeToken">Server lifetime cancellation token.</param>
    internal Model(string id, RestClient client, CancellationToken lifetimeToken = default)
    {
        this.Id = id;
        this.Client = client;
        this.lifetimeToken = lifetimeToken;
    }

    /// <summary>
    /// Gets the REST client shared with the owning server.
    /// </summary>
    internal RestClient Client { get; }

    /// <summary>
    /// Gets model identity.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Model's input modalities.
    /// </summary>
    public ModelModalities InputModalities { get; private set; }

    /// <summary>
    /// Model's output modalities.
    /// </summary>
    public ModelModalities OutputModalities { get; private set; }

    /// <summary>
    /// The most recently confirmed model status.
    /// </summary>
    public ModelStatus Status
    {
        get
        {
            lock (this.statusLock)
            {
                return this.status;
            }
        }
    }

    /// <summary>
    /// The training context length, or the discovered context length when metadata is absent.
    /// </summary>
    public int MaxContextLength { get; private set; }

    /// <summary>
    /// Effective context length.
    /// </summary>
    public int ContextLength { get; private set; }

    /// <summary>
    /// Number of embedding dimensions.
    /// </summary>
    public int EmbeddingDimensions { get; private set; }

    /// <summary>
    /// The model's total parameter count.
    /// </summary>
    public long TotalParameters { get; private set; }

    /// <summary>
    /// Model size in bytes.
    /// </summary>
    public long Size { get; private set; }

    /// <summary>
    /// The number of tokens in the model's vocabulary.
    /// </summary>
    public int VocabSize { get; private set; }

    /// <summary>
    /// The underlying tokenization algorithm.
    /// </summary>
    public ModelVocabType VocabType { get; private set; }

    /// <summary>
    /// Quantization type.
    /// </summary>
    public string FType { get; private set; } = string.Empty;

    /// <summary>
    /// The server placeholder marking multimodal inputs in a prompt.
    /// </summary>
    public string MediaMarker { get; private set; } = string.Empty;

    /// <summary>
    /// Number of server slots (--parallel parameter).
    /// </summary>
    public int TotalSlots { get; private set; }

    /// <summary>
    /// Whether the most recently confirmed status is Sleeping, including before properties are initialized.
    /// </summary>
    public bool IsSleeping
    {
        get
        {
            lock (this.statusLock)
            {
                return this.status == ModelStatus.Sleeping;
            }
        }
    }

    /// <summary>
    /// Whether properties have been initialized for the current model residency.
    /// </summary>
    internal bool PropertiesInitialized
    {
        get
        {
            lock (this.statusLock)
            {
                return this.propertiesInitialized;
            }
        }
    }

    /// <summary>
    /// The sampling settings from the latest property refresh, or null before initialization.
    /// </summary>
    public SamplingSettings? SamplingSettings { get; private set; }

    /// <summary>
    /// Model capabilities.
    /// </summary>
    public ModelCapabilities Capabilities { get; private set; }

    /// <summary>
    /// Supported reasoning efforts.
    /// </summary>
    public IReadOnlyList<string> ReasoningEfforts { get; private set; } = [];

    /// <summary>
    /// Orders models by identity using ordinal comparison; null sorts first.
    /// </summary>
    /// <param name="other">An object to compare with this instance.</param>
    /// <returns>A negative, zero, or positive value for an earlier, equal, or later identity.</returns>
    public int CompareTo(Model? other)
    {
        return other is null ? 1 : this.Id.CompareTo(other.Id, StringComparison.Ordinal);
    }

    /// <summary>
    /// Compares model identities using ordinal equality.
    /// </summary>
    /// <param name="other">An object to compare with this object.</param>
    /// <returns>True when the other model has the same identity.</returns>
    public bool Equals(Model? other)
    {
        return this.CompareTo(other) == 0;
    }

    /// <summary>
    /// Tests whether the object is a model with the same ordinal identity.
    /// </summary>
    /// <param name="obj">The object to compare with the current object.</param>
    /// <returns>True when the object is a model with the same identity.</returns>
    public override bool Equals(object? obj)
    {
        return this.Equals(obj as Model);
    }

    /// <summary>
    /// Returns the ordinal hash code of the model identity.
    /// </summary>
    /// <returns>A hash code for the current object.</returns>
    public override int GetHashCode()
    {
        return this.Id.GetHashCode(StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns the model identity.
    /// </summary>
    /// <returns>The model identity.</returns>
    public override string ToString()
    {
        return this.Id;
    }

    /// <summary>
    /// Requests loading and waits for Loaded or Sleeping status with initialized properties.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when loading is confirmed.</returns>
    /// <exception cref="HttpRequestException">The request or event connection fails; unsuccessful HTTP responses retain their status code.</exception>
    /// <exception cref="IOException">A response or event stream fails.</exception>
    /// <exception cref="JsonException">A required server response is malformed or unusable.</exception>
    /// <exception cref="InvalidOperationException">The server rejects loading, reports an incompatible state, or no longer lists this model.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels, shutdown interrupts the operation, or HttpClient reaches its native timeout.</exception>
    /// <exception cref="ObjectDisposedException">The operation starts after server disposal.</exception>
    /// <exception cref="TimeoutException">A library-owned property refresh or event recovery deadline expires.</exception>
    /// <remarks>
    /// Terminal event processing failures propagate to active, queued, and future operations with their original types.
    /// Establish a new server connection after a terminal failure. Check the caller token to distinguish caller cancellation from a native HTTP timeout.
    /// Sleeping models satisfy loading once current properties are initialized; this operation does not explicitly wake them.
    /// An Incomplete transition fails loading with InvalidOperationException.
    /// </remarks>
    public Task LoadAsync(CancellationToken cancellationToken = default)
        => this.RunOperationAsync(ModelStatus.Loaded, cancellationToken);

    /// <summary>
    /// Requests unloading and waits for Unloaded or Incomplete status, or accepts an already-stopped model.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when unloading is confirmed or the model is already stopped.</returns>
    /// <exception cref="HttpRequestException">The request or event connection fails; unsuccessful HTTP responses retain their status code.</exception>
    /// <exception cref="IOException">A response or event stream fails.</exception>
    /// <exception cref="JsonException">A required server response is malformed or unusable.</exception>
    /// <exception cref="InvalidOperationException">The server rejects unloading, reports an incompatible state, or no longer lists this model.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels, shutdown interrupts the operation, or HttpClient reaches its native timeout.</exception>
    /// <exception cref="ObjectDisposedException">The operation starts after server disposal.</exception>
    /// <exception cref="TimeoutException">A library-owned event recovery deadline expires.</exception>
    /// <remarks>
    /// An HTTP 400 with server code 400 and message "model is not running" is accepted without waiting for an event.
    /// Terminal event processing failures propagate to active, queued, and future operations with their original types.
    /// Establish a new server connection after a terminal failure. Check the caller token to distinguish caller cancellation from a native HTTP timeout.
    /// </remarks>
    public Task UnloadAsync(CancellationToken cancellationToken = default)
        => this.RunOperationAsync(ModelStatus.Unloaded, cancellationToken);

    /// <summary>
    /// Converts a status name without regard to case, using Unknown for unrecognized names.
    /// </summary>
    /// <param name="status">Status string to convert.</param>
    /// <returns>Model status enum value.</returns>
    internal static ModelStatus ConvertStatus(string status)
    {
        return StatusNames.GetValueOrDefault(status, ModelStatus.Unknown);
    }

    /// <summary>
    /// Sets status, invalidates nonresident readiness, and signals terminal operation results.
    /// </summary>
    /// <param name="status">The status to set.</param>
    internal void SetModelStatus(ModelStatus status)
    {
        lock (this.statusLock)
        {
            this.status = status;
            if (status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
            {
                this.propertiesInitialized = false;
            }

            if (status is ModelStatus.Loaded or ModelStatus.Unloaded or ModelStatus.Incomplete ||
                (status == ModelStatus.Sleeping && this.propertiesInitialized))
            {
                this.operation?.Completion.TrySetResult(status);
            }
        }
    }

    /// <summary>
    /// Reads loaded model properties without applying a potentially superseded result.
    /// </summary>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>The model properties returned by /props.</returns>
    internal Task<ModelPropsDto> ReadModelPropsAsync(CancellationToken cancellationToken = default)
    {
        return this.Client.SendAsync<ModelPropsDto>(
            HttpMethod.Get,
            $"props?model={Uri.EscapeDataString(this.Id)}",
            null,
            ensureSuccess: true,
            cancellationToken);
    }

    /// <summary>
    /// Sets model information from model DTO.
    /// </summary>
    /// <param name="dto">Model DTO.</param>
    internal void SetModelInfo(ModelDto dto)
    {
        this.UpdateModelInfo(dto);
        this.SetModelStatus(ConvertStatus(dto.Status.Value));
    }

    /// <summary>
    /// Updates discovered modalities and available metadata without changing status.
    /// </summary>
    internal void UpdateModelInfo(ModelDto dto, bool preserveModalities = false)
    {
        ResponseValidation.ValidateModel(dto, $"Model '{this.Id}'");
        lock (this.statusLock)
        {
            if (!preserveModalities)
            {
                this.InputModalities = ConvertModalities(dto.Architecture.InputModalities);
                this.OutputModalities = ConvertModalities(dto.Architecture.OutputModalities);
            }

            this.MaxContextLength = dto.ContextLength ?? this.MaxContextLength;

            // Metadata is populated on loaded models
            if (dto.Metadata is { } meta)
            {
                this.UpdateModelMetadata(meta);
            }
        }
    }

    /// <summary>
    /// Applies supplied metadata from a loaded event without changing status.
    /// </summary>
    /// <param name="data">Model loaded event data.</param>
    internal void UpdateLoadedModel(LoadedDataDto data)
    {
        ResponseValidation.ValidateLoadedData(data, $"Loaded event for '{this.Id}'");
        ModelStatus status = ConvertStatus(data.Status);
        if (status != ModelStatus.Loaded)
        {
            throw new InvalidOperationException($"Unexpected status '{status}', expected status is 'Loaded'.");
        }

        if (data.Info is { } info)
        {
            lock (this.statusLock)
            {
                this.InputModalities = ConvertModalities(info.Architecture.InputModalities);
                this.OutputModalities = ConvertModalities(info.Architecture.OutputModalities);
                this.UpdateModelMetadata(info.Meta);
            }
        }
    }

    /// <summary>
    /// Applies validated sampling settings, capabilities, and runtime properties.
    /// </summary>
    /// <param name="props">Response returned by the /props endpoint.</param>
    internal virtual void UpdateModelProperties(ModelPropsDto props)
    {
        ResponseValidation.ValidateProperties(props, $"Properties for '{this.Id}'");
        this.SamplingSettings = props.DefaultGenerationSettings.Params.AsSamplingSettings();
        this.Capabilities = props.ChatTemplateCaps.AsCapabilitiesFlags();
        this.ReasoningEfforts = props.ChatTemplateCaps.ReasoningEffortLevels.AsReadOnly();
        this.InputModalities = props.Modalities.AsModalitiesFlags();
        this.MediaMarker = props.MediaMarker;
        this.FType = props.ModelFtype;
        this.TotalSlots = props.TotalSlots;
    }

    /// <summary>
    /// Applies current properties and publishes the resident status reported by /props.
    /// </summary>
    internal void InitializeModelProperties(ModelPropsDto props)
    {
        lock (this.statusLock)
        {
            this.UpdateModelProperties(props);
            this.propertiesInitialized = true;
            this.SetModelStatus(props.IsSleeping ? ModelStatus.Sleeping : ModelStatus.Loaded);
        }
    }

    /// <summary>
    /// Combines recognized modality names into flags and skips unfamiliar names.
    /// </summary>
    /// <param name="modalities">List of modality strings.</param>
    /// <returns>Modalities flag.</returns>
    private static ModelModalities ConvertModalities(string[] modalities)
    {
        ModelModalities result = ModelModalities.Unknown;
        foreach (string modality in modalities)
        {
            if (Enum.TryParse(modality, true, out ModelModalities value) && Enum.IsDefined(value))
            {
                result |= value;
            }
        }

        return result;
    }

    /// <summary>
    /// Applies context, vocabulary, size, and quantization metadata.
    /// </summary>
    /// <param name="meta">Metadata to set.</param>
    private void UpdateModelMetadata(ModelMetadataDto meta)
    {
        this.MaxContextLength = meta.MaxContextSize;
        this.ContextLength = meta.ContextSize;
        this.EmbeddingDimensions = meta.EmbeddingDimensions;
        this.TotalParameters = meta.TotalParameters;
        this.Size = meta.Size;
        this.VocabSize = meta.VocabSize;
        this.VocabType = (ModelVocabType)meta.VocabType;
        this.FType = meta.FType;
    }
}