namespace LLamaServerClient.Reranking;

/// <summary>
/// Contains text and images for one reranking query or document.
/// </summary>
/// <remarks>
/// Supplied text and whitespace are preserved exactly, and image bytes are copied.
/// The server places text before all images; text/image interleaving is unsupported.
/// Image inputs require a compatible multimodal reranker, projector, and rerank template.
/// Text in either side of an image-bearing pair must not contain the model's current literal media marker.
/// </remarks>
public sealed class RerankingContent
{
    private RerankingContent(string? textValue, ReadOnlyMemory<byte>[] images)
    {
        this.TextValue = textValue;
        this.Images = Array.AsReadOnly(images);
    }

    /// <summary>
    /// Gets the supplied text without changing whitespace, or null when text is absent.
    /// </summary>
    public string? TextValue { get; }

    /// <summary>
    /// Gets a read-only snapshot of the copied image payloads in their supplied order.
    /// </summary>
    /// <remarks>Only the supplied memory slices are copied. The server decodes the image bytes.</remarks>
    public IReadOnlyList<ReadOnlyMemory<byte>> Images { get; }

    /// <summary>
    /// Creates text-only content, preserving whitespace and the supplied text exactly.
    /// </summary>
    /// <param name="text">The nonempty query or document text.</param>
    /// <returns>Immutable reranking content.</returns>
    /// <exception cref="ArgumentNullException">text is null.</exception>
    /// <exception cref="ArgumentException">text is empty.</exception>
    public static RerankingContent Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            throw new ArgumentException("Text-only content must contain nonempty text.", nameof(text));
        }

        return new RerankingContent(text, []);
    }

    /// <summary>
    /// Creates content with one copied image payload and optional text.
    /// </summary>
    /// <param name="image">The nonempty image payload, without base64 encoding.</param>
    /// <param name="text">Text to include before the image; may be null or empty.</param>
    /// <returns>Immutable reranking content.</returns>
    /// <exception cref="ArgumentException">image is empty.</exception>
    public static RerankingContent Image(ReadOnlyMemory<byte> image, string? text = null)
    {
        if (image.IsEmpty)
        {
            throw new ArgumentException("Image payloads must contain at least one byte.", nameof(image));
        }

        return new RerankingContent(text, [(ReadOnlyMemory<byte>)image.ToArray()]);
    }

    /// <summary>
    /// Creates content with copied image payloads in their supplied order and optional text.
    /// </summary>
    /// <param name="images">The nonempty collection of nonempty image payloads, without base64 encoding.</param>
    /// <param name="text">Text to include before all images; may be null or empty.</param>
    /// <returns>Immutable reranking content.</returns>
    /// <exception cref="ArgumentNullException">images is null.</exception>
    /// <exception cref="ArgumentException">images is empty or contains an empty payload.</exception>
    public static RerankingContent FromImages(IEnumerable<ReadOnlyMemory<byte>> images, string? text = null)
    {
        ArgumentNullException.ThrowIfNull(images);
        ReadOnlyMemory<byte>[] snapshot = images.ToArray();
        if (snapshot.Length == 0)
        {
            throw new ArgumentException("Content must contain at least one image.", nameof(images));
        }

        for (int index = 0; index < snapshot.Length; index++)
        {
            if (snapshot[index].IsEmpty)
            {
                throw new ArgumentException("Image payloads must contain at least one byte.", nameof(images));
            }

            snapshot[index] = snapshot[index].ToArray();
        }

        return new RerankingContent(text, snapshot);
    }
}