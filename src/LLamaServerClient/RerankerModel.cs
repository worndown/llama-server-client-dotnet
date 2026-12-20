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
    /// Sets loaded model properties.
    /// </summary>
    /// <param name="props">Response returned by the /props endpoint.</param>
    internal override void UpdateModelProperties(ModelPropsDto props)
    {
        base.UpdateModelProperties(props);

        // TODO: extract reranking model properties
    }
}

