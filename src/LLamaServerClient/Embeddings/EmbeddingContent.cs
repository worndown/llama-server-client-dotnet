namespace LLamaServerClient.Embeddings;

/// <summary>
/// Contains the ordered text and media parts for one embedding result.
/// </summary>
public sealed class EmbeddingContent
{
    private EmbeddingContent(EmbeddingPart[] parts, string? textValue)
    {
        this.Parts = Array.AsReadOnly(parts);
        this.TextValue = textValue;
    }

    /// <summary>
    /// Gets a read-only snapshot of the parts in their supplied order.
    /// </summary>
    public IReadOnlyList<EmbeddingPart> Parts { get; }

    /// <summary>
    /// Gets concatenated text for text-only content, or null when media is present.
    /// </summary>
    internal string? TextValue { get; }

    /// <summary>
    /// Creates text-only content, preserving whitespace and the supplied text exactly.
    /// </summary>
    /// <param name="text">The nonempty text to embed.</param>
    /// <returns>Immutable content producing one embedding result.</returns>
    /// <exception cref="ArgumentNullException">text is null.</exception>
    /// <exception cref="ArgumentException">text is empty.</exception>
    public static EmbeddingContent Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            throw new ArgumentException("Text-only content must contain nonempty text.", nameof(text));
        }

        return FromParts(EmbeddingPart.Text(text));
    }

    /// <summary>
    /// Creates text-only, media-only, or mixed content from ordered parts.
    /// Text-only parts are concatenated without inserting separators or changing whitespace.
    /// </summary>
    /// <param name="parts">The nonempty collection of text and media parts.</param>
    /// <returns>Immutable content producing one embedding result.</returns>
    /// <exception cref="ArgumentNullException">parts is null.</exception>
    /// <exception cref="ArgumentException">parts is empty, contains null entries, or contains only empty text.</exception>
    /// <remarks>
    /// Each used modality must be supported by the model when the request runs.
    /// Media requires a nonempty current model marker, which must not occur literally in multimodal text.
    /// </remarks>
    public static EmbeddingContent FromParts(params EmbeddingPart[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        EmbeddingPart[] snapshot = parts.ToArray();
        if (snapshot.Length == 0)
        {
            throw new ArgumentException("Content must contain at least one part.", nameof(parts));
        }

        if (snapshot.Any(part => part is null))
        {
            throw new ArgumentException("Content cannot contain null parts.", nameof(parts));
        }

        string? textValue = null;
        if (snapshot.All(part => part is EmbeddingPart.TextPart))
        {
            textValue = string.Concat(snapshot.Cast<EmbeddingPart.TextPart>().Select(part => part.Value));
            if (textValue.Length == 0)
            {
                throw new ArgumentException("Text-only content must contain nonempty text.", nameof(parts));
            }
        }

        return new EmbeddingContent(snapshot, textValue);
    }
}