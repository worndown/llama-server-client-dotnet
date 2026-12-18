using System.Net;
using System.Text.Json;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

[Flags]
public enum Modalities
{
    Unknown = 0,
    Text = 1,
    Image = 2,
    Video = 4,
    Audio = 8
}

public enum ModelStatus
{
    Unknown,
    Loaded,
    Unloaded,
    Loading,
    Downloading
}

public enum VocabType
{
    None = 0,   // For models without vocab
    Spm = 1,    // LLaMA tokenizer based on byte-level BPE with byte fallback
    Bpe = 2,    // GPT-2 tokenizer based on byte-level BPE
    Wpm = 3,    // BERT tokenizer based on WordPiece
    Ugm = 4,    // T5 tokenizer based on Unigram
    Rwkv = 5,   // RWKV tokenizer based on greedy tokenization
    Plamo2 = 6, // PLaMo-2 tokenizer based on Aho-Corasick with dynamic programming
    Test = 7,   // Dummy tokenizer for testing: rolling hash of fixed-size chunks -> tokens, tokens -> hex
    Plamo3 = 8, // PLaMo-3
}

/// <summary>
/// Represents LLaMA model.
/// </summary>
public abstract class Model : IEquatable<Model>, IComparable<Model>
{
    /// <summary>
    /// Initializes a new instance of the Model class.
    /// </summary>
    /// <param name="id">Model id.</param>
    /// <param name="client">REST client.</param>
    protected Model(string id, RestClient client)
    {
        this.Id = id;
        this.Client = client;
    }

    /// <summary>
    /// Gets rest client instance.
    /// </summary>
    protected RestClient Client { get; }

    /// <summary>
    /// Gets model identity.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Model's input modalities.
    /// </summary>
    public Modalities InputModalities { get; private set; }

    /// <summary>
    /// Model's output modalities.
    /// </summary>
    public Modalities OutputModalities { get; private set; }

    /// <summary>
    /// Current model status;
    /// </summary>
    public ModelStatus Status { get; internal set; }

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
    public VocabType VocabType { get; private set; }

    /// <summary>
    /// Quantization type.
    /// </summary>
    public string FType { get; private set; } = string.Empty;

    /// <summary>
    /// Media marker.
    /// </summary>
    public string MediaMarker { get; private set; } = string.Empty;

    /// <summary>
    /// Initiates async model loading, if model is unloaded.
    /// This method returns before the model is actually loaded and ready to use.
    /// Callers need to monitor model's load/unload events to determine its state.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task representing async operation.</returns>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        JsonResponse<JsonElement> response = await this.Client.SendWithJsonAsync<JsonElement>(
            HttpMethod.Post,
            "models/load",
            new { model = this.Id },
            ensureSuccess: false,
            cancellationToken).ConfigureAwait(false);

        if (response.Status == HttpStatusCode.OK)
        {
            // HTTP/200 response means model loading has started.
            // Double-check to make sure we actually received success response.
            SuccessResponseDto? success = response.Value.Deserialize<SuccessResponseDto>();
            if (success is null || !success.Success)
            {
                throw new LLamaServerException($"Error loading '{this.Id}'.");
            }

            return;
        }

        // We get back 400 if model is already running, or 503 if model loading is in progress.
        ErrorResponseDto error = response.Value.Deserialize<ErrorResponseDto>() ??
                                 throw new LLamaServerException("Error parsing error json response.", response.Json);
        if ((error.Error.Code == 400 && error.Error.Message.Equals("model is already running", StringComparison.OrdinalIgnoreCase)) ||
            (error.Error.Code == 503 && error.Error.Message.Equals("Loading model", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        throw new LLamaServerException($"Error loading '{this.Id}': HTTP/{error.Error.Code}, {error.Error.Message}.");
    }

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
    /// Refreshes loaded model properties.
    /// </summary>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>Task representing async operation.</returns>
    internal async Task RefreshModelPropsAsync(CancellationToken cancellationToken = default)
    {
        ModelPropsDto props = await this.Client.SendAsync<ModelPropsDto>(
            HttpMethod.Get,
            $"props?model={this.Id}",
            null,
            ensureSuccess: true,
            cancellationToken).ConfigureAwait(false);

        this.UpdateModelProperties(props);
    }

    /// <summary>
    /// Sets model information from model DTO.
    /// </summary>
    /// <param name="dto">Model DTO.</param>
    internal void SetModelInfo(ModelDto dto)
    {
        this.Status = Util.ConvertModelStatus(dto.Status.Value);
        this.InputModalities = Util.ConvertModalities(dto.Architecture?.InputModalities);
        this.OutputModalities = Util.ConvertModalities(dto.Architecture?.OutputModalities);
        this.MaxContextLength = dto.ContextLength ?? 0;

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
        this.Status = Util.ConvertModelStatus(data.Status);
        if (this.Status != ModelStatus.Loaded)
        {
            throw new InvalidOperationException($"Unexpected status '{this.Status}', expected status is 'Loaded'.");
        }

        this.InputModalities = Util.ConvertModalities(data.Info.Architecture.InputModalities);
        this.OutputModalities = Util.ConvertModalities(data.Info.Architecture.OutputModalities);
        this.UpdateModelMetadata(data.Info.Meta);
    }

    /// <summary>
    /// Update loaded model properties.
    /// </summary>
    /// <param name="props">Response returned by the /props endpoint.</param>
    internal virtual void UpdateModelProperties(ModelPropsDto props)
    {
        // TODO:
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
        this.VocabType = (VocabType)meta.VocabType;
        this.FType = meta.FType;
    }
}