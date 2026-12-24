using LLamaServerClient;
using LLamaServerClient.DTO;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatMediaInputTests
{
    [TestMethod]
    [DataRow("image/png", "image_url", ModelModalities.Image, true)]
    [DataRow("image/png", "image_url", ModelModalities.Image, false)]
    [DataRow("audio/wav", "input_audio", ModelModalities.Audio, true)]
    [DataRow("audio/wav", "input_audio", ModelModalities.Audio, false)]
    [DataRow("video/mp4", "input_video", ModelModalities.Video, true)]
    [DataRow("video/mp4", "input_video", ModelModalities.Video, false)]
    public async Task QueuedMediaRequestUsesPropertiesUpdatedByPrecedingLoadAndIndependentSnapshot(
        string mime, string type, ModelModalities modality, bool supported)
    {
        using Context context = new();
        context.Model.InitializeModelProperties(new ModelPropsDto
        {
            Modalities = new ModalitiesDto { Vision = !supported, Audio = !supported, Video = !supported }
        });
        context.Model.SetModelStatus(ModelStatus.Unloaded);
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        context.Respond = (_, token) =>
        {
            started.SetResult();
            return response.Task.WaitAsync(token);
        };
        Task load = context.Model.LoadAsync();
        await started.Task.WaitAsync(Watchdog);
        byte[] bytes = [1, 2, 3];
        DataContent embedded = new(bytes, mime) { AdditionalProperties = new AdditionalPropertiesDictionary { ["detail"] = "high" } };
        UriContent reference = new("https://media.invalid/original", mime);
        List<AIContent> contents = [embedded, reference];
        ChatMessage message = new(ChatRole.User, contents);
        int enumerations = 0;

        IEnumerable<ChatMessage> Messages()
        {
            Assert.AreEqual(1, ++enumerations);
            yield return message;
        }

        Task<ChatResponse> queued = context.Model.GetResponseAsync(Messages());
        Assert.IsFalse(queued.IsCompleted);
        Assert.AreEqual(1, context.RequestCount);
        bytes[0] = 9;
        embedded.AdditionalProperties["detail"] = "low";
        reference.Uri = new Uri("file:///Z:/changed");
        reference.MediaType = "application/octet-stream";
        contents.Clear();
        context.Model.InitializeModelProperties(new ModelPropsDto
        {
            Modalities = new ModalitiesDto
            {
                Vision = supported && modality == ModelModalities.Image,
                Audio = supported && modality == ModelModalities.Audio,
                Video = supported && modality == ModelModalities.Video
            }
        });
        context.Respond = (_, _) => Task.FromResult(Json(TextResponse));
        response.SetResult(Json("{\"success\":true}"));
        await load.WaitAsync(Watchdog);
        if (supported)
        {
            Assert.AreEqual("answer", (await queued.WaitAsync(Watchdog)).Text);
            string field = modality == ModelModalities.Image ? "url" : "data";
            string value = modality == ModelModalities.Image ? $"data:{mime};base64,AQID" : "AQID";
            string detail = modality == ModelModalities.Image ? ",\"detail\":\"high\"" : "";
            AssertJson($$$"""
                          [{"role":"user","content":[{"type":"{{{type}}}","{{{type}}}":{"{{{field}}}":"{{{value}}}"{{{detail}}}}},
                            {"type":"{{{type}}}","{{{type}}}":{"url":"https://media.invalid/original"}}]}]
                          """, context.Payload["messages"]!);
            Assert.AreEqual(2, context.RequestCount);
        }
        else
        {
            NotSupportedException error = await Assert.ThrowsExactlyAsync<NotSupportedException>(() => queued.WaitAsync(Watchdog));
            StringAssert.Contains(error.Message, modality.ToString());
            Assert.AreEqual(1, context.RequestCount);
            await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog);
            Assert.AreEqual(2, context.RequestCount);
        }

        Assert.AreEqual(1, enumerations);
    }
}