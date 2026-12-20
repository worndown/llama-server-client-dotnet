using System.Text;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

/// <summary>
/// Represents a model classified for embedding generation.
/// </summary>
public class EmbeddingModel : Model
{
    /// <summary>
    /// Initializes a new instance of the EmbeddingModel class.
    /// </summary>
    /// <param name="id">Model id.</param>
    /// <param name="client">REST client.</param>
    /// <param name="lifetimeToken">Server lifetime cancellation token.</param>
    internal EmbeddingModel(string id, RestClient client, CancellationToken lifetimeToken = default)
        : base(id, client, lifetimeToken)
    {
    }

    /// <summary>
    /// Builds the native /embedding payload using current input modalities and the media marker.
    /// </summary>
    /// <param name="request">The contents and optional server normalization.</param>
    /// <returns>A payload routed to this model, with scalar content for one input or an array for a batch.</returns>
    /// <exception cref="ArgumentNullException">request is null.</exception>
    /// <exception cref="ArgumentException">Multimodal text contains the current media marker.</exception>
    /// <exception cref="NotSupportedException">An input modality is unsupported by this model.</exception>
    /// <exception cref="InvalidOperationException">Media is present but the current media marker is empty.</exception>
    internal EmbeddingRequestDto CreateRequestPayload(EmbeddingRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ModelModalities inputModalities = this.InputModalities;
        string mediaMarker = this.MediaMarker;
        object[] contents = request.Contents
            .Select(content => this.CreateContentPayload(content, inputModalities, mediaMarker)).ToArray();

        return new EmbeddingRequestDto
        {
            Model = this.Id,
            Content = contents.Length == 1 ? contents[0] : contents,
            Normalization = request.Normalization
        };
    }

    /// <summary>
    /// Preserves text or composes ordered multimodal text and raw base64 payloads.
    /// </summary>
    private object CreateContentPayload(EmbeddingContent content, ModelModalities inputModalities, string mediaMarker)
    {
        if (content.TextValue is { } textValue)
        {
            this.RequireInputModalities(ModelModalities.Text, inputModalities);
            return textValue;
        }

        ModelModalities usedModalities = ModelModalities.Unknown;
        foreach (EmbeddingPart part in content.Parts)
        {
            usedModalities |= part switch
            {
                EmbeddingPart.TextPart textPart when textPart.Value.Length != 0 => ModelModalities.Text,
                EmbeddingPart.MediaPart mediaPart => mediaPart.Modality,
                _ => ModelModalities.Unknown
            };
        }

        this.RequireInputModalities(usedModalities, inputModalities);
        if (mediaMarker.Length == 0)
        {
            throw new InvalidOperationException($"Model '{this.Id}' requires a nonempty media marker for multimodal content.");
        }

        StringBuilder prompt = new();
        StringBuilder text = new();
        List<string> multimodalData = [];
        foreach (EmbeddingPart part in content.Parts)
        {
            if (part is EmbeddingPart.TextPart textPart)
            {
                text.Append(textPart.Value);
            }
            else if (part is EmbeddingPart.MediaPart mediaPart)
            {
                AppendText();
                prompt.Append(mediaMarker);
                multimodalData.Add(Convert.ToBase64String(mediaPart.Data.Span));
            }
        }

        AppendText();
        return new EmbeddingMultimodalContentDto
        {
            PromptString = prompt.ToString(),
            MultimodalData = multimodalData.ToArray()
        };

        void AppendText()
        {
            string value = text.ToString();
            if (value.Contains(mediaMarker, StringComparison.Ordinal))
            {
                throw new ArgumentException("Multimodal text cannot contain the current media marker.", nameof(content));
            }

            prompt.Append(value);
            text.Clear();
        }
    }

    /// <summary>
    /// Rejects used modalities that are absent from the current model inputs.
    /// </summary>
    private void RequireInputModalities(ModelModalities modalities, ModelModalities inputModalities)
    {
        ModelModalities unsupportedModalities = modalities & ~inputModalities;
        if (unsupportedModalities != ModelModalities.Unknown)
        {
            throw new NotSupportedException($"Model '{this.Id}' does not support {unsupportedModalities} input.");
        }
    }

    /// <summary>
    /// Sets loaded model properties.
    /// </summary>
    /// <param name="props">Response returned by the /props endpoint.</param>
    internal override void UpdateModelProperties(ModelPropsDto props)
    {
        base.UpdateModelProperties(props);

        // TODO: extract embedding model properties
    }
}

