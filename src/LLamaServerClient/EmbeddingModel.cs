using System.Text;
using System.Text.Json;
using LLamaServerClient.DTO;
using Microsoft.Extensions.AI;

namespace LLamaServerClient;

/// <summary>
/// Represents a model classified for embedding generation.
/// </summary>
/// <remarks>
/// Implements IEmbeddingGenerator for text inputs with pooled output and optional local Matryoshka prefix reduction.
/// Call LoadAsync before generation. The owning LLamaServer controls transport lifetime.
/// Use EmbedAsync to preserve multimodal inputs and per-token vectors.
/// </remarks>
public class EmbeddingModel : Model, IEmbeddingGenerator<string, Embedding<float>>
{
    /// <summary>
    /// Initializes a new instance of the EmbeddingModel class.
    /// </summary>
    /// <param name="id">Model id.</param>
    /// <param name="client">REST client.</param>
    /// <param name="lifetimeToken">Server lifetime cancellation token.</param>
    internal EmbeddingModel(string id, RestClient client, CancellationToken lifetimeToken = default)
        : base(id, client, lifetimeToken)
    {
    }

    /// <summary>
    /// Generates embeddings for the supplied contents using the native /embedding endpoint.
    /// </summary>
    /// <param name="request">The contents and optional server normalization.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Independent results in input order, preserving all returned vectors.</returns>
    /// <exception cref="ArgumentNullException">request is null.</exception>
    /// <exception cref="ArgumentException">Multimodal text contains the current media marker.</exception>
    /// <exception cref="NotSupportedException">An input modality is unsupported by this model.</exception>
    /// <exception cref="InvalidOperationException">The model is not resident with current properties, requires a nonempty media marker, or is no longer listed by the server.</exception>
    /// <exception cref="HttpRequestException">The request or event connection fails; unsuccessful HTTP responses retain their status code and server error details.</exception>
    /// <exception cref="IOException">A response or event stream fails.</exception>
    /// <exception cref="JsonException">The server response is malformed or contains unusable embedding results.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels, shutdown interrupts the request, or HttpClient reaches its native timeout.</exception>
    /// <exception cref="ObjectDisposedException">The request starts after server disposal.</exception>
    /// <exception cref="TimeoutException">A library-owned event recovery deadline expires.</exception>
    /// <remarks>
    /// Call LoadAsync before embedding. Loaded and Sleeping models require properties initialized for their current residency.
    /// Sleeping models may wake through server inference; status continues to follow server events.
    /// Requests share the model's load/unload semaphore and preserve server pooling and normalization.
    /// Terminal event processing failures propagate with their original types. Caller cancellation takes precedence.
    /// </remarks>
    /// <example>
    /// <code>
    /// await model.LoadAsync(cancellationToken);
    /// var request = new EmbeddingRequest([
    ///     EmbeddingContent.Text("The quick brown fox"),
    ///     EmbeddingContent.FromParts(
    ///         EmbeddingPart.Text("Describe this image: "),
    ///         EmbeddingPart.Image(imageBytes))
    /// ]) { Normalization = -1 };
    /// EmbeddingResponse response = await model.EmbedAsync(request, cancellationToken);
    /// foreach (EmbeddingResult result in response.Results)
    /// {
    ///     foreach (ReadOnlyMemory&lt;float&gt; vector in result.Vectors)
    ///     {
    ///         Console.WriteLine($"Input {result.Index}: {vector.Length} dimensions");
    ///     }
    /// }
    /// </code>
    /// </example>
    public Task<EmbeddingResponse> EmbedAsync(EmbeddingRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.RunRequestAsync(
            (inputModalities, mediaMarker, token) => this.SendEmbeddingRequestAsync(request, inputModalities, mediaMarker, token),
            cancellationToken);
    }

    /// <summary>
    /// Generates embeddings for one text input, preserving the supplied text exactly.
    /// </summary>
    /// <param name="content">The nonempty text to embed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>One result containing all returned embedding vectors.</returns>
    /// <exception cref="ArgumentNullException">content is null.</exception>
    /// <exception cref="ArgumentException">content is empty.</exception>
    /// <remarks>Call LoadAsync before embedding. Uses the request-based overload with the server's configured normalization.</remarks>
    /// <example>
    /// <code>
    /// await model.LoadAsync(cancellationToken);
    /// EmbeddingResponse response = await model.EmbedAsync("The quick brown fox", cancellationToken);
    /// </code>
    /// </example>
    public Task<EmbeddingResponse> EmbedAsync(string content, CancellationToken cancellationToken = default)
        => this.EmbedAsync(new EmbeddingRequest([EmbeddingContent.Text(content)]), cancellationToken);

