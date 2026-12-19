using System.Runtime.ExceptionServices;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

public abstract partial class Model : IEquatable<Model>, IComparable<Model>
{
    private readonly Lock statusLock = new();
    private readonly CancellationToken lifetimeToken;
    private ModelStatus status;
    private OperationRegistration? operation;
    private readonly CancellationTokenSource terminalFailureCancellation = new();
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
    /// Gets rest client instance.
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
    /// Current model status;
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
    /// Trained/maximum supported context length.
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
    /// Model's total parameters.
    /// </summary>
    public long TotalParameters { get; private set; }

    /// <summary>
    /// Model size in bytes.
    /// </summary>
    public long Size { get; private set; }

    /// <summary>
    /// The total number of unique tokens a loaded model recognizes and can generate.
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
    /// Randomized, per-instance placeholder generated at startup to mark
    /// where multimodal inputs (like images or audio) belong inside a prompt.
    /// </summary>
    public string MediaMarker { get; private set; } = string.Empty;

    /// <summary>
    /// Number of server slots (--parallel parameter).
    /// </summary>
    public int TotalSlots { get; private set; }

    /// <summary>
    /// Whether server has entered its idle sleep and unloaded the model from GPU memory.
    /// </summary>
    public bool IsSleeping { get; private set; }

    /// <summary>
    /// Effective sampling settings.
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
    /// Indicates whether the current object is equal to another object of the same type.
    /// </summary>
    /// <param name="other">An object to compare with this object.</param>
    /// <returns>
    /// <see langword="true" /> if the current object is equal to the <paramref name="other" /> parameter; otherwise, <see langword="false" />.</returns>
    public bool Equals(Model? other)
    {
        return this.CompareTo(other) == 0;
    }

    /// <summary>
    /// Compares the current instance with another object of the same type and returns
    /// an integer that indicates whether the current instance precedes, follows, or
    /// occurs in the same position in the sort order as the other object.
    /// </summary>
    /// <param name="other">An object to compare with this instance.</param>
    /// <returns>A value that indicates the relative order of the objects being compared.</returns>
    public int CompareTo(Model? other)
    {
        return other is null ? 1 : this.Id.CompareTo(other.Id, StringComparison.Ordinal);
    }

    /// <summary>
    /// Determines whether the specified object is equal to the current object.
    /// </summary>
    /// <param name="obj">The object to compare with the current object.</param>
    /// <returns><see langword="true" /> if the specified object  is equal to the current object; otherwise, <see langword="false" />.</returns>
    public override bool Equals(object? obj)
    {
        return this.Equals(obj as Model);
    }

    /// <summary>
    /// Serves as the default hash function.
    /// </summary>
    /// <returns>A hash code for the current object.</returns>
    public override int GetHashCode()
    {
        return this.Id.GetHashCode(StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns a string that represents the current object.
    /// </summary>
    /// <returns>A string that represents the current object.</returns>
    public override string ToString()
    {
        return this.Id;
    }

    /// <summary>
    /// Sets model status.
    /// </summary>
    /// <param name="status">The status to set.</param>
    internal void SetModelStatus(ModelStatus status)
    {
        lock (this.statusLock)
        {
            this.status = status;
            if (status is ModelStatus.Loaded or ModelStatus.Unloaded)
            {
                this.operation?.Completion.TrySetResult(status);
            }
        }
    }

    /// <summary>
    /// Reads loaded model properties without applying a potentially superseded result.
    /// </summary>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>Task representing async operation.</returns>
    internal Task<ModelPropsDto> ReadModelPropsAsync(CancellationToken cancellationToken = default)
    {
        return this.Client.SendAsync<ModelPropsDto>(
            HttpMethod.Get,
            $"props?model={this.Id}",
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

    internal void UpdateModelInfo(ModelDto dto)
    {
        ResponseValidation.ValidateModel(dto, $"Model '{this.Id}'");
        this.InputModalities = ConvertModalities(dto.Architecture.InputModalities);
        this.OutputModalities = ConvertModalities(dto.Architecture.OutputModalities);
        this.MaxContextLength = dto.ContextLength ?? this.MaxContextLength;

        // Metadata is populated on loaded models
        if (dto.Metadata is { } meta)
        {
            this.UpdateModelMetadata(meta);
        }
    }

    /// <summary>
    /// Updates loaded model from model loaded event data.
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
            this.InputModalities = ConvertModalities(info.Architecture.InputModalities);
            this.OutputModalities = ConvertModalities(info.Architecture.OutputModalities);
            this.UpdateModelMetadata(info.Meta);
        }
    }

    /// <summary>
    /// Update loaded model properties.
    /// </summary>
    /// <param name="props">Response returned by the /props endpoint.</param>
    internal virtual void UpdateModelProperties(ModelPropsDto props)
    {
        ResponseValidation.ValidateProperties(props, $"Properties for '{this.Id}'");
        this.SamplingSettings = props.DefaultGenerationSettings.Params.Convert();
        this.Capabilities = props.ChatTemplateCaps.AsFlags();
        this.ReasoningEfforts = props.ChatTemplateCaps.ReasoningEffortLevels.AsReadOnly();
        this.InputModalities = props.Modalities.AsFlags();
        this.MediaMarker = props.MediaMarker;
        this.FType = props.ModelFtype;
        this.TotalSlots = props.TotalSlots;
        this.IsSleeping = props.IsSleeping;
    }

    /// <summary>
    /// Updates model from model metadata DTO.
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

    /// <summary>
    /// Converts model status string to enum value.
    /// </summary>
    /// <param name="status">Status string to convert.</param>
    /// <returns>Model status enum value.</returns>
    internal static ModelStatus ConvertStatus(string status)
    {
        return Enum.TryParse(status, true, out ModelStatus result)
            ? result
            : ModelStatus.Unknown;
    }

    /// <summary>
    /// Converts list of modality strings to modality flags.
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
}
