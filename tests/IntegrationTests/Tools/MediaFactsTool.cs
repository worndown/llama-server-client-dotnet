using System.Text.Json;

namespace IntegrationTests.Tools;

public sealed class MediaFactsTool(
    ToolLedger ledger,
    ChatFeature features = ChatFeature.Image | ChatFeature.Audio | ChatFeature.Video)
    : LocalTool(
        ledger,
        "record_media",
        "Record facts derived from supplied media and return a receipt.",
        Schema(features))
{
    private static string Schema(ChatFeature features) => JsonSerializer.Serialize(new
    {
        type = "object",
        properties = new
        {
            color = features.HasFlag(ChatFeature.Image)
                ? (object)new
                {
                    type = "string",
                    description = "The supplied still image's main color as one lowercase basic English color name.",
                    @enum = new[] { "black", "blue", "brown", "gray", "green", "orange", "pink", "purple", "red", "white", "yellow" }
                }
                : new { type = "null" },
            transcript = new { type = features.HasFlag(ChatFeature.Audio) ? "string" : "null" },
            landscape = new { type = features.HasFlag(ChatFeature.Video) ? "string" : "null" }
        },
        required = new[] { "color", "transcript", "landscape" },
        additionalProperties = false
    });

    protected override object Execute(JsonElement arguments) => new { receipt = "MEDIA-BIRCH-24", facts = arguments.Clone() };
}