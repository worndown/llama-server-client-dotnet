namespace LLamaServerClient.Embeddings;

/// <summary>
/// Contains all embedding vectors returned for one input.
/// </summary>
public sealed class EmbeddingResult
{
    /// <summary>
    /// Creates a result with independent copies of the supplied vectors.
    /// </summary>
    /// <param name="index">The zero-based input index.</param>
    /// <param name="vectors">The vectors returned for that input.</param>
    internal EmbeddingResult(int index, IEnumerable<ReadOnlyMemory<float>> vectors)
    {
        ArgumentNullException.ThrowIfNull(vectors);
        this.Index = index;
        this.Vectors = Array.AsReadOnly(vectors.Select(vector => (ReadOnlyMemory<float>)vector.ToArray()).ToArray());
    }

    /// <summary>
    /// Gets the zero-based index of the corresponding request content.
    /// </summary>
    public int Index { get; }

    /// <summary>
    /// Gets a read-only snapshot of all returned vectors without pooling, truncation, or normalization.
    /// Pooled output contains one vector; unpooled output retains every per-token vector.
    /// </summary>
    public IReadOnlyList<ReadOnlyMemory<float>> Vectors { get; }
}