    /// <summary>
    /// Generates embeddings for a batch of text inputs, preserving their supplied order and text.
    /// </summary>
    /// <param name="contents">The nonempty collection of nonempty text inputs.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Results in input order, each containing all returned embedding vectors.</returns>
    /// <exception cref="ArgumentNullException">contents is null or contains a null input.</exception>
    /// <exception cref="ArgumentException">contents is empty or contains an empty input.</exception>
    /// <remarks>Call LoadAsync before embedding. Uses the request-based overload with the server's configured normalization.</remarks>
    /// <example>
    /// <code>
    /// await model.LoadAsync(cancellationToken);
    /// EmbeddingResponse response = await model.EmbedAsync(
    ///     new[] { "The quick brown fox", "A quiet morning" }, cancellationToken);
    /// </code>
    /// </example>
    public Task<EmbeddingResponse> EmbedAsync(IEnumerable<string> contents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contents);
        return this.EmbedAsync(new EmbeddingRequest(contents.Select(EmbeddingContent.Text)), cancellationToken);
    }

    #region IEmbeddingGenerator

    /// <summary>
    /// Generates one embedding per text input using the native /embedding endpoint.
    /// </summary>
    /// <param name="values">The nonempty sequence of nonempty texts, preserved exactly in input order.</param>
    /// <param name="options">Optional reduced dimensions, matching model ID, and native embd_normalize value.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>Independent embeddings in input order with this model's ID. Unavailable timestamps and usage are unset.</returns>
    /// <exception cref="ArgumentNullException">values is null or contains a null text.</exception>
    /// <exception cref="ArgumentException">values is empty, contains empty text, ModelId differs ordinally from this model's ID, or embd_normalize is neither null nor an Int32.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Dimensions is not strictly between zero and the native default, or embd_normalize is less than -1.</exception>
    /// <exception cref="NotSupportedException">An additional option or RawRepresentationFactory is supplied, text input is unsupported, or an input returns multiple vectors and requires server pooling.</exception>
    /// <exception cref="InvalidOperationException">The model is not resident with current properties, is no longer listed, or reduction is requested without positive native default dimensions.</exception>
    /// <exception cref="JsonException">The response is malformed, a full vector has an unexpected dimension count during reduction, or a reduced prefix has zero norm.</exception>
    /// <exception cref="HttpRequestException">The HTTP request or event connection fails.</exception>
    /// <exception cref="IOException">The response or event stream fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels, shutdown interrupts generation, or HttpClient times out.</exception>
    /// <exception cref="ObjectDisposedException">Generation starts after server disposal.</exception>
    /// <exception cref="TimeoutException">A library-owned event recovery deadline expires.</exception>
    /// <remarks>
    /// Inputs and supported options are snapshotted before asynchronous work. Requires a Loaded or Sleeping model
    /// with current properties and exactly one server vector per input; configure server pooling accordingly.
    /// Dimensions requests local prefix truncation followed by L2 normalization, even with embd_normalize = -1.
    /// Choose a model suitable for Matryoshka reduction; capabilities are not detected. Reduced dimensions must be
    /// greater than zero and less than the native default captured when the request acquires the load/unload gate.
    /// With Dimensions unset, server vector values are preserved. Only AdditionalProperties["embd_normalize"]
    /// is supported, as null or Int32; its native value is forwarded unchanged. RawRepresentationFactory is never invoked.
    /// Generation shares native embedding lifecycle and cancellation handling and does not load automatically.
    /// </remarks>
    /// <example>
    /// <code>
    /// await model.LoadAsync(cancellationToken);
    /// IEmbeddingGenerator&lt;string, Embedding&lt;float&gt;&gt; generator = model;
    /// GeneratedEmbeddings&lt;Embedding&lt;float&gt;&gt; full = await generator.GenerateAsync(
    ///     new[] { "The quick brown fox", "A quiet morning" }, cancellationToken: cancellationToken);
    /// var options = new EmbeddingGenerationOptions { Dimensions = model.EmbeddingDimensions / 2 };
    /// GeneratedEmbeddings&lt;Embedding&lt;float&gt;&gt; reduced = await generator.GenerateAsync(
    ///     new[] { "The quick brown fox" }, options, cancellationToken);
    /// </code>
    /// </example>
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        int? dimensions = options?.Dimensions;
        if (options?.ModelId is { } modelId && !string.Equals(modelId, this.Id, StringComparison.Ordinal))
        {
            throw new ArgumentException($"ModelId must match model '{this.Id}'.", nameof(options));
        }

        if (options?.RawRepresentationFactory is not null)
        {
            throw new NotSupportedException("RawRepresentationFactory is not supported for embedding generation.");
        }

        int? normalization = null;
        if (options?.AdditionalProperties is { } additionalProperties)
        {
            foreach ((string name, object? value) in additionalProperties)
            {
                if (!string.Equals(name, "embd_normalize", StringComparison.Ordinal))
                {
                    throw new NotSupportedException($"Embedding option '{name}' is not supported.");
                }

                normalization = value switch
                {
                    null => null,
                    int number => number,
                    _ => throw new ArgumentException("embd_normalize must be null or an Int32.", nameof(options))
                };
            }
        }

        EmbeddingRequest request = new(values.Select(EmbeddingContent.Text)) { Normalization = normalization };
        if (dimensions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), dimensions, "Dimensions must be greater than zero.");
        }

        return this.RunRequestAsync(async (inputModalities, mediaMarker, token) =>
        {
            int defaultDimensions = this.EmbeddingDimensions;
            if (dimensions is { } requestedDimensions)
            {
                if (defaultDimensions <= 0)
                {
                    throw new InvalidOperationException($"Model '{this.Id}' requires positive native default dimensions for reduction.");
                }

                if (requestedDimensions >= defaultDimensions)
                {
                    throw new ArgumentOutOfRangeException(nameof(options), requestedDimensions,
                        $"Dimensions must be less than the native default of {defaultDimensions}.");
                }
            }

            EmbeddingResponse response = await this.SendEmbeddingRequestAsync(request, inputModalities, mediaMarker, token).ConfigureAwait(false);
            GeneratedEmbeddings<Embedding<float>> embeddings = new(response.Results.Count);
            foreach (EmbeddingResult result in response.Results)
            {
                if (result.Vectors.Count != 1)
                {
                    throw new NotSupportedException($"Input {result.Index} returned {result.Vectors.Count} vectors; configure server pooling to return one vector per input.");
                }

                ReadOnlyMemory<float> vector = result.Vectors[0];
                if (dimensions is { } count)
                {
                    if (vector.Length != defaultDimensions)
                    {
                        throw new JsonException($"Input {result.Index} must contain {defaultDimensions} native dimensions; actual count: {vector.Length}.");
                    }

                    float[] prefix = vector.Span[..count].ToArray();
                    double sumOfSquares = 0;
                    foreach (float value in prefix)
                    {
                        sumOfSquares += (double)value * value;
                    }

                    double norm = Math.Sqrt(sumOfSquares);
                    if (norm == 0)
                    {
                        throw new JsonException($"Input {result.Index} has a reduced prefix with zero L2 norm.");
                    }

                    for (int i = 0; i < prefix.Length; i++)
                    {
                        prefix[i] = (float)(prefix[i] / norm);
                    }

                    vector = prefix;
                }

                embeddings.Add(new Embedding<float>(vector) { ModelId = this.Id });
            }

            return embeddings;
        }, cancellationToken);
    }

    /// <summary>
    /// Leaves the shared transport available to the owning server and other models.
    /// </summary>
    /// <remarks>The owning LLamaServer controls transport lifetime. Repeated calls have no effect.</remarks>
    public void Dispose()
    {
    }

    /// <summary>
    /// Gets this generator or its metadata for a compatible unkeyed service type.
    /// </summary>
    /// <param name="serviceType">The type of object being requested.</param>
    /// <param name="serviceKey">An optional key that can be used to help identify the target service.</param>
    /// <returns>The found object, otherwise <see langword="null" />.</returns>
    /// <exception cref="T:System.ArgumentNullException"><paramref name="serviceType" /> is <see langword="null" />.</exception>
    /// <remarks>
    /// Compatible service types return this instance. EmbeddingGeneratorMetadata reports provider llamacpp,
    /// the base URI, model ID, and native default dimensions, or null dimensions when unknown or nonpositive.
    /// Unknown service types and keyed requests return null.
    /// </remarks>
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null)
        {
            return null;
        }

        if (serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        int defaultDimensions = this.EmbeddingDimensions;
        return serviceType == typeof(EmbeddingGeneratorMetadata)
            ? new EmbeddingGeneratorMetadata("llamacpp", this.Client.BaseUri, this.Id,
                defaultDimensions > 0 ? defaultDimensions : null)
            : null;
    }

    #endregion

    /// <summary>
    /// Sends the prepared native payload and snapshots validated results without changing model status.
    /// </summary>
    private async Task<EmbeddingResponse> SendEmbeddingRequestAsync(
        EmbeddingRequest request, ModelModalities inputModalities, string mediaMarker, CancellationToken cancellationToken)
    {
        EmbeddingRequestDto payload = this.CreateRequestPayload(request, inputModalities, mediaMarker);
        EmbeddingResultDto[] results = await this.Client.SendAsync<EmbeddingResultDto[]>(
            HttpMethod.Post, "embedding", payload, ensureSuccess: true, cancellationToken).ConfigureAwait(false);
        ResponseValidation.ValidateEmbeddings(results, request.Contents.Count);
        return new EmbeddingResponse(results.Select(result => new EmbeddingResult(
            result.Index, result.Embedding.Select(vector => (ReadOnlyMemory<float>)vector))));
    }

    /// <summary>
    /// Builds the native /embedding payload using current input modalities and the media marker.
    /// </summary>
    /// <param name="request">The contents and optional server normalization.</param>
    /// <returns>A payload routed to this model, with scalar content for one input or an array for a batch.</returns>
    /// <exception cref="ArgumentNullException">request is null.</exception>
    /// <exception cref="ArgumentException">Multimodal text contains the current media marker.</exception>
    /// <exception cref="NotSupportedException">An input modality is unsupported by this model.</exception>
    /// <exception cref="InvalidOperationException">Media is present but the current media marker is empty.</exception>
    internal EmbeddingRequestDto CreateRequestPayload(EmbeddingRequest request)
        => this.CreateRequestPayload(request, this.InputModalities, this.MediaMarker);

    /// <summary>
    /// Builds the native payload using the input properties captured by the request runner.
    /// </summary>
    private EmbeddingRequestDto CreateRequestPayload(EmbeddingRequest request, ModelModalities inputModalities, string mediaMarker)
    {
        ArgumentNullException.ThrowIfNull(request);
        object[] contents = request.Contents
            .Select(content => this.CreateContentPayload(content, inputModalities, mediaMarker)).ToArray();

        return new EmbeddingRequestDto
        {
            Model = this.Id,
            Content = contents.Length == 1 ? contents[0] : contents,
            Normalization = request.Normalization
        };
    }

    /// <summary>
    /// Preserves text or composes ordered multimodal text and raw base64 payloads.
    /// </summary>
    private object CreateContentPayload(EmbeddingContent content, ModelModalities inputModalities, string mediaMarker)
    {
        if (content.TextValue is { } textValue)
        {
            this.RequireInputModalities(ModelModalities.Text, inputModalities);
            return textValue;
        }

        ModelModalities usedModalities = ModelModalities.Unknown;
        foreach (EmbeddingPart part in content.Parts)
        {
            usedModalities |= part switch
            {
                EmbeddingPart.TextPart textPart when textPart.Value.Length != 0 => ModelModalities.Text,
                EmbeddingPart.MediaPart mediaPart => mediaPart.Modality,
                _ => ModelModalities.Unknown
            };
        }

        this.RequireInputModalities(usedModalities, inputModalities);
        if (mediaMarker.Length == 0)
        {
            throw new InvalidOperationException($"Model '{this.Id}' requires a nonempty media marker for multimodal content.");
        }

        StringBuilder prompt = new();
        StringBuilder text = new();
        List<string> multimodalData = [];
        foreach (EmbeddingPart part in content.Parts)
        {
            if (part is EmbeddingPart.TextPart textPart)
            {
                text.Append(textPart.Value);
            }
            else if (part is EmbeddingPart.MediaPart mediaPart)
            {
                AppendText();
                prompt.Append(mediaMarker);
                multimodalData.Add(Convert.ToBase64String(mediaPart.Data.Span));
            }
        }

        AppendText();
        return new EmbeddingMultimodalContentDto
        {
            PromptString = prompt.ToString(),
            MultimodalData = multimodalData.ToArray()
        };

        void AppendText()
        {
            string value = text.ToString();
            if (value.Contains(mediaMarker, StringComparison.Ordinal))
            {
                throw new ArgumentException("Multimodal text cannot contain the current media marker.", nameof(content));
            }

            prompt.Append(value);
            text.Clear();
        }
    }

    /// <summary>
    /// Rejects used modalities that are absent from the current model inputs.
    /// </summary>
    private void RequireInputModalities(ModelModalities modalities, ModelModalities inputModalities)
    {
        ModelModalities unsupportedModalities = modalities & ~inputModalities;
        if (unsupportedModalities != ModelModalities.Unknown)
        {
            throw new NotSupportedException($"Model '{this.Id}' does not support {unsupportedModalities} input.");
        }
    }

    /// <summary>
    /// Sets loaded model properties.
    /// </summary>
    /// <param name="props">Response returned by the /props endpoint.</param>
    internal override void UpdateModelProperties(ModelPropsDto props)
    {
        base.UpdateModelProperties(props);

        // TODO: extract embedding model properties
    }
}

