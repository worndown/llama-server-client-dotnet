using System.Text.Json;
using LLamaServerClient.DTO;
using LLamaServerClient.Transport;

namespace LLamaServerClient.Reranking;

/// <summary>
/// Represents a model classified for document reranking.
/// </summary>
public class RerankerModel : Model
{
    /// <summary>
    /// Initializes a new instance of the RerankerModel class.
    /// </summary>
    /// <param name="id">Model id.</param>
    /// <param name="client">REST client.</param>
    /// <param name="lifetimeToken">Server lifetime cancellation token.</param>
    internal RerankerModel(string id, RestClient client, CancellationToken lifetimeToken = default)
        : base(id, client, lifetimeToken)
    {
    }

    /// <summary>
    /// Reranks the supplied documents against a query using the native /reranking endpoint in Jina format.
    /// </summary>
    /// <param name="request">The query, documents, and optional result limit.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Independent results in server ranking order with model identity and usage.</returns>
    /// <exception cref="ArgumentNullException">request is null.</exception>
    /// <exception cref="ArgumentException">Text in an image-bearing pair contains the current media marker.</exception>
    /// <exception cref="NotSupportedException">An input modality is unsupported by this model.</exception>
    /// <exception cref="InvalidOperationException">The model is not resident with current properties, requires a nonempty media marker, or is no longer listed by the server.</exception>
    /// <exception cref="HttpRequestException">The request or event connection fails; unsuccessful HTTP responses retain their status code and server error details.</exception>
    /// <exception cref="IOException">A response or event stream fails.</exception>
    /// <exception cref="JsonException">The server response is malformed or contains unusable reranking results.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels, shutdown interrupts the request, or HttpClient reaches its native timeout.</exception>
    /// <exception cref="ObjectDisposedException">The request starts after server disposal.</exception>
    /// <exception cref="TimeoutException">A library-owned event recovery deadline expires.</exception>
    /// <remarks>
    /// Call LoadAsync for nonresident models before reranking. Loaded and Sleeping models require properties initialized for their current residency.
    /// Sleeping models may wake through server inference; status continues to follow server events.
    /// Requests share the model's load/unload semaphore. The server inserts media markers and formats each query/document pair.
    /// Text precedes images in each content item; text/image interleaving is unsupported.
    /// The server requires --reranking, or --embedding --pooling rank. Images also require a compatible --mmproj and rerank template.
    /// Bidirectional encoder rerankers must fit each whole formatted pair within --ubatch-size; causal rerankers can split prompts across batches.
    /// The server reports projector, template, decoding, tokenization, and input-size failures. The client does not truncate inputs.
    /// Results retain descending server score order and ties; indices identify original documents. Usage includes every scored pair, even with TopN = 0.
    /// Terminal event processing failures propagate with their original types. Caller cancellation takes precedence.
    /// </remarks>
    /// <example>
    /// <code>
    /// if (model.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
    /// {
    ///     await model.LoadAsync(cancellationToken);
    /// }
    /// var request = new RerankingRequest(
    ///     RerankingContent.FromImages([redImageBytes, blueImageBytes], "Red and blue squares."), [
    ///         RerankingContent.Text("Two colored squares."),
    ///         RerankingContent.Image(redImageBytes),
    ///         RerankingContent.Image(blueImageBytes, "A blue square.")
    ///     ]) { TopN = 2 };
    /// RerankingResponse response = await model.RerankAsync(request, cancellationToken);
    /// foreach (RerankingResult result in response.Results)
    /// {
    ///     RerankingContent document = request.Documents[result.Index];
    ///     Console.WriteLine($"Document {result.Index}: {result.RelevanceScore}, {document.Images.Count} images");
    /// }
    /// </code>
    /// </example>
    public Task<RerankingResponse> RerankAsync(RerankingRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.RunRequestAsync(
            (inputModalities, mediaMarker, token) => this.SendRerankingRequestAsync(request, inputModalities, mediaMarker, token),
            cancellationToken);
    }

    /// <summary>
    /// Reranks a batch of text documents against a query, preserving supplied text and document order.
    /// </summary>
    /// <param name="query">The nonempty query text.</param>
    /// <param name="documents">The nonempty collection of nonempty document texts.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Results in server ranking order with indices referring to the supplied documents.</returns>
    /// <exception cref="ArgumentNullException">query or documents is null, or documents contains a null entry.</exception>
    /// <exception cref="ArgumentException">query is empty, or documents is empty or contains an empty entry.</exception>
    /// <remarks>Call LoadAsync for nonresident models before reranking. Uses the request-based overload with the server's default result limit.</remarks>
    /// <example>
    /// <code>
    /// if (model.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
    /// {
    ///     await model.LoadAsync(cancellationToken);
    /// }
    /// string[] documents = ["Machine learning is a subset of artificial intelligence.", "A python is a large snake."];
    /// RerankingResponse response = await model.RerankAsync("What is machine learning?", documents, cancellationToken);
    /// foreach (RerankingResult result in response.Results)
    /// {
    ///     Console.WriteLine($"{result.RelevanceScore}: {documents[result.Index]}");
    /// }
    /// </code>
    /// </example>
    public Task<RerankingResponse> RerankAsync(
        string query, IEnumerable<string> documents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        return this.RerankAsync(new RerankingRequest(RerankingContent.Text(query), documents.Select(RerankingContent.Text)), cancellationToken);
    }

