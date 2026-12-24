using System.Text.Json;
using IntegrationTests.Tools;
using Microsoft.Extensions.AI;

namespace IntegrationTests;

public sealed partial class ChatCompletionExtendedTests
{
    public static IEnumerable<object[]> ImageCases() => Variants("reversed", "interleaved", "media-only", "history", "data-uri");
    public static IEnumerable<object[]> MediaCases() => Variants("audio-question", "audio-history", "audio-interleaved", "video-history", "video-interleaved", "image-audio", "image-video", "audio-video", "image-audio-video", "audio-only", "video-only");
    public static IEnumerable<object[]> ReferenceCases() => Variants("image-http", "image-file", "audio-http", "audio-file", "video-http", "video-file", "audio-data", "video-data");
    public static IEnumerable<object[]> MediaToolCases() => Variants("image", "audio", "video", "image-audio-video");

    [TestMethod]
    [DynamicData(nameof(ImageCases))]
    public Task ImageOrderingPartsAndHistory(ChatProfile profile, bool streaming, string variant)
        =>
            this.RunAsync(profile, streaming, ChatFeature.Image, async run =>
            {
                List<ChatMessage> history = [];
                ChatOptions options = run.Options();
                if (variant == "media-only")
                {
                    await run.InferAsync([new ChatMessage(ChatRole.User, [ChatFixtures.Media("parrot.jpg")])]);
                    return;
                }

                if (variant == "data-uri")
                {
                    await run.InferAsync(
                    [
                        new ChatMessage(ChatRole.User, [
                            new TextContent("What is the main color?"),
                            ChatFixtures.Reference("red.png")
                        ])
                    ]);
                    return;
                }

                List<AIContent> contents =
                [
                    new TextContent(
                        "Return JSON with first and second set to the main colors of the two supplied images, preserving order. "
                        + "Each value must be one lowercase basic English color name. Do not use hexadecimal codes or RGB values.")
                ];

                bool reversed = variant == "reversed";
                contents.Add(ChatFixtures.Media(reversed ? "blue.png" : "red.png"));
                if (variant == "interleaved")
                {
                    contents.Add(new TextContent("That was the first image. The following one is second. Keep their order."));
                }

                contents.Add(ChatFixtures.Media(reversed ? "red.png" : "blue.png"));
                options.ResponseFormat = ChatResponseFormat.Json;
                history.Add(new ChatMessage(ChatRole.User, contents));
                ChatResponse first = await run.InferAsync(history, options);

                if (variant != "history")
                {
                    return;
                }

                history.AddRange(first.Messages);
                history.Add(new ChatMessage(ChatRole.User, "Without another image upload, what was the second image's color? Reply with the color only."));
                options.ResponseFormat = null;
                await run.InferAsync(history, options);
            });

    [TestMethod]
    [DynamicData(nameof(MediaCases))]
    public Task AudioVideoAndMixedMedia(ChatProfile profile, bool streaming, string variant)
    {
        ChatFeature features = FeaturesForMedia(variant);
        return this.RunAsync(profile, streaming, features, async run =>
        {
            List<AIContent> contents = [];
            if (!variant.EndsWith("only", StringComparison.Ordinal))
            {
                contents.Add(new TextContent(variant == "audio-question"
                    ? "What beverage, temperature-related words, and preserved food are mentioned in this speech? Quote the corresponding phrases."
                    : MediaPrompt(features)));
            }

            if (features.HasFlag(ChatFeature.Image))
            {
                if (features.HasFlag(ChatFeature.Audio | ChatFeature.Video))
                {
                    contents.Add(new TextContent("The following still image is a separate source. Name its main color."));
                }

                contents.Add(ChatFixtures.Media("red.png"));
            }

            if (features.HasFlag(ChatFeature.Audio))
            {
                contents.Add(ChatFixtures.Media("speech.wav"));
                if (variant.EndsWith("interleaved", StringComparison.Ordinal))
                {
                    contents.Add(new TextContent("The preceding audio is the source; transcribe its words verbatim, with no invented phrases."));
                }
            }

            if (features.HasFlag(ChatFeature.Video))
            {
                if (features.HasFlag(ChatFeature.Audio))
                {
                    contents.Add(new TextContent(
                        "The preceding audio is a separate recording. Transcribe it verbatim. "
                        + "The following video is a separate source; describe its landscape and surrounding vegetation. "
                        + (features.HasFlag(ChatFeature.Image)
                            ? "Return the image color, audio transcript and video description."
                            : "Return both the audio transcript and video description.")));
                }

                contents.Add(ChatFixtures.Media("video.mp4"));
                if (variant.EndsWith("interleaved", StringComparison.Ordinal))
                {
                    contents.Add(new TextContent("The preceding video is the source; describe its landscape and vegetation."));
                }
            }

            List<ChatMessage> history = [new(ChatRole.User, contents)];
            ChatResponse first = await run.InferAsync(history);
            if (variant.EndsWith("history", StringComparison.Ordinal))
            {
                history.AddRange(first.Messages);
                history.Add(new ChatMessage(ChatRole.User, features.HasFlag(ChatFeature.Audio)
                    ? "From the earlier audio, quote the phrases about the beverage, heat, a cold dip and the preserved food. No new upload is provided."
                    : "From the earlier video, describe the mountain's covering and the surrounding vegetation. No new upload is provided."));
                await run.InferAsync(history);
            }
        });
    }

