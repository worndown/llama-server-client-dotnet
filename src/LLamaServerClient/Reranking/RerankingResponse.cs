namespace LLamaServerClient.Reranking;

/// <summary>
/// Contains the model identity, usage, and reranking results in server ranking order.
/// </summary>
public sealed class RerankingResponse
{
    /// <summary>
    /// Creates a response with a read-only copy of the results in their supplied order.
    /// </summary>
    /// <param name="model">The model identity returned by the server.</param>
    /// <param name="usage">The token usage across all scored query/document pairs.</param>
    /// <param name="results">The ranked results returned for the request documents.</param>
    internal RerankingResponse(string model, RerankingUsage usage, IEnumerable<RerankingResult> results)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(usage);
        ArgumentNullException.ThrowIfNull(results);
        this.Model = model;
        this.Usage = usage;
        this.Results = Array.AsReadOnly(results.ToArray());
    }

    /// <summary>
    /// Gets the model identity returned by the server.
    /// </summary>
    public string Model { get; }

    /// <summary>
    /// Gets the token usage across all scored pairs, including those omitted from the results.
    /// </summary>
    public RerankingUsage Usage { get; }

    /// <summary>
    /// Gets a read-only snapshot of the results in server ranking order, preserving ties.
    /// Each index refers to an original request document.
    /// </summary>
    /// <remarks>
    /// Results are sorted by non-increasing score and may contain a subset of documents when TopN limits the response.
    /// Results contain no document text or image payloads; use each index to retrieve the original request document.
    /// </remarks>
    public IReadOnlyList<RerankingResult> Results { get; }
}