namespace LLamaServerClient.Embeddings;

/// <summary>
/// Contains the embedding results ordered by input index.
/// </summary>
public sealed class EmbeddingResponse
{
    /// <summary>
    /// Creates a response with a read-only copy of the supplied results in input order.
    /// </summary>
    /// <param name="results">The results returned for the request contents.</param>
    internal EmbeddingResponse(IEnumerable<EmbeddingResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        this.Results = Array.AsReadOnly(results.OrderBy(result => result.Index).ToArray());
    }

    /// <summary>
    /// Gets a read-only snapshot of the results ordered by their zero-based input index.
    /// </summary>
    public IReadOnlyList<EmbeddingResult> Results { get; }
}