namespace LLamaServerClient.Reranking;

/// <summary>
/// Contains the relevance score returned for one document.
/// </summary>
public sealed class RerankingResult
{
    /// <summary>
    /// Creates a result with the original document index and unchanged model score.
    /// </summary>
    /// <param name="index">The zero-based index of the original request document.</param>
    /// <param name="relevanceScore">The score returned by the model.</param>
    internal RerankingResult(int index, double relevanceScore)
    {
        this.Index = index;
        this.RelevanceScore = relevanceScore;
    }

    /// <summary>
    /// Gets the zero-based index of the corresponding request document.
    /// </summary>
    public int Index { get; }

    /// <summary>
    /// Gets the model's relevance score without normalization or restriction to [0, 1].
    /// </summary>
    /// <remarks>Finite server scores, including failure sentinel values, are preserved; the response has no separate failure flag.</remarks>
    public double RelevanceScore { get; }
}