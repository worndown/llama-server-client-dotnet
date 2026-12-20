namespace LLamaServerClient;

/// <summary>
/// Contains one or more inputs and optional server normalization for embedding generation.
/// </summary>
public sealed class EmbeddingRequest
{
    private int? normalization;

    /// <summary>
    /// Creates a request with a read-only copy of the supplied contents.
    /// </summary>
    /// <param name="contents">The nonempty collection of inputs, each producing one embedding result.</param>
    /// <exception cref="ArgumentNullException">contents is null.</exception>
    /// <exception cref="ArgumentException">contents is empty or contains null entries.</exception>
    public EmbeddingRequest(IEnumerable<EmbeddingContent> contents)
    {
        ArgumentNullException.ThrowIfNull(contents);
        EmbeddingContent[] snapshot = contents.ToArray();
        if (snapshot.Length == 0)
        {
            throw new ArgumentException("A request must contain at least one content.", nameof(contents));
        }

        if (snapshot.Any(content => content is null))
        {
            throw new ArgumentException("A request cannot contain null contents.", nameof(contents));
        }

        this.Contents = Array.AsReadOnly(snapshot);
    }

    /// <summary>
    /// Gets a read-only snapshot of the contents in input order.
    /// </summary>
    public IReadOnlyList<EmbeddingContent> Contents { get; }

    /// <summary>
    /// Gets or initializes the server's embd_normalize value, or null to retain its configured default.
    /// Accepts -1, 0, 1, 2, and integers greater than 2; normalization is performed by the server.
    /// </summary>
    /// <remarks>
    /// Null omits the option from the request, normally retaining L2 normalization.
    /// Use -1 to disable normalization or 2 to request L2 normalization. Pooling remains a server setting.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than -1.</exception>
    public int? Normalization
    {
        get => this.normalization;
        init
        {
            if (value < -1)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Normalization must be at least -1.");
            }

            this.normalization = value;
        }
    }
}