    /// <summary>
    /// Reranks one text document against a query, preserving the supplied text exactly.
    /// </summary>
    /// <param name="query">The nonempty query text.</param>
    /// <param name="document">The nonempty document text.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>One result with model identity and usage.</returns>
    /// <exception cref="ArgumentNullException">query or document is null.</exception>
    /// <exception cref="ArgumentException">query or document is empty.</exception>
    /// <remarks>Call LoadAsync for nonresident models before reranking. Uses the request-based overload with the server's default result limit.</remarks>
    /// <example>
    /// <code>
    /// if (model.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
    /// {
    ///     await model.LoadAsync(cancellationToken);
    /// }
    /// RerankingResponse response = await model.RerankAsync(
    ///     "What is machine learning?", "Machine learning is a subset of artificial intelligence.", cancellationToken);
    /// </code>
    /// </example>
    public Task<RerankingResponse> RerankAsync(string query, string document, CancellationToken cancellationToken = default)
        => this.RerankAsync(new RerankingRequest(RerankingContent.Text(query), [RerankingContent.Text(document)]), cancellationToken);

    /// <summary>
    /// Builds the native Jina payload using current input modalities and the media marker.
    /// </summary>
    /// <param name="request">The query, documents, and optional result limit.</param>
    /// <returns>A payload routed to this model, preserving supplied text and image order.</returns>
    /// <exception cref="ArgumentNullException">request is null.</exception>
    /// <exception cref="ArgumentException">Text in an image-bearing pair contains the current media marker.</exception>
    /// <exception cref="NotSupportedException">An input modality is unsupported by this model.</exception>
    /// <exception cref="InvalidOperationException">Images are present but the current media marker is empty.</exception>
    internal RerankingRequestDto CreateRequestPayload(RerankingRequest request)
        => this.CreateRequestPayload(request, this.InputModalities, this.MediaMarker);

    /// <summary>
    /// Sets loaded model properties.
    /// </summary>
    /// <param name="props">Response returned by the /props endpoint.</param>
    internal override void UpdateModelProperties(ModelPropsDto props)
    {
        base.UpdateModelProperties(props);

        // TODO: extract reranking model properties
    }

    /// <summary>
    /// Identifies nonempty text and images used by one query or document.
    /// </summary>
    private static ModelModalities GetInputModalities(RerankingContent content)
    {
        ModelModalities modalities = ModelModalities.Unknown;
        if (content.TextValue is { Length: > 0 })
        {
            modalities |= ModelModalities.Text;
        }

        if (content.Images.Count != 0)
        {
            modalities |= ModelModalities.Image;
        }

        return modalities;
    }

    /// <summary>
    /// Preserves text or encodes ordered images as raw base64 without inserting media markers.
    /// </summary>
    private static object CreateContentPayload(RerankingContent content)
    {
        if (content.Images.Count == 0)
        {
            return content.TextValue!;
        }

        return new RerankingMultimodalContentDto
        {
            Text = content.TextValue,
            Images = content.Images.Select(image => Convert.ToBase64String(image.Span)).ToArray()
        };
    }

    /// <summary>
    /// Sends the prepared native payload and snapshots validated results without changing model status.
    /// </summary>
    private async Task<RerankingResponse> SendRerankingRequestAsync(
        RerankingRequest request, ModelModalities inputModalities, string mediaMarker, CancellationToken cancellationToken)
    {
        RerankingRequestDto payload = this.CreateRequestPayload(request, inputModalities, mediaMarker);
        RerankingResponseDto response = await this.Client.SendAsync<RerankingResponseDto>(
            HttpMethod.Post, "reranking", payload, ensureSuccess: true, cancellationToken).ConfigureAwait(false);
        ResponseValidation.ValidateReranking(response, request.Documents.Count, request.TopN);
        return new RerankingResponse(response.Model,
            new RerankingUsage(response.Usage.PromptTokens, response.Usage.TotalTokens),
            response.Results.Select(result => new RerankingResult(result.Index, result.RelevanceScore)));
    }

    /// <summary>
    /// Builds the native payload using the input properties captured by the request runner.
    /// </summary>
    private RerankingRequestDto CreateRequestPayload(RerankingRequest request, ModelModalities inputModalities, string mediaMarker)
    {
        ArgumentNullException.ThrowIfNull(request);
        ModelModalities usedModalities = GetInputModalities(request.Query);
        foreach (RerankingContent document in request.Documents)
        {
            usedModalities |= GetInputModalities(document);
        }

        ModelModalities unsupportedModalities = usedModalities & ~inputModalities;
        if (unsupportedModalities != ModelModalities.Unknown)
        {
            throw new NotSupportedException($"Model '{this.Id}' does not support {unsupportedModalities} input.");
        }

        if ((usedModalities & ModelModalities.Image) != 0)
        {
            if (mediaMarker.Length == 0)
            {
                throw new InvalidOperationException($"Model '{this.Id}' requires a nonempty media marker for multimodal content.");
            }

            if (request.Query.TextValue?.Contains(mediaMarker, StringComparison.Ordinal) == true ||
                request.Documents.Any(document =>
                    (request.Query.Images.Count != 0 || document.Images.Count != 0) &&
                    document.TextValue?.Contains(mediaMarker, StringComparison.Ordinal) == true))
            {
                throw new ArgumentException("Text in an image-bearing pair cannot contain the current media marker.", nameof(request));
            }
        }

        return new RerankingRequestDto
        {
            Model = this.Id,
            Query = CreateContentPayload(request.Query),
            Documents = request.Documents.Select(CreateContentPayload).ToArray(),
            TopN = request.TopN
        };
    }
}