namespace LLamaServerClient;

using LLamaServerClient.DTO;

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
    /// Reranks the supplied documents against a query.
    /// </summary>
    /// <param name="request">The query, documents, and optional result limit.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Independent results in server ranking order with model identity and usage.</returns>
    /// <exception cref="ArgumentNullException">request is null.</exception>
    /// <exception cref="NotImplementedException">Reranking request execution is not implemented yet.</exception>
    public Task<RerankingResponse> RerankAsync(RerankingRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // TODO: implement native reranking requests through the model request runner.
        throw new NotImplementedException("Reranking request execution is not implemented yet.");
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
    /// <exception cref="NotImplementedException">Reranking request execution is not implemented yet.</exception>
    /// <remarks>Uses the request-based overload with the server's default result limit.</remarks>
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
    /// <exception cref="NotImplementedException">Reranking request execution is not implemented yet.</exception>
    /// <remarks>Uses the request-based overload with the server's default result limit.</remarks>
    public Task<RerankingResponse> RerankAsync(string query, string document, CancellationToken cancellationToken = default)
        => this.RerankAsync(new RerankingRequest(RerankingContent.Text(query), [RerankingContent.Text(document)]), cancellationToken);

    /// <summary>
    /// Sends the native payload and snapshots validated results in server ranking order.
    /// </summary>
    /// <remarks>The caller coordinates model lifecycle and input validation.</remarks>
    internal async Task<RerankingResponse> SendRerankingRequestAsync(
        RerankingRequest request, CancellationToken cancellationToken = default)
    {
        RerankingRequestDto payload = this.CreateRequestPayload(request);
        RerankingResponseDto response = await this.Client.SendAsync<RerankingResponseDto>(
            HttpMethod.Post, "reranking", payload, ensureSuccess: true, cancellationToken).ConfigureAwait(false);
        ResponseValidation.ValidateReranking(response, request.Documents.Count, request.TopN);
        return new RerankingResponse(response.Model,
            new RerankingUsage(response.Usage.PromptTokens, response.Usage.TotalTokens),
            response.Results.Select(result => new RerankingResult(result.Index, result.RelevanceScore)));
    }

    /// <summary>
    /// Builds the native Jina payload with an array of documents, including for one document.
    /// </summary>
    /// <param name="request">The query, documents, and optional result limit.</param>
    /// <returns>A payload routed to this model, preserving supplied text and image order.</returns>
    /// <exception cref="ArgumentNullException">request is null.</exception>
    internal RerankingRequestDto CreateRequestPayload(RerankingRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new RerankingRequestDto
        {
            Model = this.Id,
            Query = CreateContentPayload(request.Query),
            Documents = request.Documents.Select(CreateContentPayload).ToArray(),
            TopN = request.TopN
        };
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
    /// Sets loaded model properties.
    /// </summary>
    /// <param name="props">Response returned by the /props endpoint.</param>
    internal override void UpdateModelProperties(ModelPropsDto props)
    {
        base.UpdateModelProperties(props);

        // TODO: extract reranking model properties
    }
}

