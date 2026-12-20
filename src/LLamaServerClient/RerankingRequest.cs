namespace LLamaServerClient;

/// <summary>
/// Contains a query, documents, and an optional result limit for reranking.
/// </summary>
public sealed class RerankingRequest
{
    private int? topN;

    /// <summary>
    /// Creates a request with a read-only copy of the supplied documents.
    /// </summary>
    /// <param name="query">The query to compare against each document.</param>
    /// <param name="documents">The nonempty collection of documents to rank.</param>
    /// <exception cref="ArgumentNullException">query or documents is null.</exception>
    /// <exception cref="ArgumentException">documents is empty or contains null entries.</exception>
    public RerankingRequest(RerankingContent query, IEnumerable<RerankingContent> documents)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(documents);
        RerankingContent[] snapshot = documents.ToArray();
        if (snapshot.Length == 0)
        {
            throw new ArgumentException("A request must contain at least one document.", nameof(documents));
        }

        if (snapshot.Any(document => document is null))
        {
            throw new ArgumentException("A request cannot contain null documents.", nameof(documents));
        }

        this.Query = query;
        this.Documents = Array.AsReadOnly(snapshot);
    }

    /// <summary>
    /// Gets the query compared against each document.
    /// </summary>
    public RerankingContent Query { get; }

    /// <summary>
    /// Gets a read-only snapshot of the documents in input order.
    /// </summary>
    public IReadOnlyList<RerankingContent> Documents { get; }

    /// <summary>
    /// Gets or initializes the maximum number of results, or null to retain the server's default.
    /// </summary>
    /// <remarks>
    /// Zero requests no results. Values exceeding the document count are accepted.
    /// The server scores every query/document pair regardless of this limit.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int? TopN
    {
        get => this.topN;
        init
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "TopN must be nonnegative.");
            }

            this.topN = value;
        }
    }
}
