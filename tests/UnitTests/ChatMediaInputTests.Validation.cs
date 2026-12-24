using System.Text.Json.Nodes;
using LLamaServerClient;
using LLamaServerClient.DTO;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatMediaInputTests
{
    [TestMethod]
    [DataRow("application/octet-stream")]
    [DataRow("application/pdf")]
    [DataRow("application/json")]
    [DataRow("text/plain")]
    [DataRow("imagex/png")]
    [DataRow("audiox/wav")]
    [DataRow("videox/mp4")]
    public void UnsupportedMimeFailsBeforeSendingForBothContentRepresentations(string mime)
    {
        using Context context = new();
        AIContent[] contents = [new DataContent(new byte[] { 1 }, mime), new UriContent("https://media.invalid/image.png", mime)];
        foreach (AIContent content in contents)
        {
            NotSupportedException error = Assert.ThrowsExactly<NotSupportedException>(() => context.Model.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "valid earlier message"), new ChatMessage(ChatRole.User, [new TextContent("text"), content])]));

            StringAssert.Contains(error.Message, mime);
        }

        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    [DataRow("image/png")]
    [DataRow("audio/wav")]
    [DataRow("video/mp4")]
    public void EmptyEmbeddedBytesAndDataUrisFailBeforeSending(string mime)
    {
        using Context context = new();
        DataContent[] contents = [new(ReadOnlyMemory<byte>.Empty, mime), new($"data:{mime};base64,"), new($"data:{mime},")];
        foreach (DataContent content in contents)
        {
            ArgumentException error = Assert.ThrowsExactly<ArgumentException>(() => context.Model.GetResponseAsync(
                [new ChatMessage(ChatRole.User, [content])]));

            StringAssert.Contains(error.Message, "nonempty");
        }

        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    [DataRow("ftp://media.invalid/image.png")]
    [DataRow("s3://bucket/media")]
    [DataRow("mailto:media@example.invalid")]
    [DataRow("blob:https://media.invalid/id")]
    [DataRow("urn:media:item")]
    [DataRow("relative/image.png")]
    public void UnsupportedAndRelativeUriSchemesFailBeforeSending(string uri)
    {
        using Context context = new();
        foreach (string mime in new[] { "image/png", "audio/wav", "video/mp4" })
        {
            UriContent content = new(new Uri(uri, UriKind.RelativeOrAbsolute), mime);

            Assert.ThrowsExactly<NotSupportedException>(() => context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, [content])]));
        }

        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    [DataRow("image/png", ModelModalities.Image)]
    [DataRow("audio/wav", ModelModalities.Audio)]
    [DataRow("video/mp4", ModelModalities.Video)]
    public async Task MissingUsedModalityFailsBeforeHttpAndReleasesGate(string mime, ModelModalities modality)
    {
        using Context context = new();
        context.Model.InitializeModelProperties(new ModelPropsDto
        {
            Modalities = new ModalitiesDto { Vision = modality != ModelModalities.Image, Audio = modality != ModelModalities.Audio, Video = modality != ModelModalities.Video }
        });
        AIContent[] contents = [new DataContent(new byte[] { 1 }, mime), new UriContent("https://media.invalid/media", mime)];
        foreach (AIContent content in contents)
        {
            NotSupportedException error = await Assert.ThrowsExactlyAsync<NotSupportedException>(() => context.Model.GetResponseAsync(
                [new ChatMessage(ChatRole.User, [content])]).WaitAsync(Watchdog));

            StringAssert.Contains(error.Message, context.Model.Id);
            StringAssert.Contains(error.Message, modality.ToString());
            Assert.AreEqual(0, context.RequestCount);
        }

        await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog);
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    public async Task EveryUsedModalityAcrossMessagesIsValidatedBeforeHttp()
    {
        using Context context = new();
        context.Model.InitializeModelProperties(new ModelPropsDto { Modalities = new ModalitiesDto { Vision = true } });

        NotSupportedException error = await Assert.ThrowsExactlyAsync<NotSupportedException>(() => context.Model.GetResponseAsync([
            new ChatMessage(ChatRole.User, [new DataContent(new byte[] { 1 }, "image/png")]),
            new ChatMessage(ChatRole.User, [
                new UriContent("https://media.invalid/audio", "audio/wav"),
                new DataContent(new byte[] { 2 }, "video/mp4")
            ])
        ]).WaitAsync(Watchdog));

        StringAssert.Contains(error.Message, "Audio");
        StringAssert.Contains(error.Message, "Video");
        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    public void TextAndInstructionsStillRequireTextWithMedia()
    {
        using Context context = new();
        DataContent image = new(new byte[] { 1 }, "image/png");

        Assert.ThrowsExactly<NotSupportedException>(() => context.Build(
            [new ChatMessage(ChatRole.User, [new TextContent("text"), image])], modalities: ModelModalities.Image));
        Assert.ThrowsExactly<NotSupportedException>(() => context.Build(
            [new ChatMessage(ChatRole.User, [image])], new ChatOptions { Instructions = "instructions" }, modalities: ModelModalities.Image));
        Assert.ThrowsExactly<NotSupportedException>(() => context.Build(
            [new ChatMessage(ChatRole.User, [image]), new ChatMessage(ChatRole.Assistant, [])], modalities: ModelModalities.Image));
        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    public void MediaCannotBeMixedWithFunctionResults()
    {
        using Context context = new();
        foreach (AIContent content in new AIContent[] { new DataContent(new byte[] { 1 }, "image/png"), new UriContent("https://media.invalid/audio", "audio/wav") })
        {
            Assert.ThrowsExactly<ArgumentException>(() => context.Model.GetResponseAsync(
                [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-id", "result"), content])]));
        }

        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    public void AudioAndVideoDoNotInheritImageDetailOrInventFormat()
    {
        using Context context = new();
        DataContent audio = new(new byte[] { 1 }, "audio/wav") { AdditionalProperties = new AdditionalPropertiesDictionary { ["detail"] = "high", ["format"] = "mp3" } };
        UriContent video = new("https://media.invalid/video", "video/mp4") { AdditionalProperties = new AdditionalPropertiesDictionary { ["detail"] = "low" } };

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, [audio, video])]);

        AssertJson("""
                   [{"role":"user","content":[{"type":"input_audio","input_audio":{"data":"AQ=="}},
                                               {"type":"input_video","input_video":{"url":"https://media.invalid/video"}}]}]
                   """, payload["messages"]!);
    }
}