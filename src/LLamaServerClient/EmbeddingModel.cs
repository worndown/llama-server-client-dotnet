using System.Text;
using System.Text.Json;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

/// <summary>
/// Represents a model classified for embedding generation.
/// </summary>
public class EmbeddingModel : Model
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