    [TestMethod]
    [DynamicData(nameof(ReferenceCases))]
    public Task ExplicitServerAccessibleMediaReferences(ChatProfile profile, bool streaming, string variant)
        =>
            this.RunAsync(profile, streaming, FeaturesForMedia(variant), async run =>
            {
                string name = variant.StartsWith("image", StringComparison.Ordinal)
                    ? "red.png"
                    : variant.StartsWith("audio", StringComparison.Ordinal)
                        ? "speech.wav"
                        : "video.mp4";

                UriContent reference = ChatFixtures.Reference(name, external: !variant.EndsWith("data", StringComparison.Ordinal));
                string scheme = variant.Split('-')[1];
                if ((scheme == "file" &&
                     reference.Uri.Scheme != "file") ||
                    (scheme == "http" &&
                     reference.Uri.Scheme is not ("http" or "https")))
                {
                    Assert.Inconclusive($"OMITTED: The configured URI uses {reference.Uri.Scheme}; this case requires {scheme}.");
                }

                await run.InferAsync(
                [
                    new ChatMessage(ChatRole.User, [new TextContent(MediaPrompt(FeaturesForMedia(variant))), reference])
                ]);
            });

    [TestMethod]
    [DynamicData(nameof(MediaToolCases))]
    public Task MediaAndToolHistoryPreserveInputs(ChatProfile profile, bool streaming, string variant)
        =>
            this.RunAsync(profile, streaming, FeaturesForMedia(variant) | ChatFeature.Tools, async run =>
            {
                ChatFeature features = FeaturesForMedia(variant);
                MediaFactsTool tool = new(run.Ledger, features);
                ChatOptions options = run.Options();
                options.Tools = [tool];
                options.ToolMode = ChatToolMode.None;
                options.AllowMultipleToolCalls = false;
                List<AIContent> contents = [new TextContent("Summarize the supplied sources and recorded data.")];
                if (features.HasFlag(ChatFeature.Image))
                {
                    contents.Add(ChatFixtures.Media("red.png"));
                }

                if (features.HasFlag(ChatFeature.Audio))
                {
                    contents.Add(ChatFixtures.Media("speech.wav"));
                }

                if (features.HasFlag(ChatFeature.Video))
                {
                    contents.Add(ChatFixtures.Media("video.mp4"));
                }

                string json = JsonSerializer.Serialize(new
                {
                    color = features.HasFlag(ChatFeature.Image) ? "red" : null,
                    transcript = features.HasFlag(ChatFeature.Audio) ? "test-owned transcript" : null,
                    landscape = features.HasFlag(ChatFeature.Video) ? "test-owned landscape" : null
                });
                FunctionCallContent call = ChatFixtures.Call(tool, "media/Original", json);
                FunctionResultContent result = await tool.InvokeCallAsync(call, run.Token);
                await run.InferAsync([new ChatMessage(ChatRole.User, contents), new ChatMessage(ChatRole.Assistant, [call]), new ChatMessage(ChatRole.Tool, [result])], options);
                Assert.HasCount(1, run.Ledger.Entries);
            });

    private static ChatFeature FeaturesForMedia(string variant)
    {
        ChatFeature features = ChatFeature.Text;
        if (variant.Contains("image", StringComparison.Ordinal))
        {
            features |= ChatFeature.Image;
        }

        if (variant.Contains("audio", StringComparison.Ordinal))
        {
            features |= ChatFeature.Audio;
        }

        if (variant.Contains("video", StringComparison.Ordinal))
        {
            features |= ChatFeature.Video;
        }

        return features;
    }

    private static string MediaPrompt(ChatFeature features) => "Describe each supplied source independently. "
                                                               + (features.HasFlag(ChatFeature.Image) ? "Name the image's main color in one English word. " : "")
                                                               + (features.HasFlag(ChatFeature.Audio) ? "Transcribe the spoken audio verbatim, including all phrases. " : "")
                                                               + (features.HasFlag(ChatFeature.Video) ? "Describe the video's landscape and surrounding vegetation. " : "");
}