using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace LLamaServerClient.Chat;

/// <summary>
/// Snapshots embedded media and URI references without loading files, downloading, or decoding media.
/// </summary>
internal static class ChatCompletionMediaConverter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Copies nonempty bytes into an image data URI or an audio/video base64 payload.
    /// </summary>
    internal static JsonObject Snapshot(DataContent content, out ModelModalities modality)
    {
        modality = GetModality(content.MediaType);
        ReadOnlyMemory<byte> data = content.Data;
        if (data.IsEmpty)
        {
            throw new ArgumentException("Embedded chat media data must be nonempty.", nameof(content));
        }

        string base64 = Convert.ToBase64String(data.Span);
        return CreatePart(content, modality, modality == ModelModalities.Image ? "url" : "data",
            modality == ModelModalities.Image ? $"data:{content.MediaType};base64,{base64}" : base64);
    }

    /// <summary>
    /// Preserves HTTP(S), data, and file references for the server's media loader.
    /// </summary>
    internal static JsonObject Snapshot(UriContent content, out ModelModalities modality)
    {
        modality = GetModality(content.MediaType);
        Uri uri = content.Uri;
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https" or "data" or "file"))
        {
            throw new NotSupportedException("Chat media references require an HTTP(S), data, or file URI.");
        }

        return CreatePart(content, modality, "url", uri.OriginalString);
    }

    /// <summary>
    /// Recognizes supported MIME top-level types without inferring a modality from bytes or file names.
    /// </summary>
    private static ModelModalities GetModality(string mediaType)
    {
        int slash = mediaType.IndexOf('/');
        ReadOnlySpan<char> type = (slash < 0 ? mediaType.AsSpan() : mediaType.AsSpan(0, slash)).Trim();
        if (type.Equals("image", StringComparison.OrdinalIgnoreCase))
        {
            return ModelModalities.Image;
        }

        if (type.Equals("audio", StringComparison.OrdinalIgnoreCase))
        {
            return ModelModalities.Audio;
        }

        if (type.Equals("video", StringComparison.OrdinalIgnoreCase))
        {
            return ModelModalities.Video;
        }

        throw new NotSupportedException($"Chat media MIME type '{mediaType}' is not supported.");
    }

    /// <summary>
    /// Builds a typed media part, retaining supplied image detail and leaving audio format detection to the server.
    /// </summary>
    private static JsonObject CreatePart(AIContent content, ModelModalities modality, string field, string value)
    {
        string type = modality switch
        {
            ModelModalities.Image => "image_url",
            ModelModalities.Audio => "input_audio",
            _ => "input_video"
        };
        JsonObject media = new() { [field] = value };
        if (modality == ModelModalities.Image && content.AdditionalProperties?.TryGetValue("detail", out object? detail) == true)
        {
            media["detail"] = detail is JsonNode node ? node.DeepClone() : JsonSerializer.SerializeToNode(detail, JsonOptions);
        }

        return new JsonObject { ["type"] = type, [type] = media };
    }
}