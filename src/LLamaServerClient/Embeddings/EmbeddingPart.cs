namespace LLamaServerClient.Embeddings;

/// <summary>
/// Represents an immutable text or media part created through the embedding part factories.
/// </summary>
public abstract class EmbeddingPart
{
    private EmbeddingPart()
    {
    }

    /// <summary>
    /// Creates a text part, preserving the supplied text exactly.
    /// </summary>
    /// <param name="text">Text to include in the content; may be empty when other parts supply text or media.</param>
    /// <returns>An immutable text part.</returns>
    /// <exception cref="ArgumentNullException">text is null.</exception>
    public static EmbeddingPart Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new TextPart(text);
    }

    /// <summary>
    /// Creates an image part with a copy of the supplied bytes.
    /// </summary>
    /// <param name="data">The image payload, without base64 encoding.</param>
    /// <returns>An immutable image part.</returns>
    /// <exception cref="ArgumentException">data is empty.</exception>
    public static EmbeddingPart Image(ReadOnlyMemory<byte> data) => CreateMedia(data, ModelModalities.Image);

    /// <summary>
    /// Creates an audio part with a copy of the supplied bytes.
    /// </summary>
    /// <param name="data">The audio payload, without base64 encoding.</param>
    /// <returns>An immutable audio part.</returns>
    /// <exception cref="ArgumentException">data is empty.</exception>
    public static EmbeddingPart Audio(ReadOnlyMemory<byte> data) => CreateMedia(data, ModelModalities.Audio);

    /// <summary>
    /// Creates a video part with a copy of the supplied bytes.
    /// </summary>
    /// <param name="data">The video payload, without base64 encoding.</param>
    /// <returns>An immutable video part.</returns>
    /// <exception cref="ArgumentException">data is empty.</exception>
    public static EmbeddingPart Video(ReadOnlyMemory<byte> data) => CreateMedia(data, ModelModalities.Video);

    /// <summary>
    /// Validates a media payload and snapshots its bytes.
    /// </summary>
    private static EmbeddingPart CreateMedia(ReadOnlyMemory<byte> data, ModelModalities modality)
    {
        if (data.IsEmpty)
        {
            throw new ArgumentException("Media payloads must contain at least one byte.", nameof(data));
        }

        return new MediaPart(modality, data.ToArray());
    }

    /// <summary>
    /// Stores one text part without changing its contents.
    /// </summary>
    internal sealed class TextPart : EmbeddingPart
    {
        internal TextPart(string value)
        {
            this.Value = value;
        }

        internal string Value { get; }
    }

    /// <summary>
    /// Stores one media part and its copied payload.
    /// </summary>
    internal sealed class MediaPart : EmbeddingPart
    {
        internal MediaPart(ModelModalities modality, ReadOnlyMemory<byte> data)
        {
            this.Modality = modality;
            this.Data = data;
        }

        internal ModelModalities Modality { get; }

        internal ReadOnlyMemory<byte> Data { get; }
    }
}